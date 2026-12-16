using System.Text.Json;

// Read-only physical source evidence. Do not equate an AST point with a
// writable range: verify the procedure identity on the actual name token.
internal static class SignatureSourceRanges
{
    private const int MaxCallProbes=16,MaxLine=2048,MaxSlots=16;
    private sealed record Slot(int index,int startColumn,int endColumnExclusive,string text);
    private sealed record Range(int nameColumn,int open,int close,Slot[] slots,string text);
    private static bool Ident(char c)=>char.IsAsciiLetterOrDigit(c)||c=='_';
    private static bool Space(char c)=>c==' '||c=='\t';
    private static Range? Locate(string line,string name,int point,int count,bool declaration)
    {
        // Deliberately refuse strings, comments, macro directives, line
        // continuations and complex braces; source lexer is not a DM parser.
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/")||count is <0 or >MaxSlots)return null;
        var candidates=new List<(int name,int open)>();
        for(int i=0;i<=line.Length-name.Length;i++)
        {
            if(!line.AsSpan(i,name.Length).SequenceEqual(name.AsSpan())||
                (i>0&&Ident(line[i-1]))||(i+name.Length<line.Length&&Ident(line[i+name.Length])))continue;
            int open=i+name.Length;
            while(open<line.Length&&Space(line[open]))open++;
            if(open>=line.Length||line[open]!='(')continue;
            // Call points must identify the token or its following delimiter.
            // Declaration points may be at the end of the header.
            if(!declaration&&(point<i||point>open))continue;
            candidates.Add((i,open));
        }
        if(candidates.Count!=1)return null;
        var (start,opening)=candidates[0];
        var stack=new Stack<char>();stack.Push(')');
        var slots=new List<Slot>();int segment=opening+1;
        bool Add(int end)
        {
            int a=segment,b=end;
            while(a<b&&Space(line[a]))a++;
            while(b>a&&Space(line[b-1]))b--;
            if(a==b)return false; // omitted argument positions are not editable evidence
            if(slots.Count>=MaxSlots)return false;
            slots.Add(new(slots.Count,a+1,b+1,line[a..b]));return true;
        }
        for(int i=opening+1;i<line.Length;i++)
        {
            var c=line[i];
            if(c=='('||c=='['){if(stack.Count>=32)return null;stack.Push(c=='('?')':']');continue;}
            if(c==')'||c==']')
            {
                if(stack.Count==0||stack.Pop()!=c)return null;
                if(stack.Count!=0)continue;
                if(!line.AsSpan(segment,i-segment).Trim().IsEmpty||slots.Count>0)
                    if(!Add(i))return null;
                if(slots.Count!=count)return null;
                if(declaration&&!line.AsSpan(i+1).Trim().IsEmpty)return null;
                return new(start+1,opening,i,slots.ToArray(),line[(opening+1)..i]);
            }
            if(c==','&&stack.Count==1){if(!Add(i))return null;segment=i+1;}
        }
        return null;
    }
    internal static async Task<string> Enrich(Workspace workspace,string preview,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.TryGetProperty("error",out _))return preview;
        var revision=root.GetProperty("revision").GetInt64();
        var procedure=root.GetProperty("procedure");
        var identity=procedure.GetProperty("symbolId").GetString();
        var name=procedure.GetProperty("name").GetString()!;
        var planner=new RenamePreview(workspace);
        int verified=0,unverified=0;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct=timeout.Token;
        async Task<object> Probe(JsonElement point,int count,bool declaration)
        {
            object Reject(string reason){unverified++;return new {status="review_only",reason};}
            try
            {
                if(point.ValueKind!=JsonValueKind.Object||!point.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String)
                    return Reject("no_physical_source");
                var full=workspace.FileInRoot(file.GetString()!,".dm");
                var source=planner.Load(full);
                var line=point.GetProperty("line").GetInt32();
                var column=point.GetProperty("column").GetInt32();
                if(line<1||line>source.lines.Length||column<1)return Reject("invalid_point");
                var range=Locate(source.lines[line-1],name,column-1,count,declaration);
                if(range is null)return Reject("unsupported_or_ambiguous_source_syntax");
                using var result=JsonDocument.Parse(await workspace.Graph("native_definition",full,
                    JsonSerializer.Serialize(new {line,column=range.nameColumn}),false,0,1,ct,expectedRevision:revision));
                var value=result.RootElement;
                if(!value.TryGetProperty("items",out var items)||items.GetArrayLength()!=1)return Reject("definition_not_verified");
                var found=items[0];
                if(!found.TryGetProperty("symbolId",out var id)||id.GetString()!=identity||
                    !found.TryGetProperty("resolution",out var resolution)||
                    (declaration?(resolution.GetString()!="procedure_declaration"):(resolution.GetString()=="procedure_declaration")))
                    return Reject("symbol_identity_or_role_mismatch");
                verified++;
                return new {status="verified_source_candidate",file=source.file,sha256=source.sha256,line,
                    nameColumn=range.nameColumn,startColumn=range.open+2,endColumnExclusive=range.close+1,
                    expectedText=range.text,slots=range.slots,automaticEdit=false};
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {return Reject("source_or_query_unavailable");}
        }
        object declaration;
        if(root.GetProperty("varargs").GetBoolean())
            declaration=new {status="review_only",reason="varargs_signature"};
        else
            declaration=await Probe(root.GetProperty("declarationLocation"),root.GetProperty("parameters").GetArrayLength(),true);
        var rows=root.GetProperty("calls").GetProperty("items").EnumerateArray().ToArray();
        var callRanges=new List<object>();
        for(int i=0;i<Math.Min(rows.Length,MaxCallProbes);i++)
        {
            ct.ThrowIfCancellationRequested();
            var row=rows[i];
            var count=row.GetProperty("boundary").GetProperty("argumentCount");
            var call=row.GetProperty("call");
            var kind=call.GetProperty("kind").GetString();
            object range;
            if(count.ValueKind!=JsonValueKind.Number||kind is "parent" or "self" or "constructor")
            {unverified++;range=new {status="review_only",reason="unmodeled_call_syntax"};}
            else range=await Probe(call.GetProperty("location"),count.GetInt32(),false);
            callRanges.Add(new {pageIndex=i,range});
        }
        if(workspace.CurrentRevision!=revision)return JsonSerializer.Serialize(new {error="Workspace changed during signature source inspection.",revision=workspace.CurrentRevision});
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        var sourceRanges=JsonSerializer.SerializeToElement(new {declaration,calls=callRanges,verified,unverified,
            omittedCalls=rows.Length-callRanges.Count,complete=false,writesPerformed=false,
            coverage="Bounded same-line ASCII parenthesized source candidates with matching native procedure identity and original file SHA-256. No argument binding equivalence, macro/continuation/string/comment handling or writable plan. Only the current call page is inspected."});
        output["sourceRanges"]=sourceRanges;
        output["textPlan"]=JsonSerializer.SerializeToElement(await SignatureTextPlan.Build(workspace,root,sourceRanges,ct));
        if(workspace.CurrentRevision!=revision)return JsonSerializer.Serialize(new {error="Workspace changed during signature text planning.",revision=workspace.CurrentRevision});
        return JsonSerializer.Serialize(output);
    }
}
