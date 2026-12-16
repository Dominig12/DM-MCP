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
    internal static async Task<string> TypeMoveMap(Workspace workspace,string file,string path,string destinationPath,int offset,int limit,
        long? expectedRevision,string? expectedSha256,CancellationToken token,bool overrideValues=false,bool includeSourceRanges=false,bool semanticCheck=false,bool combined=false)
    {
        if(combined&&(overrideValues||!semanticCheck))
            return JsonSerializer.Serialize(new {error="Combined map mode requires semanticCheck=true and overrideValues=false."});
        // Resolve the source/destination against the same semantic revision
        // before observing map dictionary entries. A prospective target need
        // not exist yet; collisions are evidence, not a map edit decision.
        using var sourceDoc=JsonDocument.Parse(await workspace.Graph("type_move",path,destinationPath,false,0,1,token,expectedRevision:expectedRevision));
        var source=sourceDoc.RootElement;
        if(source.TryGetProperty("error",out _))return source.GetRawText();
        var revision=source.GetProperty("revision").GetInt64();
        using var mapDoc=JsonDocument.Parse(await Run(workspace,file,".dmm",new {method=overrideValues?"map_type_move_overrides":"map_type_move",query=path,
            destination=destinationPath,offset=Math.Max(0,offset),limit=Math.Clamp(limit,1,100)},token));
        var map=mapDoc.RootElement;
        if(map.TryGetProperty("error",out _))return map.GetRawText();
        var hash=map.GetProperty("sha256").GetString();
        if(expectedSha256 is not null&&!string.Equals(expectedSha256,hash,StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(new {error="Map changed; restart type move analysis.",sha256=hash,revision});
        var page=map.GetProperty("references");
        var rows=page.GetProperty("items").EnumerateArray().ToArray();
        // Validate existing prefab paths, not projected paths that are
        // intentionally absent before moving the subtree.
        var paths=rows.Select(r=>r.GetProperty("path").GetString()!).Distinct(StringComparer.Ordinal).ToArray();
        using var knownDoc=JsonDocument.Parse(await workspace.Graph("resource_types","",JsonSerializer.Serialize(paths),false,0,100,token,expectedRevision:revision));
        var known=knownDoc.RootElement;
        if(known.TryGetProperty("error",out _))return known.GetRawText();
        var types=known.GetProperty("types").EnumerateArray().ToDictionary(r=>r.GetProperty("path").GetString()!,r=>r.GetProperty("known").GetBoolean(),StringComparer.Ordinal);
        var full=workspace.FileInRoot(file,".dmm");
        if(workspace.CurrentRevision!=revision||await Fingerprint(full,token)!=hash||workspace.CurrentRevision!=revision)
            return JsonSerializer.Serialize(new {error="Map or semantic revision changed during type move analysis.",revision=workspace.CurrentRevision});
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(map.GetRawText())!;
        var refs=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(page.GetRawText())!;
        refs["items"]=JsonSerializer.SerializeToElement(rows.Select(row=>{
            var entry=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(row.GetRawText())!;
            entry["targetResolved"]=JsonSerializer.SerializeToElement(types[row.GetProperty("path").GetString()!]);
            return entry;
        }).ToArray());
        output["references"]=JsonSerializer.SerializeToElement(refs);
        output["revision"]=JsonSerializer.SerializeToElement(revision);
        output["parseErrors"]=source.GetProperty("parseErrors").Clone();
        output["blockingTypeConflicts"]=source.GetProperty("blockingConflicts").Clone();
        output["unknownTypesOnPage"]=JsonSerializer.SerializeToElement(rows.Count(row=>!types[row.GetProperty("path").GetString()!]));
        if(includeSourceRanges||semanticCheck)
        {
            output["sourceRanges"]=JsonSerializer.SerializeToElement(await MapTypeMoveRanges.Inspect(full,hash!,map,types,token));
            if(semanticCheck)
            {
                JsonElement? overrideMap=null;
                if(combined)
                {
                    using var other=JsonDocument.Parse(await TypeMoveMap(workspace,file,path,destinationPath,0,100,revision,hash,token,
                        overrideValues:true,includeSourceRanges:true));
                    if(other.RootElement.TryGetProperty("error",out _))return other.RootElement.GetRawText();
                    overrideMap=other.RootElement.Clone();
                    output["overrideInventory"]=overrideMap.Value;
                }
                output["mapTrial"]=JsonSerializer.SerializeToElement(
                    source.GetProperty("blockingConflicts").GetInt32()!=0||source.GetProperty("parseErrors").GetInt32()!=0?
                        MapTypeMoveTrial.Review("type_move_conflict_or_parse_errors"):
                        await MapTypeMoveTrial.Run(workspace,full,hash!,path,destinationPath,revision,map,output["sourceRanges"],token,overrideValues,overrideMap));
            }
            if(workspace.CurrentRevision!=revision||await Fingerprint(full,token)!=hash||workspace.CurrentRevision!=revision)
                return JsonSerializer.Serialize(new {error="Map or semantic revision changed during source range inspection.",revision=workspace.CurrentRevision});
        }
        return JsonSerializer.Serialize(output);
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
