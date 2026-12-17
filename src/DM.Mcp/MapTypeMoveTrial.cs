using System.Text;
using System.Text.Json;
using static SemanticSourceSnapshot;

// Separate map-only trial. It does not claim that projected types exist
// in the current DME. Prefab and override trials remain independent.
internal static class MapTypeMoveTrial
{
    internal sealed record Edit(int startByte,int endByteExclusive,string expectedText,string newText,string sha256);
    internal static object Review(string reason)=>new {status="review_only",reason,complete=false,safeToApply=false,workspaceWritesPerformed=false};
    internal static byte[] Apply(byte[] original,IEnumerable<Edit> edits,string source,string destination)
    {
        if(original.Length>RefactoringText.MaxBytes)throw new IOException("map_trial_source_size_limit");
        var ordered=edits.OrderBy(e=>e.startByte).ToArray();
        if(ordered.Length>RefactoringText.MaxEdits)throw new InvalidOperationException("map_trial_edit_capacity");
        var hash=Hash(original);
        using var buffer=new MemoryStream();
        int cursor=0;
        foreach(var edit in ordered)
        {
            if(edit.sha256!=hash||edit.startByte<cursor||edit.endByteExclusive<=edit.startByte||edit.endByteExclusive>original.Length||
                !edit.expectedText.All(char.IsAscii)||!edit.newText.All(char.IsAscii)||
                !(edit.expectedText==source||edit.expectedText.StartsWith(source+"/",StringComparison.Ordinal))||
                edit.newText!=destination+edit.expectedText[source.Length..]||
                !original.AsSpan(edit.startByte,edit.endByteExclusive-edit.startByte).SequenceEqual(Encoding.ASCII.GetBytes(edit.expectedText)))
                throw new InvalidOperationException("map_trial_range_changed_or_overlapping");
            buffer.Write(original,cursor,edit.startByte-cursor);
            buffer.Write(Encoding.ASCII.GetBytes(edit.newText));
            cursor=edit.endByteExclusive;
        }
        buffer.Write(original,cursor,original.Length-cursor);
        if(buffer.Length>RefactoringText.MaxBytes)throw new IOException("map_trial_output_size_limit");
        return buffer.ToArray();
    }
    private static bool Complete(JsonElement map,JsonElement ranges,out int total)
    {
        var page=map.GetProperty("references");
        total=page.GetProperty("totalObserved").GetInt32();
        return total>=0&&total<=100&&!map.GetProperty("scanLimited").GetBoolean()&&
            page.GetProperty("offset").GetInt32()==0&&page.GetProperty("nextOffset").ValueKind==JsonValueKind.Null&&
            !page.GetProperty("oversizedItem").GetBoolean()&&page.GetProperty("omittedByInventoryCap").GetInt32()==0&&
            page.GetProperty("items").GetArrayLength()==total&&ranges.GetProperty("verified").GetInt32()==total&&
            ranges.GetProperty("items").GetArrayLength()==total;
    }
    internal static async Task<object> Run(Workspace workspace,string file,string hash,string source,string destination,long revision,
        JsonElement map,JsonElement ranges,CancellationToken token,bool overrideValues=false,JsonElement? overrideMap=null)
    {
        bool combined=overrideMap.HasValue;
        int overrideTotal=0;
        if(!Complete(map,ranges,out int total)||
            (combined&&(!Complete(overrideMap!.Value,overrideMap.Value.GetProperty("sourceRanges"),out overrideTotal)||
                overrideMap.Value.GetProperty("sha256").GetString()!=hash||
                overrideMap.Value.GetProperty("revision").GetInt64()!=revision))||
            total+overrideTotal>100||(!combined&&total==0))
            return Review("complete_bounded_prefab_inventory_required");
        if(total+overrideTotal==0)
            return new {status="no_map_dependencies_observed",beforeSha256=hash,afterSha256=hash,edits=0,inventoryRows=0,
                complete=false,safeToApply=false,workspaceWritesPerformed=false};
        DirectoryInfo? temporary=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var ct=timeout.Token;
        try
        {
            var edits=new List<Edit>();
            var rangeSets=combined?new[]{(ranges,false),(overrideMap!.Value.GetProperty("sourceRanges"),true)}:
                new[]{(ranges,overrideValues)};
            foreach(var (rangeSet,allowExtras) in rangeSets)
            foreach(var item in rangeSet.GetProperty("items").EnumerateArray())
            {
                if(item.GetProperty("status").GetString()!="verified_source_candidate")return Review("map_trial_range_not_verified");
                var first=item.Deserialize<Edit>()!;
                edits.Add(first);
                if(item.TryGetProperty("additionalRanges",out var extras))
                {
                    if(!allowExtras||extras.GetArrayLength()>15)return Review("map_trial_extra_range_capacity");
                    foreach(var extra in extras.EnumerateArray())
                    {
                        var edit=extra.Deserialize<Edit>()!;
                        if(edit.sha256!=first.sha256||edit.expectedText!=first.expectedText||edit.newText!=first.newText||
                            edit.startByte<first.endByteExclusive)return Review("map_trial_extra_range_identity_mismatch");
                        edits.Add(edit);
                    }
                }
            }
            if(edits.Count>100||edits.Any(e=>e.sha256!=hash))return Review("map_trial_range_identity_mismatch");
            var executable=workspace.Tool("dm-mcp-resources","DM_MCP_RESOURCES");
            if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable))return Review("absolute_resource_worker_required");
            var workerHash=await WorkerHash(executable,ct);
            byte[] original;
            await using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(stream.Length>RefactoringText.MaxBytes)return Review("map_trial_size_limit");
                original=new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(original,ct);
                if(stream.ReadByte()!=-1||Hash(original)!=hash)return Review("map_trial_source_changed");
            }
            var changed=Apply(original,edits,source,destination);
            var changedHash=Hash(changed);
            temporary=Directory.CreateTempSubdirectory("dm-mcp-map-move-");
            if(Inside(workspace.Root,temporary.FullName))return Review("temporary_directory_inside_workspace");
            var before=Path.Combine(temporary.FullName,"before.dmm");
            var after=Path.Combine(temporary.FullName,"after.dmm");
            await File.WriteAllBytesAsync(before,original,ct);
            await File.WriteAllBytesAsync(after,changed,ct);
            var psi=workspace.StartInfo(executable,[]);
            psi.WorkingDirectory=temporary.FullName;
            using var graph=new GraphSession(psi);
            await graph.Initialize(ct);
            var baseline=GraphSession.ResultOrError(await graph.Query(new {method="map_move_shape",file=before,sha256=hash,source,destination,overrideValues,combined},ct));
            var actual=GraphSession.ResultOrError(await graph.Query(new {method="map_move_shape",file=after,sha256=changedHash,overrideValues,combined},ct));
            if(baseline.TryGetProperty("error",out var beforeError))return Review(beforeError.GetString()??"baseline_map_parse_failed");
            if(actual.TryGetProperty("error",out var afterError))return Review(afterError.GetString()??"modified_map_parse_failed");
            if(workspace.CurrentRevision!=revision||workerHash!=await WorkerHash(executable,ct)||
                Hash(await File.ReadAllBytesAsync(before,ct))!=hash||Hash(await File.ReadAllBytesAsync(after,ct))!=changedHash)
                return Review("map_trial_inputs_changed");
            var differences=new List<string>();
            foreach(var key in new[]{"width","height","levels","tileCount","keyLength","dictionaryEntries","prefabs","overrideValues",
                "dictionarySha256","overridesSha256","gridSha256"})
                if(baseline.GetProperty(key).GetRawText()!=actual.GetProperty(key).GetRawText())differences.Add(key);
            if(baseline.GetProperty("projectedPrefabs").GetInt32()!=(overrideValues?0:total))differences.Add("projectedPrefabCount");
            int expectedOverrides=combined?overrideMap!.Value.GetProperty("affectedOverrideValues").GetInt32():
                overrideValues?map.GetProperty("affectedOverrideValues").GetInt32():0;
            if(baseline.GetProperty("projectedOverrideValues").GetInt32()!=expectedOverrides)
                differences.Add("projectedOverrideValueCount");
            return new {status=differences.Count==0?"observed_map_shape_consistent":"map_shape_mismatch_observed",
                beforeSha256=hash,afterSha256=changedHash,workerSha256=workerHash,edits=edits.Count,inventoryRows=total+overrideTotal,combined,prefabRows=overrideValues?0:total,overrideRows=combined?overrideTotal:overrideValues?total:0,
                beforeBytes=original.Length,afterBytes=changed.Length,physicalEdits=edits.OrderBy(e=>e.startByte),differences,baseline,actual,
                overridesMigrated=(overrideValues||combined)&&differences.Count==0,complete=false,safeToApply=false,workspaceWritesPerformed=false,
                coverage=combined?"Combined isolated map projection of prefab paths and supported override literal shapes. Preserves dictionary order and grid; no moved-DME validation.":
                    overrideValues?"Isolated override-only projection of supported literal path trees, unchanged outer prefab dictionary/order and grid. Other parsed values compared by display. No moved-DME validation.":
                    "Isolated map-only projected prefab dictionary paths/order, unchanged parsed override evidence, dimensions and grid key sequence. Does not migrate override references or validate projected paths against a moved DME."};
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){return Review("map_trial_timeout");}
        catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {return Review(e.Message);}
        finally
        {
            if(temporary is not null)
                try{temporary.Delete(true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
