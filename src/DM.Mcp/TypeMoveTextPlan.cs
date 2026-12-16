using System.Text.Json;

// A bounded dry-run of internally verified physical candidates only.
// Never persist a partial migration as an applicable transaction.
internal static class TypeMoveTextPlan
{
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private sealed record Edit(string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string symbolId);
    private sealed record Inventory(string kind,int totalObserved,int pageItems,int? nextOffset,bool scanLimited,int verified,int reviewOnly);
    internal static async Task<string> Build(Workspace workspace,string path,string destinationPath,long? expectedRevision,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct=timeout.Token;
        long revision=expectedRevision??workspace.CurrentRevision;
        string Reject(string status,string reason)=>JsonSerializer.Serialize(new {status,reason,revision,
            currentRevision=workspace.CurrentRevision,complete=false,writesPerformed=false,safeToApply=false,
            edits=Array.Empty<object>(),files=Array.Empty<object>()});
        var candidates=new List<Edit>();
        var inventories=new List<Inventory>();
        var review=new List<object>();
        bool ValidRevision(JsonElement root)=>!root.TryGetProperty("error",out _)&&root.GetProperty("revision").GetInt64()==revision;
        try
        {
            foreach(var method in new[]{"type_move","type_move_expressions","type_move_dependencies","type_move_constants"})
            {
                var raw=await workspace.Graph(method,path,destinationPath,false,0,100,ct,expectedRevision:revision);
                using(var initial=JsonDocument.Parse(raw))
                {
                    if(!ValidRevision(initial.RootElement))return Reject("review_only","inventory_unavailable_or_stale");
                    if(method=="type_move"&&initial.RootElement.GetProperty("blockingConflicts").GetInt32()>0)
                        return Reject("conflicts_detected","destination_type_collision");
                }
                bool probe=method is "type_move" or "type_move_expressions";
                if(probe)raw=await TypeMoveSourceRanges.Enrich(workspace,raw,method=="type_move",ct);
                using var doc=JsonDocument.Parse(raw);
                var root=doc.RootElement;
                if(!ValidRevision(root))return Reject("stale","source_range_inventory_changed");
                var page=root.GetProperty(method=="type_move"?"inventory":method=="type_move_dependencies"?"dependencies":"references");
                var items=page.GetProperty("items").GetArrayLength();
                var total=page.GetProperty("totalObserved").GetInt32();
                int? next=page.GetProperty("nextOffset").ValueKind==JsonValueKind.Number?page.GetProperty("nextOffset").GetInt32():null;
                int verified=0,reviewOnly=items;
                if(probe)
                {
                    var ranges=root.GetProperty("sourceRanges");
                    verified=ranges.GetProperty("verified").GetInt32();
                    reviewOnly=ranges.GetProperty("reviewOnly").GetInt32();
                    foreach(var item in ranges.GetProperty("items").EnumerateArray())
                    {
                        var range=item.GetProperty("range");
                        if(range.GetProperty("status").GetString()!="verified_source_candidate")
                        {
                            review.Add(new {inventory=method,pageIndex=item.GetProperty("pageIndex").GetInt32(),
                                reason=range.GetProperty("reason").GetString()});
                            continue;
                        }
                        candidates.Add(range.Deserialize<Edit>()!);
                    }
                }
                else if(items>0)review.Add(new {inventory=method,reason="no_verified_physical_ranges",observed=total});
                inventories.Add(new(method,total,items,next,root.GetProperty("scanLimited").GetBoolean(),verified,reviewOnly));
            }
            if(workspace.CurrentRevision!=revision)return Reject("stale","workspace_revision_changed");
            if(candidates.Count==0)return Reject("review_only","no_verified_source_candidates");
            var edits=new List<Edit>();
            var files=new List<object>();
            foreach(var group in candidates.GroupBy(e=>e.file,Paths).OrderBy(g=>g.Key,Paths))
            {
                var ordered=group.Distinct().OrderBy(e=>e.line).ThenBy(e=>e.startColumn).ToArray();
                var bytes=await RefactoringText.Read(workspace,group.Key,ct);
                var hash=RefactoringText.Hash(bytes);
                if(ordered.Any(e=>e.sha256!=hash))return Reject("stale","source_hash_changed");
                // Distinct exact observations are coalesced; any disagreement
                // or partial overlap is rejected by the shared text engine.
                var output=RefactoringText.Apply(bytes,ordered.Select(e=>new RefactoringText.TextEdit(
                    e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                edits.AddRange(ordered);
                files.Add(new {file=group.Key,beforeSha256=hash,afterSha256=RefactoringText.Hash(output),
                    beforeBytes=bytes.Length,afterBytes=output.Length});
            }
            if(edits.Count>RefactoringText.MaxEdits)return Reject("review_only","edit_capacity_exceeded");
            foreach(var group in edits.GroupBy(e=>e.file,Paths))
                if(RefactoringText.Hash(await RefactoringText.Read(workspace,group.Key,ct))!=group.First().sha256)
                    return Reject("stale","source_changed_during_text_staging");
            if(workspace.CurrentRevision!=revision)return Reject("stale","workspace_revision_changed");
            return JsonSerializer.Serialize(new {status="partial_text_candidates",revision,sourcePath=path,destinationPath,
                edits=edits.Select((e,i)=>new {id=i+1,e.file,e.sha256,e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText,e.symbolId}),
                files,inventories,reviewSites=review,duplicateObservations=candidates.Count-edits.Count,
                mapsInspected=false,preprocessorOriginsVerified=false,allDeclarationReopeningsVerified=false,
                complete=false,writesPerformed=false,safeToApply=false,
                coverage="First pages of declaration, procedure expression, typed declaration and folded initializer inventories. Stages only verified physical DM ranges. No inheritance-preserving edits, map edits, macro origin proof, complete declaration coverage or semantic validation. No plan ID or apply endpoint."});
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){return Reject("review_only","text_plan_timeout");}
        catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {return Reject("review_only",e.Message);}
    }
}
