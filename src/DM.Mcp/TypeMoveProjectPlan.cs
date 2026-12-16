using System.Text.Json;
using static SemanticSourceSnapshot;

// Project-level inventory and staging, not authorization. Each map is
// separately trialed, and all observed inputs must retain their hashes.
internal static class TypeMoveProjectPlan
{
    private const int MaxMaps=16,MaxMapEdits=100;
    internal static async Task<string> Enrich(Workspace workspace,string preview,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.GetProperty("status").GetString()!="partial_text_candidates")return preview;
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        var revision=root.GetProperty("revision").GetInt64();
        var source=root.GetProperty("sourcePath").GetString()!;
        var destination=root.GetProperty("destinationPath").GetString()!;
        string Finish(object report)
        {
            output["projectPlan"]=JsonSerializer.SerializeToElement(report);
            return JsonSerializer.Serialize(output);
        }
        string Reject(string reason)=>Finish(new {status="review_only",reason,complete=false,safeToApply=false,writesPerformed=false,
            jointSemanticCheck=false});
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct=timeout.Token;
        try
        {
            if(workspace.CurrentRevision!=revision)return Reject("workspace_revision_changed");
            var manifest=await Scan(workspace.Root,null,ct);
            var lookup=manifest.ToDictionary(s=>s.file,Paths);
            var maps=manifest.Where(s=>Path.GetExtension(s.file).Equals(".dmm",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(maps.Length>MaxMaps)return Reject("project_map_capacity_exceeded");
            var files=new List<object>();
            var reports=new List<object>();
            var edits=new List<object>();
            int affected=0,unverified=0,mapEdits=0;
            foreach(var file in root.GetProperty("files").EnumerateArray())
            {
                var name=file.GetProperty("file").GetString()!;
                if(!lookup.TryGetValue(name,out var original)||original.sha256!=file.GetProperty("beforeSha256").GetString())
                    return Reject("dm_source_hash_changed");
                files.Add(new {file=name,kind="dm",beforeSha256=original.sha256,
                    afterSha256=file.GetProperty("afterSha256").GetString(),beforeBytes=original.bytes,
                    afterBytes=file.GetProperty("afterBytes").GetInt64()});
            }
            foreach(var map in maps)
            {
                ct.ThrowIfCancellationRequested();
                if(map.bytes>RefactoringText.MaxBytes)
                {
                    unverified++;
                    reports.Add(new {file=map.file,status="review_only",reason="map_source_size_limit",sha256=map.sha256});
                    continue;
                }
                using var result=JsonDocument.Parse(await ResourceQueries.TypeMoveMap(workspace,map.file,source,destination,
                    0,100,revision,map.sha256,ct,semanticCheck:true,combined:true));
                var response=result.RootElement;
                if(response.TryGetProperty("error",out var error))
                {
                    unverified++;
                    reports.Add(new {file=map.file,status="review_only",reason=error.GetString(),sha256=map.sha256});
                    continue;
                }
                var trial=response.GetProperty("mapTrial");
                var status=trial.GetProperty("status").GetString();
                if(status=="no_map_dependencies_observed")
                {
                    reports.Add(new {file=map.file,status,sha256=map.sha256});
                    continue;
                }
                if(status!="observed_map_shape_consistent")
                {
                    unverified++;
                    reports.Add(new {file=map.file,status,sha256=map.sha256,trial=trial.Clone()});
                    continue;
                }
                if(trial.GetProperty("beforeSha256").GetString()!=map.sha256)
                    return Reject("map_trial_hash_changed");
                var physical=trial.GetProperty("physicalEdits").Deserialize<MapTypeMoveTrial.Edit[]>()!;
                if(physical.Length!=trial.GetProperty("edits").GetInt32()||physical.Any(e=>e.sha256!=map.sha256))
                    return Reject("map_trial_edit_identity_mismatch");
                mapEdits+=physical.Length;
                if(mapEdits>MaxMapEdits)return Reject("project_map_edit_capacity_exceeded");
                affected++;
                foreach(var e in physical)edits.Add(new {file=map.file,e.startByte,e.endByteExclusive,e.expectedText,e.newText,e.sha256});
                files.Add(new {file=map.file,kind="dmm",beforeSha256=map.sha256,
                    afterSha256=trial.GetProperty("afterSha256").GetString(),beforeBytes=map.bytes,
                    afterBytes=trial.GetProperty("afterBytes").GetInt64()});
                reports.Add(new {file=map.file,status,sha256=map.sha256,trial=trial.Clone()});
            }
            var after=await Scan(workspace.Root,null,ct);
            if(workspace.CurrentRevision!=revision||!manifest.SequenceEqual(after))return Reject("project_inputs_changed");
            return Finish(new {status=unverified==0?"bounded_project_candidates":"partial_project_candidates",
                revision,mapFilesDiscovered=maps.Length,mapFilesInspected=maps.Length-unverified,affectedMaps=affected,unverifiedMaps=unverified,
                dmEdits=root.GetProperty("edits").GetArrayLength(),mapEditCount=mapEdits,mapEdits=edits,files,maps=reports,
                manifestSha256=Hash(JsonSerializer.SerializeToUtf8Bytes(manifest)),manifestFiles=manifest.Length,
                mapsInspected=unverified==0,complete=false,safeToApply=false,writesPerformed=false,jointSemanticCheck=false,
                coverage="Bounded workspace source snapshot (including DMM), independent combined map trials with shared revision and content fingerprints, and existing DM text candidates. Maps outside root, excluded VCS directories, dynamic paths, joint DME/map semantic validation and writes are not covered."});
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){return Reject("project_plan_timeout");}
        catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {return Reject(e.Message);}
    }
}
