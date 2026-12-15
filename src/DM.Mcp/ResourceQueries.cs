using System.Text.Json;
using System.Security.Cryptography;

internal static class ResourceQueries
{
    internal static async Task<string> Run(Workspace workspace, string file, string extension, object options, CancellationToken token)
    {
        var full = workspace.FileInRoot(file, extension);
        // Do not follow links within the workspace for resource reads.
        var relative = Path.GetRelativePath(workspace.Root, full);
        var current = workspace.Root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Linked resource path is not supported.");
        }
        var before = new FileInfo(full);
        if (before.Length > 64L * 1024 * 1024) throw new ArgumentException("Resource exceeds 64 MiB.");
        var size = before.Length;
        var modified = before.LastWriteTimeUtc;
        var hash = await Fingerprint(full, token);
        var query = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(options))!;
        query["file"] = JsonSerializer.SerializeToElement(full);
        query["sha256"] = JsonSerializer.SerializeToElement(hash);
        var response = await workspace.Resource(query, token);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(response.GetRawText())!;
        var after = new FileInfo(full);
        if (after.Length != size || after.LastWriteTimeUtc != modified || await Fingerprint(full, token) != hash)
        {
            await workspace.ResetResources(token);
            return JsonSerializer.Serialize(new { error = "Resource changed during analysis; retry." });
        }
        data["sha256"] = JsonSerializer.SerializeToElement(hash);
        data["file"] = JsonSerializer.SerializeToElement(relative.Replace('\\','/'));
        data["fileBytes"] = JsonSerializer.SerializeToElement(size);
        data["modifiedUtc"] = JsonSerializer.SerializeToElement(modified);
        return JsonSerializer.Serialize(data);
    }
    private static async Task<string> Fingerprint(string file, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
    }
    internal static async Task<string> ValidateMap(Workspace workspace, string file, int offset, int limit, long? expectedRevision, string? expectedSha256, CancellationToken token)
    {
        using var resource = JsonDocument.Parse(await Run(workspace, file, ".dmm", new { method = "map_info", offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) }, token));
        var map = resource.RootElement;
        if (map.TryGetProperty("error", out _)) return map.GetRawText();
        var hash = map.GetProperty("sha256").GetString();
        if (expectedSha256 is not null && !string.Equals(expectedSha256, hash, StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(new { error = "Map changed; restart validation.", sha256 = hash });
        var page = map.GetProperty("types");
        var paths = page.GetProperty("items").EnumerateArray().Select(v => v.GetProperty("path").GetString()).ToArray();
        using var analysis = JsonDocument.Parse(await workspace.Graph("resource_types", "", JsonSerializer.Serialize(paths), false, 0, 100, token, expectedRevision: expectedRevision));
        var result = analysis.RootElement;
        if (result.TryGetProperty("error", out _)) return result.GetRawText();
        var known = result.GetProperty("types").EnumerateArray().ToDictionary(v => v.GetProperty("path").GetString()!, v => v.GetProperty("known").GetBoolean(), StringComparer.Ordinal);
        var items = page.GetProperty("items").EnumerateArray().Select(v => new {
            path = v.GetProperty("path").GetString(),
            count = v.GetProperty("count").GetUInt64(),
            known = known[v.GetProperty("path").GetString()!]
        }).ToArray();
        return JsonSerializer.Serialize(new { file, sha256 = hash, revision = result.GetProperty("revision"),
            parseErrors = result.GetProperty("parseErrors"), partial = result.GetProperty("partial"),
            types = new { total = page.GetProperty("total"), offset = page.GetProperty("offset"),
                nextOffset = page.GetProperty("nextOffset"), oversizedItem = page.GetProperty("oversizedItem"),
                items, unknownOnPage = items.Count(v => !v.known) },
            coverage = "Only placed types on this inventory page, against the active DME. Does not validate variables or runtime-created objects." });
    }
}
