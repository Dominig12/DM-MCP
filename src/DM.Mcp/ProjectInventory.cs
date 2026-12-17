using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.FileSystemGlobbing;

internal static class ProjectInventory
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dm",".dme",".dmm",".dmi",".dmf",".dms",".dmp",".png",".jpg",".jpeg",".gif",".bmp",".ogg",".wav",".mid",".midi",".mp3",".webp",".toml"
    };
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    { ".git", ".svn", ".hg", "node_modules", ".vs", ".idea", "bin", "obj", ".cache" };
    private sealed record Entry(string file, string extension, long bytes);
    internal static async Task<string> List(Workspace workspace, string extension, string query, bool classifyIncludes, int offset, int limit, string? expectedSnapshot, long? expectedRevision, CancellationToken token, string[]? include=null, string[]? exclude=null)
    {
        var matcher=RepositorySurvey.Globs(include,exclude);
        if (extension.Length != 0 && !Extensions.Contains(extension.StartsWith('.') ? extension : "." + extension))
            throw new ArgumentException("Unsupported inventory extension.");
        if (extension.Length != 0 && !extension.StartsWith('.')) extension = "." + extension;
        var entries = new List<Entry>();
        var pending = new Stack<string>();
        pending.Push(workspace.Root);
        var examined = 0;
        var skipped = 0;
        var inaccessible = 0;
        bool truncated = false;
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var full in Directory.EnumerateFileSystemEntries(folder))
                {
                    token.ThrowIfCancellationRequested();
                    if (++examined > 200_000) { truncated = true; break; }
                    try
                    {
                        var attributes = File.GetAttributes(full);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (SkippedDirectories.Contains(Path.GetFileName(full))) skipped++; else pending.Push(full);
                            continue;
                        }
                        var ext = Path.GetExtension(full);
                        if (!Extensions.Contains(ext)) continue;
                        entries.Add(new Entry(Path.GetRelativePath(workspace.Root, full).Replace('\\','/'), ext.ToLowerInvariant(), new FileInfo(full).Length));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { inaccessible++; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { inaccessible++; }
            if (truncated) break;
        }
        entries.Sort((a,b) => StringComparer.Ordinal.Compare(a.file,b.file));
        var snapshot = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries))).ToLowerInvariant();
        if (expectedSnapshot is not null && !string.Equals(expectedSnapshot,snapshot,StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(new { error = "Inventory changed; restart pagination.", snapshot });
        var matches = entries.Where(e => (extension.Length == 0 || e.extension.Equals(extension,StringComparison.OrdinalIgnoreCase))
            && e.file.Contains(query,StringComparison.OrdinalIgnoreCase)&&matcher.Match(e.file).HasMatches).ToArray();
        var start = Math.Clamp(offset,0,matches.Length);
        var page = matches.Skip(start).Take(Math.Clamp(limit,1,100)).ToArray();
        var membership = new Dictionary<string,bool>(StringComparer.Ordinal);
        long? revision = null;
        bool? semanticPartial = null;
        string? activeDme = null;
        if (classifyIncludes)
        {
            activeDme = Path.GetRelativePath(workspace.Root,workspace.Dme()).Replace('\\','/');
            using var answer = JsonDocument.Parse(await workspace.Graph("pp_membership","",JsonSerializer.Serialize(page.Select(e=>e.file)),false,0,100,token,expectedRevision:expectedRevision));
            var root = answer.RootElement;
            if (root.TryGetProperty("error",out _)) return root.GetRawText();
            revision = root.GetProperty("revision").GetInt64();
            semanticPartial = root.GetProperty("partial").GetBoolean();
            membership = root.GetProperty("files").EnumerateArray().ToDictionary(v=>v.GetProperty("file").GetString()!,v=>v.GetProperty("observedInIncludes").GetBoolean(),StringComparer.Ordinal);
        }
        return JsonSerializer.Serialize(new {
            snapshot, revision, semanticPartial, activeDme, examined, skipped, inaccessible, truncated, include, exclude,
            filteredTotals = matches.GroupBy(e=>e.extension).OrderBy(g=>g.Key).Select(g=>new { extension=g.Key, files=g.Count(), bytes=g.Sum(e=>e.bytes) }),
            totals = entries.GroupBy(e=>e.extension).OrderBy(g=>g.Key).Select(g=>new { extension=g.Key, files=g.Count(), bytes=g.Sum(e=>e.bytes) }),
            files = new { total=matches.Length, offset=start, nextOffset=start+page.Length<matches.Length?(int?)(start+page.Length):null,
                items=page.Select(e=>new { e.file,e.extension,e.bytes, inclusion=!classifyIncludes?"not_checked":
                    string.Equals(e.file,activeDme,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)?"active_environment":
                    membership[e.file]?"observed_in_active_includes":"not_observed" }) },
            coverage = "Selected BYOND/source/resource extensions; common metadata/build/dependency directories and links skipped. Inventory fingerprint covers paths and sizes, not file contents. Not observed in active includes does not mean unused; resources may be referenced without #include."
        });
    }
}
