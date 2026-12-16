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
            line.Contains("//")||line.Contains("/*")||line.Contains("*/"))
            return null;
        if(declaration)
        {
            // Parser declaration points can refer to an end-of-header
            // delimiter rather than a physical identifier (LF vs CRLF).
            // Exact whole-line spelling plus native identity/role at the
            // final segment is required; the approximate column is not
            // used to compute this range.
            if(line.Trim()!=path)return null;
            int start=line.IndexOf(path,StringComparison.Ordinal);
            return new(start+1,start+path.Length+1);
        }
        if(point<1||point>line.Length+1)return null;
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
    private sealed record TypedRange(SourceRange range,int nameColumn,string expectedText,string newText);
    // Deliberately narrow grammar. Match the complete field declaration
    // prefix or indexed bare parameter slot, never a path substring.
    private static bool ProcedureHeader(string header,int start,JsonElement row)
    {
        var name=row.GetProperty("name").GetString()!;
        var owner=row.GetProperty("owner").GetString()!;
        if(header==name||header=="proc/"+name||header=="verb/"+name)return true;
        if(start!=0)return false;
        return owner=="/"?header=="/proc/"+name||header=="/verb/"+name:
            header==owner+"/proc/"+name||header==owner+"/verb/"+name;
    }
    // Only independent scalar defaults in this tier: no paths, calls,
    // identifiers other than null, operators, strings or macro tokens.
    // These expressions are preserved byte-for-byte, never migrated.
    private static bool ScalarDefault(string text)
    {
        if(text=="null")return true;
        if(text.StartsWith('-')||text.StartsWith('+'))text=text[1..];
        if(text.Length==0)return false;
        int dots=0,digits=0;
        foreach(char c in text)
        {
            if(char.IsAsciiDigit(c))digits++;
            else if(c=='.'&&++dots==1)continue;
            else return false;
        }
        return digits>0;
    }
    private static string? ParameterDeclaration(string slot)
    {
        var equals=slot.IndexOf('=');
        var declaration=(equals<0?slot:slot[..equals]).TrimEnd();
        if(declaration.Length==0||declaration.Split('/').Any(s=>s.Length==0||
            !(char.IsAsciiLetter(s[0])||s[0]=='_')||!s.All(Identifier)))return null;
        if(equals>=0&&!ScalarDefault(slot[(equals+1)..].Trim()))return null;
        return declaration;
    }
    private static TypedRange? LocateTyped(string line,string oldPath,string newPath,JsonElement row)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/"))
            return null;
        // The full declaration grammar, slot index and native declaration
        // identity determine the range, not the parser delimiter column.
        var name=row.GetProperty("declarationName").GetString()!;
        if(name.Length==0||!name.All(Identifier))return null;
        int start=line.Length-line.TrimStart().Length;
        if(row.GetProperty("kind").GetString()=="field_type")
        {
            var owner=row.GetProperty("owner").GetString()!;
            var prefix=owner=="/"?"/var":"var";
            // Exact absolute owner spelling is independent from the
            // declared variable type. A move can affect both ranges.
            if(owner!="/"&&start==0&&line.StartsWith(owner+"/var/",StringComparison.Ordinal))
                prefix=owner+"/var";
            // Accept simple root var/ spelling as well as /var/.
            if(prefix=="/var"&&!line.AsSpan(start).StartsWith("/var",StringComparison.Ordinal))prefix="var";
            var declaration=prefix+oldPath+"/"+name;
            if(!line.AsSpan(start).StartsWith(declaration,StringComparison.Ordinal))return null;
            int end=start+declaration.Length;
            var tail=line.AsSpan(end);
            if(!tail.IsEmpty&&tail[0]!=' '&&tail[0]!='\t'&&tail[0]!='=')return null;
            var suffix=tail.TrimStart();
            if(!suffix.IsEmpty&&suffix[0]!='=')return null;
            int pathStart=start+prefix.Length;
            return new(new(pathStart+1,pathStart+oldPath.Length+1),pathStart+oldPath.Length+2,oldPath,newPath);
        }
        // A single-line simple procedure header with bare slots and an
        // optional explicit absolute return suffix. Each range is proven
        // independently; a shared line is not a shared edit.
        int open=line.IndexOf('(',start),close=line.LastIndexOf(')');
        if(open<=start||close<=open||line.IndexOf('(',open+1)>=0||line.IndexOf(')',open+1)!=close||
            !SimpleReturnSuffix(line,close))return null;
        var header=line[start..open].TrimEnd();
        if(!ProcedureHeader(header,start,row))return null;
        var wanted=row.GetProperty("parameterIndex").GetInt32();
        int slot=0,begin=open+1;
        TypedRange? result=null;
        for(int i=begin;i<=close;i++)
        {
            if(i!=close&&line[i]!=',')continue;
            int a=begin,b=i;
            while(a<b&&char.IsWhiteSpace(line[a]))a++;
            while(b>a&&char.IsWhiteSpace(line[b-1]))b--;
            if(a==b)return null;
            var text=ParameterDeclaration(line[a..b]);
            if(text is null)return null;
            if(slot==wanted)
            {
                var oldText=oldPath[1..];var newText=newPath[1..];
                if(text!=oldText+"/"+name)return null;
                result=new(new(a+1,a+oldText.Length+1),a+oldText.Length+2,oldText,newText);
            }
            slot++;begin=i+1;
        }
        return result;
    }
    // A standalone local has the same physical var/type/name spelling
    // as a field but must independently resolve as a lexical declaration.
    private static TypedRange? LocateLocal(string line,string oldPath,string newPath,JsonElement row)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/")||line.Contains(';'))
            return null;
        var name=row.GetProperty("name").GetString();
        if(string.IsNullOrEmpty(name)||!name.All(Identifier))return null;
        int start=line.Length-line.TrimStart().Length;
        var declaration="var"+oldPath+"/"+name;
        if(!line.AsSpan(start).StartsWith(declaration,StringComparison.Ordinal))return null;
        int end=start+declaration.Length;
        var tail=line.AsSpan(end);
        if(!tail.IsEmpty&&tail[0]!=' '&&tail[0]!='\t'&&tail[0]!='=')return null;
        var suffix=tail.TrimStart();
        if(!suffix.IsEmpty&&(suffix[0]!='='||suffix.Length==1||suffix[1]=='='))return null;
        // A comma can introduce a second declaration; keep this subset
        // narrow rather than guessing the AST statement boundary.
        if(suffix.Contains(','))return null;
        int pathStart=start+3;
        return new(new(pathStart+1,pathStart+oldPath.Length+1),pathStart+oldPath.Length+2,oldPath,newPath);
    }
    private static bool SimpleReturnSuffix(string line,int close)
    {
        if(line.AsSpan(close+1).Trim().IsEmpty)return true;
        if(!char.IsWhiteSpace(line[close+1]))return false;
        var suffix=line[(close+1)..].Trim();
        if(suffix.Length<4||!suffix.StartsWith("as",StringComparison.Ordinal)||!char.IsWhiteSpace(suffix[2]))return false;
        var path=suffix[2..].TrimStart();
        return path.StartsWith('/')&&path[1..].Split('/').All(segment=>
            segment.Length>0&&(char.IsAsciiLetter(segment[0])||segment[0]=='_')&&segment.All(Identifier));
    }
    private static TypedRange? LocateReturn(string line,string oldPath,string newPath,JsonElement row)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/"))
            return null;
        int start=line.Length-line.TrimStart().Length;
        int open=line.IndexOf('(',start),close=line.LastIndexOf(')');
        if(open<=start||close<=open||line.IndexOf('(',open+1)>=0||line.IndexOf(')',open+1)!=close)return null;
        var header=line[start..open].TrimEnd();
        if(!ProcedureHeader(header,start,row))return null;
        var parameters=line[(open+1)..close].Trim();
        if(parameters.Length!=0&&parameters.Split(',').Any(slot=>ParameterDeclaration(slot.Trim()) is null))return null;
        int a=close+1;
        if(a>=line.Length||!char.IsWhiteSpace(line[a]))return null;
        while(a<line.Length&&char.IsWhiteSpace(line[a]))a++;
        if(!line.AsSpan(a).StartsWith("as",StringComparison.Ordinal)||a+2>=line.Length||!char.IsWhiteSpace(line[a+2]))return null;
        a+=2;
        while(a<line.Length&&char.IsWhiteSpace(line[a]))a++;
        if(line[a..].TrimEnd()!=oldPath)return null;
        return new(new(a+1,a+oldPath.Length+1),start+header.LastIndexOf('/')+2,oldPath,newPath);
    }
    private sealed record MultilineRange(TypedRange typed,int editLine,int queryLine);
    // Flatten only a bounded, simple parenthesized header. Each returned
    // range must lie entirely within one original physical line. The
    // native declaration query remains at the original identifier.
    private static MultilineRange? LocateMultiline(string[] lines,int declarationLine,string oldPath,string newPath,
        JsonElement row,bool returnDeclaration)
    {
        const int maxLines=16;
        var matches=new List<MultilineRange>();
        bool Safe(string line)=>line.Length<=MaxLine&&line.All(char.IsAscii)&&
            line.IndexOfAny(['"','\'','\\','#','{','}',';'])<0&&
            !line.Contains("//")&&!line.Contains("/*")&&!line.Contains("*/");
        for(int first=Math.Max(0,declarationLine-maxLines);first<declarationLine;first++)
        {
            if(returnDeclaration&&first!=declarationLine-1)continue;
            var headerLine=lines[first];
            if(!Safe(headerLine))continue;
            int indent=headerLine.Length-headerLine.TrimStart().Length;
            int open=headerLine.IndexOf('(',indent);
            if(open<=indent||headerLine.Contains(')')||
                !ProcedureHeader(headerLine[indent..open].TrimEnd(),indent,row))continue;
            var pieces=new List<(int line,int offset,int length)>();
            var flat=new System.Text.StringBuilder();
            bool closed=false;
            for(int j=first;j<lines.Length&&j<first+maxLines;j++)
            {
                var physical=lines[j];
                if(!Safe(physical)||flat.Length+physical.Length+1>MaxLine)break;
                if(j>first&&physical.Contains('('))break;
                if(j>first)flat.Append(' ');
                pieces.Add((j+1,flat.Length,physical.Length));
                flat.Append(physical);
                if(physical.Contains(')')){closed=true;break;}
            }
            if(!closed||pieces.Count<2||declarationLine>pieces[^1].line)continue;
            var joined=flat.ToString();
            var range=returnDeclaration?LocateReturn(joined,oldPath,newPath,row):LocateTyped(joined,oldPath,newPath,row);
            if(range is null)continue;
            int start=range.range.startColumn-1,end=range.range.endColumnExclusive-1,name=range.nameColumn-1;
            var edit=pieces.Where(s=>start>=s.offset&&end<=s.offset+s.length&&start<end).ToArray();
            var query=pieces.Where(s=>name>=s.offset&&name<s.offset+s.length).ToArray();
            if(edit.Length!=1||query.Length!=1)continue;
            // Last bare parameter's AST point can be on the next-line
            // closing delimiter. Its identity is still checked at its
            // actual name token using the native definition query.
            bool followingDelimiter=!returnDeclaration&&query[0].line+1==declarationLine&&
                lines[declarationLine-1].TrimStart().StartsWith(')')&&
                lines[query[0].line-1][(name-query[0].offset)..].TrimEnd().EndsWith(row.GetProperty("declarationName").GetString()!,StringComparison.Ordinal);
            if(query[0].line!=declarationLine&&!followingDelimiter)continue;
            var physicalRange=new SourceRange(start-edit[0].offset+1,end-edit[0].offset+1);
            matches.Add(new(new(physicalRange,name-query[0].offset+1,range.expectedText,range.newText),edit[0].line,query[0].line));
        }
        return matches.Count==1?matches[0]:null;
    }
    private static SourceRange? LocateParent(string line,string oldPath)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/"))
            return null;
        int equals=line.IndexOf('=');
        if(equals<0||line.IndexOf('=',equals+1)>=0||line[..equals].Trim()!="parent_type"||
            line[(equals+1)..].Trim()!=oldPath)return null;
        int start=equals+1;
        while(start<line.Length&&char.IsWhiteSpace(line[start]))start++;
        return new(start+1,start+oldPath.Length+1);
    }
    // A folded path is not a source token. Require the complete simple
    // declaration and literal RHS, then independently resolve both roles.
    private static TypedRange[]? LocateConstants(string line,string oldPath,string newPath,JsonElement row)
    {
        if(line.Length>MaxLine||!line.All(char.IsAscii)||line.IndexOfAny(['"','\'','\\','#','{','}',';'])>=0||
            line.Contains("//")||line.Contains("/*")||line.Contains("*/"))return null;
        int equals=line.IndexOf('=');
        if(equals<0)return null;
        int start=line.Length-line.TrimStart().Length;
        var lhs=line[start..equals].TrimEnd();
        var name=row.GetProperty("name").GetString()!;
        var owner=row.GetProperty("owner").GetString()!;
        bool global=owner=="/";
        string plain;
        if(!global&&lhs.StartsWith('/'))
        {
            if(start!=0||!lhs.StartsWith(owner+"/var/",StringComparison.Ordinal))return null;
            plain=lhs[(owner.Length+1)..];
        }
        else plain=lhs.StartsWith('/')?lhs[1..]:lhs;
        var parts=plain.Split('/');
        if(parts.Length<2||parts[0]!="var"||parts[^1]!=name||
            parts.Any(s=>s.Length==0||!(char.IsAsciiLetter(s[0])||s[0]=='_')||!s.All(Identifier)))return null;
        int a=equals+1,nodes=0;
        var ranges=new List<TypedRange>();
        void Space(){while(a<line.Length&&char.IsWhiteSpace(line[a]))a++;}
        bool Match(JsonElement shape,int depth)
        {
            if(depth>8||++nodes>32)return false;
            Space();
            if(shape.ValueKind==JsonValueKind.String)
            {
                var literal=shape.GetString()!;
                if(!line.AsSpan(a).StartsWith(literal,StringComparison.Ordinal))return false;
                int begin=a;a+=literal.Length;
                if(a<line.Length&&(Identifier(line[a])||line[a]=='/'))return false;
                if(literal==oldPath)
                    ranges.Add(new(new(begin+1,a+1),start+lhs.LastIndexOf('/')+2,oldPath,newPath));
                return true;
            }
            if(shape.ValueKind!=JsonValueKind.Array||!line.AsSpan(a).StartsWith("list(",StringComparison.Ordinal))return false;
            a+=5;
            bool first=true;
            foreach(var child in shape.EnumerateArray())
            {
                Space();
                if(!first){if(a>=line.Length||line[a]!=',')return false;a++;}
                if(child.ValueKind==JsonValueKind.Object)
                {
                    if(!child.TryGetProperty("key",out var key)||!child.TryGetProperty("value",out var value)||
                        !Match(key,depth+1))return false;
                    Space();
                    if(a>=line.Length||line[a]!='=')return false;
                    a++;
                    if(!Match(value,depth+1))return false;
                }
                else if(!Match(child,depth+1))return false;
                first=false;
            }
            Space();
            if(a>=line.Length||line[a]!=')')return false;
            a++;return true;
        }
        if(!Match(row.GetProperty("literalPathShape"),0))return null;
        Space();
        return a==line.Length&&ranges.Count is >0 and <=16?ranges.ToArray():null;
    }
    private sealed record ConstantRange(TypedRange typed,int line);
    // Exact literal grammar is shared with the single-line matcher.
    // The declaration anchor remains on its original line; every
    // individual path leaf must fit within a single physical line.
    private static ConstantRange[]? LocateConstantRanges(string[] lines,int declarationLine,string oldPath,string newPath,JsonElement row)
    {
        const int maxLines=16;
        var first=lines[declarationLine-1];
        var single=LocateConstants(first,oldPath,newPath,row);
        if(single is not null)return single.Select(e=>new ConstantRange(e,declarationLine)).ToArray();
        if(!first.Contains('='))return null;
        var pieces=new List<(int line,int offset,int length)>();
        var flat=new System.Text.StringBuilder();
        int depth=0;
        for(int i=declarationLine-1;i<lines.Length&&i<declarationLine-1+maxLines;i++)
        {
            var physical=lines[i];
            if(physical.Length>MaxLine||!physical.All(char.IsAscii)||
                physical.IndexOfAny(['"','\'','\\','#','{','}',';'])>=0||
                physical.Contains("//")||physical.Contains("/*")||physical.Contains("*/")||
                flat.Length+physical.Length+1>MaxLine)return null;
            if(i>declarationLine-1)flat.Append(' ');
            pieces.Add((i+1,flat.Length,physical.Length));
            flat.Append(physical);
            foreach(char c in physical)
            {
                if(c=='(')depth++;
                else if(c==')'&&--depth<0)return null;
            }
            if(depth!=0)continue;
            if(pieces.Count<2)return null;
            var ranges=LocateConstants(flat.ToString(),oldPath,newPath,row);
            if(ranges is null)return null;
            var result=new List<ConstantRange>();
            foreach(var item in ranges)
            {
                int start=item.range.startColumn-1,end=item.range.endColumnExclusive-1;
                if(item.nameColumn<1||item.nameColumn>first.Length)return null;
                var edit=pieces.Where(s=>start>=s.offset&&end<=s.offset+s.length&&start<end).ToArray();
                if(edit.Length!=1)return null;
                result.Add(new(new(new(start-edit[0].offset+1,end-edit[0].offset+1),
                    item.nameColumn,item.expectedText,item.newText),edit[0].line));
            }
            return result.ToArray();
        }
        return null;
    }
    internal static async Task<string> Enrich(Workspace workspace,string preview,bool declarations,CancellationToken token,bool typedDeclarations=false,bool constants=false)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.TryGetProperty("error",out _))return preview;
        var revision=root.GetProperty("revision").GetInt64();
        var rows=root.GetProperty(typedDeclarations?"dependencies":declarations?"inventory":"references").GetProperty("items").EnumerateArray().ToArray();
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
            bool parentAssignment=typedDeclarations&&kind=="explicit_parent_type";
            bool returnDeclaration=typedDeclarations&&kind=="procedure_return_type";
            bool memberDeclaration=typedDeclarations&&!parentAssignment&&!returnDeclaration;
            bool localDeclaration=!typedDeclarations&&!declarations&&!constants&&kind=="local_type";
            if(constants?(kind!="constant_typepath"||row.GetProperty("literalPathShape").ValueKind==JsonValueKind.Null||
                    row.GetProperty("declarationSymbolId").ValueKind!=JsonValueKind.String):
                typedDeclarations?kind is not ("field_type" or "parameter_type" or "explicit_parent_type" or "procedure_return_type"):
                declarations?kind!="moved_type":kind is not ("type_expression" or "constructor_type" or "local_type"))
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
                var constantRanges=constants?LocateConstantRanges(source.lines,line,oldPath,newPath,row):null;
                var typed=memberDeclaration?LocateTyped(text,oldPath,newPath,row):
                    localDeclaration?LocateLocal(text,oldPath,newPath,row):returnDeclaration?LocateReturn(text,oldPath,newPath,row):
                    constants?constantRanges?.FirstOrDefault()?.typed:null;
                int queryLine=line,editLine=line;
                if(constants&&constantRanges is {Length:>0})queryLine=editLine=constantRanges[0].line;
                if(typed is null&&(returnDeclaration||typedDeclarations&&kind=="parameter_type"))
                {
                    var multiline=LocateMultiline(source.lines,line,oldPath,newPath,row,returnDeclaration);
                    if(multiline is not null)
                    {
                        typed=multiline.typed;editLine=multiline.editLine;queryLine=multiline.queryLine;
                    }
                }
                var range=parentAssignment?LocateParent(text,oldPath):
                    memberDeclaration||localDeclaration||returnDeclaration||constants?typed?.range:Locate(text,oldPath,column,declarations);
                if(range is null)
                {
                    reviewOnly++;
                    return new {status="review_only",reason="unsupported_or_ambiguous_source_syntax",
                        file=source.file,line,parserColumn=column,sourceLineLength=text.Length,
                        exactAbsoluteHeader=declarations&&text.Trim()==oldPath,
                        asciiLine=text.All(char.IsAscii)};
                }
                var identity=JsonSerializer.Serialize(new object[]{1,"type",oldPath});
                var declarationId=memberDeclaration||constants?row.GetProperty("declarationSymbolId").GetString():null;
                if(constants)
                {
                    if(!row.GetProperty("targetResolved").GetBoolean())return Reject("unresolved_constant_target");
                    using var fieldAnswer=JsonDocument.Parse(await workspace.Graph("native_definition",full,
                        JsonSerializer.Serialize(new {line,column=typed!.nameColumn}),false,0,1,ct,expectedRevision:revision));
                    if(!fieldAnswer.RootElement.TryGetProperty("items",out var fieldItems)||fieldItems.GetArrayLength()!=1)
                        return Reject("constant_field_declaration_not_verified");
                    var field=fieldItems[0];
                    if(field.GetProperty("kind").GetString()!="var"||field.GetProperty("resolution").GetString()!="field_declaration"||
                        field.GetProperty("symbolId").GetString()!=declarationId||
                        field.GetProperty("owner").GetString()!=row.GetProperty("owner").GetString()||
                        field.GetProperty("name").GetString()!=row.GetProperty("name").GetString()||
                        field.GetProperty("location").GetProperty("file").GetString()!=point.GetProperty("file").GetString()||
                        field.GetProperty("location").GetProperty("line").GetInt32()!=line)
                        return Reject("constant_field_identity_or_role_mismatch");
                }
                if((memberDeclaration&&declarationId is null)||((typedDeclarations||localDeclaration)&&!row.GetProperty("targetResolved").GetBoolean()))
                    return Reject("unresolved_declaration_or_type");
                var expectedIdentity=memberDeclaration?declarationId:localDeclaration||returnDeclaration?null:identity;
                var expectedKind=memberDeclaration?(kind=="field_type"?"var":"parameter"):localDeclaration?"local":returnDeclaration?"proc":"type";
                var expectedRole=memberDeclaration?(kind=="field_type"?"field_declaration":"parameter_declaration"):
                    localDeclaration?"local_declaration":returnDeclaration?"procedure_declaration":declarations?"type_declaration":"absolute_type";
                int lastSegment=(constants?null:typed?.nameColumn)??range.startColumn+oldPath.LastIndexOf('/')+1;
                // Resolve the complete path on the final identifier, not
                // merely a common ancestor prefix.
                using var answer=JsonDocument.Parse(await workspace.Graph("native_definition",full,
                    JsonSerializer.Serialize(new {line=queryLine,column=lastSegment}),false,0,1,ct,expectedRevision:revision));
                if(!answer.RootElement.TryGetProperty("items",out var items)||items.GetArrayLength()!=1)
                {
                    reviewOnly++;
                    return new {status="review_only",reason="definition_not_verified",file=source.file,line,
                        parserColumn=column,queryColumn=lastSegment,
                        nativeStatus=answer.RootElement.TryGetProperty("status",out var nativeStatus)?nativeStatus.GetString():null,
                        annotationDiagnostics=answer.RootElement.TryGetProperty("annotationDiagnostics",out var diagnostics)?diagnostics.GetInt32():(int?)null};
                }
                var symbol=items[0];
                bool SameDeclarationLine()
                {
                    if(!symbol.TryGetProperty("location",out var location)||location.ValueKind!=JsonValueKind.Object)return false;
                    return location.GetProperty("file").GetString()==point.GetProperty("file").GetString()&&
                        location.GetProperty("line").GetInt32()==queryLine;
                }
                bool DeclaredPath(string property)=>symbol.TryGetProperty(property,out var type)&&type.ValueKind==JsonValueKind.Array&&
                    "/"+string.Join("/",type.EnumerateArray().Select(p=>p.GetString()))==oldPath;
                if((expectedIdentity is not null&&symbol.GetProperty("symbolId").GetString()!=expectedIdentity)||
                    symbol.GetProperty("kind").GetString()!=expectedKind||
                    symbol.GetProperty("resolution").GetString()!=expectedRole||
                    (typedDeclarations&&kind=="field_type"&&symbol.GetProperty("owner").GetString()!=row.GetProperty("owner").GetString())||
                    (typedDeclarations&&kind=="parameter_type"&&!DeclaredPath("declaredType"))||
                    (localDeclaration&&(!SameDeclarationLine()||!DeclaredPath("declaredType")||
                        symbol.GetProperty("name").GetString()!=row.GetProperty("name").GetString()))||
                    (returnDeclaration&&(!SameDeclarationLine()||!DeclaredPath("declaredReturnType")||
                        symbol.GetProperty("name").GetString()!=row.GetProperty("name").GetString()||
                        symbol.GetProperty("owner").GetString()!=row.GetProperty("owner").GetString())))
                {
                    reviewOnly++;
                    return new {status="review_only",reason="symbol_identity_or_role_mismatch",
                        expectedSymbolId=expectedIdentity,actualSymbolId=symbol.GetProperty("symbolId").GetString(),
                        expectedResolution=expectedRole,
                        actualResolution=symbol.GetProperty("resolution").GetString()};
                }
                if(localDeclaration||returnDeclaration)
                {
                    declarationId=symbol.GetProperty("symbolId").GetString();
                    if(string.IsNullOrEmpty(declarationId))return Reject("unresolved_declaration_identity");
                }
                var additionalRanges=new List<object>();
                if(constants)
                {
                    foreach(var extra in constantRanges!.Skip(1))
                    {
                        using var extraAnswer=JsonDocument.Parse(await workspace.Graph("native_definition",full,
                            JsonSerializer.Serialize(new {line=extra.line,column=extra.typed.range.startColumn+oldPath.LastIndexOf('/')+1}),
                            false,0,1,ct,expectedRevision:revision));
                        if(!extraAnswer.RootElement.TryGetProperty("items",out var extraItems)||extraItems.GetArrayLength()!=1||
                            extraItems[0].GetProperty("symbolId").GetString()!=identity||
                            extraItems[0].GetProperty("kind").GetString()!="type"||
                            extraItems[0].GetProperty("resolution").GetString()!="absolute_type")
                            return Reject("repeated_constant_range_not_verified");
                        additionalRanges.Add(new {file=source.file,sha256=source.sha256,line=extra.line,
                            extra.typed.range.startColumn,extra.typed.range.endColumnExclusive,extra.typed.expectedText,extra.typed.newText,symbolId=identity});
                    }
                }
                checkedFiles[source.file]=source.sha256;
                verified++;
                return new {status="verified_source_candidate",file=source.file,sha256=source.sha256,line=editLine,
                    range.startColumn,range.endColumnExclusive,expectedText=typed?.expectedText??oldPath,newText=typed?.newText??newPath,
                    symbolId=identity,declarationSymbolId=declarationId,additionalRanges,automaticEdit=false,preprocessorOriginVerified=false};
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
            coverage=constants?
                "Direct folded prefab or pure nested path list tree (positional and associative) with exact literal RHS, field declaration identity and absolute type identity for each occurrence, including bounded multiline literal lists. Computed values, mixed lists, overrides, typed nulls, macros and complex syntax remain review-only. Current page only; no automatic edits.":
                typedDeclarations?
                "Bounded simple same-line field and bare parameter type ranges confirmed against native declaration identity/role, and explicit literal parent_type assignments confirmed against native type identity/role. Simple explicit return type suffixes and bounded multiline bare signatures are confirmed against native declaration identity and declared type. Each edited token stays on one physical line. Implicit parent changes, complex syntax and macro origin remain review-only. Current page only; no write authorization.":
                "Bounded same-line ASCII absolute-path candidates with native type identity, declaration/expression role and original file SHA-256. Simple standalone typed locals are confirmed against native local declaration role, name, same source line and declared type. Loop/catch locals, macro origin, multiline context, all reopenings and inheritance rewrite proof remain outside coverage. Current page only; no automatic edits."});
        return JsonSerializer.Serialize(output);
    }
}
