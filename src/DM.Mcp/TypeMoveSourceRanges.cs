using System.Text.Json;

// Physical candidates only. An AST identity plus a matching line is not
// sufficient to prove preprocessor origin or a complete migration.
internal static class TypeMoveSourceRanges
{
    private const int MaxProbes=16,MaxLine=2048;
    private static bool Identifier(char c)=>char.IsAsciiLetterOrDigit(c)||c=='_';
    private sealed record SourceRange(int startColumn,int endColumnExclusive);
    private static SourceRange? Locate(string line,string path,int point,bool declaration)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/")||point<1||point>line.Length+1)
            return null;
        if(declaration)
        {
            if(line.Trim()!=path)return null;
            int start=line.IndexOf(path,StringComparison.Ordinal);
            return new(start+1,start+path.Length+1);
        }
        // Only standalone absolute paths, not the prefix of a longer
        // path or a var/proc declaration. Require uniqueness on the line.
        int found=-1;
        for(int i=0;i<=line.Length-path.Length;i++)
        {
            if(!line.AsSpan(i,path.Length).SequenceEqual(path.AsSpan()))continue;
            int end=i+path.Length;
            if(i>0&&(Identifier(line[i-1])||line[i-1]=='/'||line[i-1]=='.'||line[i-1]==':'))continue;
            if(end<line.Length&&(Identifier(line[end])||line[end]=='/'||line[end]=='.'||line[end]==':'))continue;
            if(found>=0)return null;
            found=i;
        }
        if(found<0)return null;
        // A constructor AST point may be on "new", whereas a literal
        // usually begins at the slash. Allow only an adjacent new token.
        int earliest=found;
        var prefix=line[..found].TrimEnd();
        if(prefix.EndsWith("new",StringComparison.Ordinal)&&
            (prefix.Length==3||!Identifier(prefix[prefix.Length-4])))
            earliest=prefix.Length-3;
        if(point-1<earliest||point-1>found+path.Length)return null;
        return new(found+1,found+path.Length+1);
    }
    internal static async Task<string> Enrich(Workspace workspace,string preview,bool declarations,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.TryGetProperty("error",out _))return preview;
        var revision=root.GetProperty("revision").GetInt64();
        var rows=root.GetProperty(declarations?"inventory":"references").GetProperty("items").EnumerateArray().ToArray();
        var loader=new RenamePreview(workspace);
        var checkedFiles=new Dictionary<string,string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var results=new List<object>();int verified=0,reviewOnly=0,probes=0;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct=timeout.Token;
        async Task<object> Probe(JsonElement row)
        {
            object Reject(string reason){reviewOnly++;return new {status="review_only",reason};}
            var kind=row.GetProperty("kind").GetString();
            if(declarations?kind!="moved_type":kind is not ("type_expression" or "constructor_type"))
                return Reject("unsupported_source_role");
            if(probes>=MaxProbes)return Reject("probe_budget_exceeded");
            probes++;
            try
            {
                var oldPath=row.GetProperty(declarations?"path":"referencedPath").GetString()!;
                var newPath=row.GetProperty(declarations?"targetPath":"projectedPath").GetString()!;
                var point=row.GetProperty("location");
                if(point.ValueKind!=JsonValueKind.Object||!point.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String)
                    return Reject("no_physical_source");
                var full=workspace.FileInRoot(file.GetString()!,".dm");
                var source=loader.Load(full);
                var line=point.GetProperty("line").GetInt32();
                var column=point.GetProperty("column").GetInt32();
                if(line<1||line>source.lines.Length)return Reject("invalid_point");
                var text=source.lines[line-1];
                var range=Locate(text,oldPath,column,declarations);
                if(range is null)return Reject("unsupported_or_ambiguous_source_syntax");
                var identity=JsonSerializer.Serialize(new object[]{1,"type",oldPath});
                int lastSegment=range.startColumn+oldPath.LastIndexOf('/')+1;
                // Resolve the complete path on the final identifier, not
                // merely a common ancestor prefix.
                using var answer=JsonDocument.Parse(await workspace.Graph("native_definition",full,
                    JsonSerializer.Serialize(new {line,column=lastSegment}),false,0,1,ct,expectedRevision:revision));
                if(!answer.RootElement.TryGetProperty("items",out var items)||items.GetArrayLength()!=1)
                    return Reject("definition_not_verified");
                var symbol=items[0];
                if(symbol.GetProperty("symbolId").GetString()!=identity||
                    symbol.GetProperty("kind").GetString()!="type"||
                    symbol.GetProperty("resolution").GetString()!=(declarations?"type_declaration":"absolute_type"))
                {
                    reviewOnly++;
                    return new {status="review_only",reason="symbol_identity_or_role_mismatch",
                        expectedSymbolId=identity,actualSymbolId=symbol.GetProperty("symbolId").GetString(),
                        expectedResolution=declarations?"type_declaration":"absolute_type",
                        actualResolution=symbol.GetProperty("resolution").GetString()};
                }
                checkedFiles[source.file]=source.sha256;
                verified++;
                return new {status="verified_source_candidate",file=source.file,sha256=source.sha256,line,
                    range.startColumn,range.endColumnExclusive,expectedText=oldPath,newText=newPath,
                    symbolId=identity,automaticEdit=false,preprocessorOriginVerified=false};
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException)
            {return Reject("source_or_query_unavailable");}
        }
        for(int i=0;i<rows.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(new {pageIndex=i,range=await Probe(rows[i])});
        }
        foreach(var pair in checkedFiles)
            if(RefactoringText.Hash(await RefactoringText.Read(workspace,pair.Key,ct))!=pair.Value)
                return JsonSerializer.Serialize(new {error="Source changed during type path range inspection.",revision=workspace.CurrentRevision});
        if(workspace.CurrentRevision!=revision)
            return JsonSerializer.Serialize(new {error="Workspace changed during type path range inspection.",revision=workspace.CurrentRevision});
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        output["sourceRanges"]=JsonSerializer.SerializeToElement(new {items=results,verified,reviewOnly,probes,
            complete=false,writesPerformed=false,safeToApply=false,
            coverage="Bounded same-line ASCII absolute-path candidates with native type identity, declaration/expression role and original file SHA-256. No macro origin, multiline context, typed declaration boundaries, all reopenings or inheritance rewrite proof. Current page only; no automatic edits."});
        return JsonSerializer.Serialize(output);
    }
}
