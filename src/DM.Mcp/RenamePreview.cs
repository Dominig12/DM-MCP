using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// A reference-based candidate planner, not a fully sound rename engine.
// SpacemanDMM returns point locations, sometimes at the start of a path or
// statement. Never convert an approximate point into an executable edit.
internal sealed class RenamePreview(Workspace workspace)
{
    internal sealed record Point(string uri, int line, int column);
    internal sealed record Source(string file, string sha256, string[] lines, string text);
    private sealed record Candidate(Point Point, SortedSet<string> Roles);
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxFiles = 100;
    private readonly Dictionary<string, Source> sources = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> unreadable = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long bytesRead;
    private static readonly Regex Identifier = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "if","else","while","do","for","switch","return","break","continue","goto","spawn","try","catch","throw",
        "var","proc","verb","set","new","del","null","in","as","to","step","global","static","const","tmp",
        "src","usr","args","world","parent_type","list"
    };
    public static void ValidateName(string name)
    {
        if (!Identifier.IsMatch(name) || Reserved.Contains(name))
            throw new ArgumentException("Expected a non-reserved ASCII DM identifier (1-128 characters).");
    }
    private static bool IsIdent(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    private static bool IsAscii(string s) => s.All(char.IsAscii);
    private static bool IsToken(string line, int start, string name)
        => start >= 0 && start <= line.Length - name.Length
           && line.AsSpan(start, name.Length).SequenceEqual(name.AsSpan())
           && (start == 0 || !IsIdent(line[start - 1]))
           && (start + name.Length == line.Length || !IsIdent(line[start + name.Length]));
    private void RejectLinks(string full)
    {
        // Workspace itself is explicitly trusted, but do not traverse links
        // inside it for previewed file edits.
        var relative = Path.GetRelativePath(workspace.Root, full);
        var current = workspace.Root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked workspace path.");
        }
    }
    internal Source Load(string full)
    {
        if (sources.TryGetValue(full, out var source)) return source;
        if (unreadable.Contains(full)) throw new IOException("Previously skipped source.");
        try
        {
            if (sources.Count >= MaxFiles) throw new IOException("Preview file limit reached.");
            RejectLinks(full);
            var length = new FileInfo(full).Length;
            if (length > MaxFileBytes || bytesRead + length > 32L * 1024 * 1024) throw new IOException("Preview byte limit reached.");
            var bytes = File.ReadAllBytes(full);
            if (bytes.Length > MaxFileBytes || bytesRead + bytes.Length > 32L * 1024 * 1024) throw new IOException("Preview byte limit reached.");
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.StartsWith('\uFEFF')) text = text[1..];
            source = new Source(Path.GetRelativePath(workspace.Root, full).Replace('\\','/'),
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), text.Replace("\r\n","\n").Split('\n'), text);
            sources.Add(full, source);
            bytesRead += bytes.Length;
            return source;
        }
        catch { unreadable.Add(full); throw; }
    }
    internal (string Name, int Start) Origin(Source source, int line, int column)
    {
        if (line < 1 || line > source.lines.Length) throw new ArgumentException("Invalid one-based line.");
        var text = source.lines[line - 1];
        var start = column - 1;
        if (!IsAscii(text) || start < 0 || start >= text.Length || !IsIdent(text[start]))
            throw new ArgumentException("Place cursor on an ASCII identifier on an ASCII source line.");
        var end = start + 1;
        while (start > 0 && IsIdent(text[start - 1])) start--;
        while (end < text.Length && IsIdent(text[end])) end++;
        var name = text[start..end];
        ValidateName(name);
        return (name, start);
    }
    private static IEnumerable<JsonElement> Locations(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array)
            foreach (var item in data.EnumerateArray()) yield return item;
        else if (data.ValueKind == JsonValueKind.Object) yield return data;
    }
    private static Point? Parse(JsonElement e)
    {
        if (!e.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String ||
            !e.TryGetProperty("range", out var range) || !range.TryGetProperty("start", out var start) ||
            !start.TryGetProperty("line", out var line) || !line.TryGetInt32(out var l) ||
            !start.TryGetProperty("character", out var column) || !column.TryGetInt32(out var c) || l < 0 || c < 0) return null;
        return new Point(uri.GetString()!, l, c);
    }
    private object Render(Candidate candidate, string oldName, string newName)
    {
        var p = candidate.Point;
        string? file = null;
        string? sha256 = null;
        int? candidateColumn = null;
        string? excerpt = null;
        string status;
        object? replacement = null;
        try
        {
            if (!Uri.TryCreate(p.uri, UriKind.Absolute, out var uri) || !uri.IsFile)
                throw new IOException("Non-workspace or builtin location.");
            var full = workspace.FileInRoot(uri.LocalPath, ".dm");
            var source = Load(full);
            file = source.file;
            sha256 = source.sha256;
            if (p.line >= source.lines.Length) throw new IOException("Line is outside source.");
            var line = source.lines[p.line];
            excerpt = line.Length > 500 ? line[..500] : line;
            if (!IsAscii(line)) status = "non_ascii_coordinate_review";
            else if (IsToken(line, p.column, oldName))
            {
                status = "exact_token_candidate";
                replacement = new { line = p.line + 1, startColumn = p.column + 1,
                    endColumnExclusive = p.column + oldName.Length + 1, expectedText = oldName, newText = newName };
            }
            else
            {
                // Approximate upstream positions are exposed only as review
                // hints. Never guess a replacement range.
                var matches = new List<int>();
                for (int i = 0; i <= line.Length - oldName.Length; i++)
                    if (IsToken(line, i, oldName)) { matches.Add(i); if (matches.Count > 1) break; }
                if (matches.Count == 1) candidateColumn = matches[0] + 1;
                status = matches.Count == 1 ? "approximate_position_review" : "token_mismatch_review";
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { status = "unavailable_source_review"; }
        return new { uri = p.uri, file, sha256, line = p.line + 1, column = p.column + 1,
            roles = candidate.Roles, status, candidateColumn, excerpt, replacement };
    }
    // Native points are one-based DM lexer coordinates. Only ASCII source
    // lines can become exact token candidates, using the same renderer as LSP.
    private object? NativePoint(JsonElement point)
    {
        if(point.ValueKind!=JsonValueKind.Object||
            !point.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String||
            !point.TryGetProperty("line",out var line)||!line.TryGetInt32(out var l)||l<1||
            !point.TryGetProperty("column",out var col)||!col.TryGetInt32(out var c)||c<1)return null;
        try
        {
            var uri=new Uri(workspace.FileInRoot(file.GetString()!,".dm")).AbsoluteUri;
            return new {uri,range=new {start=new {line=l-1,character=c-1}}};
        }
        catch(ArgumentException){return null;}
    }
    // A semantic declaration point can be positioned at the delimiter
    // following the name. Only propose a unique token on that same line;
    // the caller must independently verify its native declaration identity.
    internal Point? DeclarationToken(JsonElement declaration,string oldName)
    {
        if(NativePoint(declaration) is not object raw)return null;
        var point=Parse(JsonSerializer.SerializeToElement(raw));
        if(point is null)return null;
        try
        {
            var source=Load(workspace.FileInRoot(new Uri(point.uri).LocalPath,".dm"));
            if(point.line>=source.lines.Length)return null;
            var line=source.lines[point.line];
            if(!IsAscii(line))return null;
            if(IsToken(line,point.column,oldName))return null;
            int match=-1;
            for(int i=0;i<=line.Length-oldName.Length;i++)
            {
                if(!IsToken(line,i,oldName))continue;
                if(match>=0)return null;
                match=i;
            }
            return match<0?null:point with {column=match};
        }
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {return null;}
    }
    internal string BuildNative(Source originSource,Point origin,string oldName,string newName,
        JsonElement references,JsonElement symbols,JsonElement scopeConflicts,int offset,int limit,long revision,Point? verifiedDeclaration=null)
    {
        var definitions=new List<object>();
        var uses=new List<object>();
        var resolved=references.TryGetProperty("symbol",out var symbol)&&symbol.ValueKind==JsonValueKind.Object
            &&symbol.TryGetProperty("name",out var name)&&name.GetString()==oldName;
        if(resolved)
        {
            Point? originalDeclaration=null;
            if(symbol.TryGetProperty("declarationLocation",out var declaration)&&NativePoint(declaration) is object d)
            {
                originalDeclaration=Parse(JsonSerializer.SerializeToElement(d));
                definitions.Add(verifiedDeclaration is null?d:new {uri=verifiedDeclaration.uri,range=new {start=new {line=verifiedDeclaration.line,character=verifiedDeclaration.column}}});
            }
            if(symbol.TryGetProperty("location",out var location)&&NativePoint(location) is object p)
            {
                // Do not retain a second approximate copy of the same
                // declaration after its token has been verified.
                if(verifiedDeclaration is null||Parse(JsonSerializer.SerializeToElement(p))!=originalDeclaration)definitions.Add(p);
            }
            if(references.TryGetProperty("items",out var items)&&items.ValueKind==JsonValueKind.Array)
                foreach(var item in items.EnumerateArray())
                    if(item.TryGetProperty("location",out var loc)&&NativePoint(loc) is object u)uses.Add(u);
        }
        var collisions=symbols.TryGetProperty("items",out var rows)&&rows.ValueKind==JsonValueKind.Array
            ? rows : JsonSerializer.SerializeToElement(Array.Empty<object>());
        var result=Build(originSource,origin,oldName,newName,JsonSerializer.SerializeToElement(definitions),
            JsonSerializer.SerializeToElement(uses),JsonSerializer.SerializeToElement(Array.Empty<object>()),
            collisions,offset,limit,revision,"native",resolved);
        var data=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(result)!;
        data["symbolId"]=resolved&&symbol.TryGetProperty("symbolId",out var identity)&&identity.ValueKind==JsonValueKind.String
            ?identity.Clone():JsonSerializer.SerializeToElement<string?>(null);
        data["scopeConflicts"]=scopeConflicts.Clone();
        data["nativeCoverage"]=JsonSerializer.SerializeToElement(new {
            referenceTotal=references.TryGetProperty("total",out var total)?total.GetInt32():0,
            referenceCandidates=uses.Count,
            referencePageTruncated=references.TryGetProperty("nextOffset",out var next)&&next.ValueKind!=JsonValueKind.Null,
            referenceScope=references.TryGetProperty("scope",out var scope)?scope.GetString():"symbol-specific",
            collisionSearchTruncated=symbols.TryGetProperty("nextOffset",out var sn)&&sn.ValueKind!=JsonValueKind.Null,
            virtualImplementationsIncluded=false
        });
        return JsonSerializer.Serialize(data);
    }
    internal string Build(Source originSource, Point origin, string oldName, string newName,
        JsonElement definitions, JsonElement references, JsonElement implementations, JsonElement symbols,
        int offset, int limit, long revision, string backend="lsp", bool? symbolResolved=null)
    {
        var candidates = new Dictionary<Point, Candidate>();
        int malformed = 0;
        void Add(Point p, string role)
        {
            if (!candidates.TryGetValue(p, out var c)) candidates[p] = c = new Candidate(p, new SortedSet<string>(StringComparer.Ordinal));
            c.Roles.Add(role);
        }
        void AddAll(JsonElement data, string role)
        {
            foreach (var e in Locations(data))
            {
                var point = Parse(e);
                if (point is null) malformed++; else Add(point, role);
            }
        }
        AddAll(definitions, "definition");
        AddAll(references, "reference");
        AddAll(implementations, "implementation");
        var resolved = symbolResolved ?? (candidates.Count > 0);
        if (resolved) Add(origin, "origin");
        var ordered = candidates.Values.OrderBy(c => c.Point.uri, StringComparer.Ordinal)
            .ThenBy(c => c.Point.line).ThenBy(c => c.Point.column).ToArray();
        var start = Math.Clamp(offset, 0, ordered.Length);
        var page = new List<object>();
        var chars = 0;
        foreach (var c in ordered.Skip(start).Take(Math.Clamp(limit, 1, 100)))
        {
            var item = Render(c, oldName, newName);
            chars += JsonSerializer.Serialize(item).Length;
            if (chars > 80000) break;
            page.Add(item);
        }
        var end = start + page.Count;
        var collisions = Locations(symbols).Where(e => e.TryGetProperty("name", out var name) &&
            name.ValueKind == JsonValueKind.String && string.Equals(name.GetString(), newName, StringComparison.OrdinalIgnoreCase)).ToArray();
        // These are global name matches, not a scope-aware conflict proof.
        return JsonSerializer.Serialize(new {
            oldName, newName, revision, backend, resolved, safeToApply = false, writesPerformed = false,
            origin = new { file = originSource.file, sha256 = originSource.sha256, line = origin.line + 1, column = origin.column + 1 },
            coverage = backend=="native"
                ? "Native declaration and first bounded reference page; fields/types use selected active files, locals/parameters use their source file, procedures/macros use supported project indexes. Virtual implementations are excluded. Dynamic references, approximate locations and declarations may be missing. Exact token candidates require semantic review."
                : "SpacemanDMM point locations. Reference indexing is asynchronous; dynamic references, macro expansions, local scopes and some declarations may be missing. Exact token candidates still require semantic review.",
            locations = new { total = ordered.Length, offset = start, returned = page.Count,
                nextOffset = end < ordered.Length && end > start ? (int?)end : null,
                oversizedItem = end == start && start < ordered.Length, malformedLocations = malformed, items = page },
            collisionHints = new { total = collisions.Length, items = collisions.Take(20), truncated = collisions.Length > 20,
                scopeVerified = false },
            referenceIndexCompleteness = "unknown"
        });
    }
}
