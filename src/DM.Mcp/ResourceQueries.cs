using System.Text.Json;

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
        var query = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(options))!;
        query["file"] = JsonSerializer.SerializeToElement(full);
        var log = await workspace.Run(workspace.Tool("dm-mcp-resources", "DM_MCP_RESOURCES"), [JsonSerializer.Serialize(query)], 120, token);
        using var result = JsonDocument.Parse(log);
        var root = result.RootElement;
        if (root.GetProperty("exitCode").GetInt32() != 0)
            throw new InvalidOperationException("Resource worker failed: " + root.GetProperty("stderr").GetString());
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(root.GetProperty("stdout").GetString()!)!;
        var after = new FileInfo(full);
        if (after.Length != size || after.LastWriteTimeUtc != modified)
            return JsonSerializer.Serialize(new { error = "Resource changed during analysis; retry." });
        data["file"] = JsonSerializer.SerializeToElement(relative.Replace('\\','/'));
        data["fileBytes"] = JsonSerializer.SerializeToElement(size);
        data["modifiedUtc"] = JsonSerializer.SerializeToElement(modified);
        return JsonSerializer.Serialize(data);
    }
}
