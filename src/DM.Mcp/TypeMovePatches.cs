using System.Text.Json;
using static SemanticSourceSnapshot;

// Conservative write tier. Only fully accounted observed inventories and
// independently validated parent insertions. Plans are consumed whole.
internal sealed class TypeMovePatches(Workspace workspace)
{
    private SemaphoreSlim Control=>workspace.RefactoringTransaction.Control;
    private sealed record SourceEdit(string file,string sha256,int line,int startColumn,int endColumnExclusive,string expectedText,string newText);
    private sealed record MapEdit(string file,int startByte,int endByteExclusive,string expectedText,string newText,string sha256);
    private sealed record FileHash(string file,string kind,string beforeSha256,string afterSha256,string? pathOnlySha256=null);
    private sealed record Plan(string id,string semanticValidationId,long revision,string sourcePath,string destinationPath,
        string fingerprint,string resourceWorkerHash,SourceEdit[] dmEdits,MapEdit[] mapEdits,
        TypeMoveSemanticProbe.ParentInsertion[] parentInsertions,FileHash[] files);
    private Plan? latest;
    internal void InvalidateAfterWrite()=>latest=null;
    internal async Task<string> Prepare(string path,string destinationPath,long? expectedRevision,CancellationToken token)
    {
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Type move patches require native navigation.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct=timeout.Token;
        await Control.WaitAsync(ct);
        try
        {
            latest=null;
            var preview=await TypeMoveTextPlan.Build(workspace,path,destinationPath,expectedRevision,ct);
            using(var initial=JsonDocument.Parse(preview))
            {
                if(initial.RootElement.GetProperty("status").GetString()!="partial_text_candidates")return preview;
            }
            preview=await TypeMoveProjectPlan.Enrich(workspace,preview,ct);
            preview=await TypeMoveSemanticProbe.Enrich(workspace,preview,ct);
            using var doc=JsonDocument.Parse(preview);
            var root=doc.RootElement;
            string Reject(string detail)=>JsonSerializer.Serialize(new {status="review_only",detail,preview=root,writesPerformed=false,safeToApply=false});
            if(!root.GetProperty("allObservedRowsAccountedFor").GetBoolean()||root.GetProperty("reviewSites").GetArrayLength()!=0)
                return Reject("verified_observed_ranges_required");
            var headers=root.GetProperty("headerEvidence");
            if(headers.GetProperty("status").GetString()!="bounded_header_evidence"||
                headers.GetProperty("scanLimited").GetBoolean()||headers.GetProperty("omittedRows").GetInt32()!=0||
                headers.GetProperty("relativeOmittedRows").GetInt32()!=0||
                headers.GetProperty("relativeVerified").GetInt32()!=headers.GetProperty("relativeTotalObserved").GetInt32()||
                headers.GetProperty("memberOmittedRows").GetInt32()!=0||
                headers.GetProperty("memberVerified").GetInt32()!=headers.GetProperty("memberTotalObserved").GetInt32()||
                (headers.GetProperty("items").GetArrayLength()==0&&root.GetProperty("relativeHeaderCandidates").GetInt32()==0)||
                headers.GetProperty("items").EnumerateArray().Any(h=>h.GetProperty("status").GetString()!="active_absolute_header"))
                return Reject("verified_active_absolute_headers_required");
            var project=root.GetProperty("projectPlan");
            var semantic=root.GetProperty("semantic");
            var proposals=root.GetProperty("inheritanceReview");
            var parents=Array.Empty<TypeMoveSemanticProbe.ParentInsertion>();
            var parentFiles=Array.Empty<JsonElement>();
            JsonElement comparison=semantic,joint=default;
            if(proposals.GetArrayLength()>0)
            {
                if(!semantic.TryGetProperty("inheritanceTrial",out var trial)||
                    trial.GetProperty("status").GetString()!="compared"||trial.GetProperty("skipped").GetArrayLength()!=0||
                    trial.GetProperty("error").ValueKind!=JsonValueKind.Null||
                    !trial.TryGetProperty("comparison",out comparison)||comparison.ValueKind!=JsonValueKind.Object||
                    !trial.TryGetProperty("projectMaps",out joint)||joint.ValueKind!=JsonValueKind.Object)
                    return Reject("complete_parent_preservation_trial_required");
                parents=trial.GetProperty("proposedInsertions").Deserialize<TypeMoveSemanticProbe.ParentInsertion[]>()!;
                parentFiles=trial.GetProperty("files").EnumerateArray().ToArray();
                if(parents.Length!=proposals.GetArrayLength()||parents.Length is <1 or >16||
                    parents.Select(p=>p.targetPath).Distinct(StringComparer.Ordinal).Count()!=parents.Length)
                    return Reject("parent_insertion_identity_mismatch");
                foreach(var parent in parents)
                {
                    var matching=proposals.EnumerateArray().Where(q=>q.GetProperty("targetPath").GetString()==parent.targetPath).ToArray();
                    if(matching.Length!=1||matching[0].GetProperty("proposedAssignment").GetString()!=parent.assignment||
                        matching[0].GetProperty("anchorSha256").GetString()!=parent.sha256||
                        matching[0].GetProperty("anchor").GetProperty("line").GetInt32()!=parent.line||
                        !Paths.Equals(Relative(workspace.Root,workspace.FileInRoot(matching[0].GetProperty("anchor").GetProperty("file").GetString()!,".dm")),parent.file))
                        return Reject("parent_insertion_identity_mismatch");
                }
            }
            else if(!semantic.TryGetProperty("projectMaps",out joint))
                return Reject("consistent_joint_semantic_validation_required");
            if(project.GetProperty("status").GetString()!="bounded_project_candidates"||
                comparison.GetProperty("status").GetString()!="observed_type_shape_consistent"||
                joint.GetProperty("status").GetString()!="observed_joint_shape_consistent"||
                !comparison.GetProperty("inputsCovered").GetBoolean())
                return Reject("consistent_joint_semantic_validation_required");
            var revision=root.GetProperty("revision").GetInt64();
            if(workspace.CurrentRevision!=revision)return Reject("workspace_revision_changed");
            var dm=root.GetProperty("edits").Deserialize<SourceEdit[]>()!;
            var maps=project.GetProperty("mapEdits").Deserialize<MapEdit[]>()!;
            var files=project.GetProperty("files").Deserialize<FileHash[]>()!;
            if(dm.Length<1||dm.Length+maps.Length+parents.Length>RefactoringText.MaxEdits||files.Length is <1 or >RenameRecoveryJournal.MaxFiles||
                files.Select(f=>f.file).Distinct(Paths).Count()!=files.Length)
                return Reject("transaction_capacity_exceeded");
            // The final reviewed hash is the parent-preserved output, not
            // the intermediate path-only file. Keep both in the receipt.
            var parentGroups=parents.GroupBy(p=>p.file,Paths).ToArray();
            if(parentGroups.Length!=parentFiles.Length)return Reject("parent_file_count_mismatch");
            foreach(var group in parentGroups)
            {
                int index=Array.FindIndex(files,f=>Paths.Equals(f.file,group.Key)&&f.kind=="dm");
                var matched=parentFiles.Where(f=>Paths.Equals(f.GetProperty("file").GetString(),group.Key)).ToArray();
                if(index<0||matched.Length!=1||matched[0].GetProperty("pathOnlySha256").GetString()!=files[index].afterSha256||
                    matched[0].GetProperty("insertions").GetInt32()!=group.Count()||
                    group.Any(p=>p.sha256!=files[index].beforeSha256)||
                    group.Select(p=>p.line).Distinct().Count()!=group.Count())
                    return Reject("parent_file_identity_mismatch");
                files[index]=files[index] with {pathOnlySha256=files[index].afterSha256,afterSha256=matched[0].GetProperty("afterSha256").GetString()!};
            }
            if(files.Length>1&&!workspace.RefactoringTransaction.PersistentRecovery)return Reject("multi_file_recovery_required");
            if(project.GetProperty("files").EnumerateArray().Sum(f=>f.GetProperty("beforeBytes").GetInt64())>RenameRecoveryJournal.MaxOriginalBytes)
                return Reject("recovery_capacity_exceeded");
            var fingerprint=semantic.GetProperty("inputFingerprint").GetString();
            var worker=joint.GetProperty("workerSha256").GetString();
            if(string.IsNullOrWhiteSpace(fingerprint)||string.IsNullOrWhiteSpace(worker))return Reject("semantic_fingerprint_missing");
            // The physical ranges and isolated shape are not a macro
            // expansion trace. Inspect every retained DM edit against the
            // same live revision before issuing a write-capable receipt.
            var originRows=new object[dm.Length];
            int incompleteOrigin=0,originRequests=0;
            foreach(var group in dm.Select((edit,index)=>(edit,index)).GroupBy(x=>x.edit.file,Paths))
            {
                foreach(var batch in group.Chunk(8))
                {
                    ct.ThrowIfCancellationRequested();
                    var rawOrigin=await workspace.Graph("native_source_origin",workspace.FileInRoot(group.Key,".dm"),
                        JsonSerializer.Serialize(new {ranges=batch.Select(x=>new {x.edit.line,x.edit.startColumn,x.edit.endColumnExclusive})}),
                        false,0,1,ct,expectedRevision:revision);
                    originRequests++;
                    using var originDoc=JsonDocument.Parse(rawOrigin);
                    var answer=originDoc.RootElement;
                    if(answer.TryGetProperty("error",out _)||
                        !answer.TryGetProperty("revision",out var originRevision)||originRevision.GetInt64()!=revision||
                        !answer.TryGetProperty("items",out var items)||items.GetArrayLength()!=batch.Length)
                        return Reject("source_origin_range_unavailable_or_changed");
                    for(int i=0;i<batch.Length;i++)
                    {
                        var (edit,index)=batch[i];
                        var origin=items[i];
                        if(origin.GetProperty("sha256").GetString()!=edit.sha256||
                            origin.GetProperty("line").GetInt32()!=edit.line||
                            origin.GetProperty("startColumn").GetInt32()!=edit.startColumn||
                            origin.GetProperty("endColumnExclusive").GetInt32()!=edit.endColumnExclusive||
                            origin.GetProperty("sourceText").GetString()!=edit.expectedText)
                            return Reject("source_origin_range_unavailable_or_changed");
                        var status=origin.GetProperty("status").GetString();
                        var overlaps=origin.GetProperty("macroOverlaps");
                        if(overlaps.GetArrayLength()>0)
                            return JsonSerializer.Serialize(new {status="review_only",detail="observed_macro_overlap",
                                edit,sourceOrigin=origin,preview=root,writesPerformed=false,safeToApply=false});
                        if(status!="no_macro_overlap_observed")incompleteOrigin++;
                        originRows[index]=new {edit.file,edit.line,edit.startColumn,edit.endColumnExclusive,status};
                    }
                }
            }
            if(workspace.CurrentRevision!=revision)return Reject("workspace_revision_changed");
            var sourceOriginEvidence=new {checkedRanges=originRows.Length,incompleteRanges=incompleteOrigin,requests=originRequests,
                observedOverlaps=0,items=originRows,complete=false,preprocessorOriginVerified=false};
            latest=new(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),revision,path,destinationPath,
                fingerprint,worker,dm,maps,parents,files);
            return JsonSerializer.Serialize(new {status="review_required",plan=new {latest.id,latest.semanticValidationId,latest.revision,
                latest.sourcePath,latest.destinationPath,latest.dmEdits,latest.mapEdits,latest.parentInsertions,latest.files,
                variant=parents.Length==0?"path_only":"parent_preserved"},
                coveredImplicitDependencies=root.GetProperty("coveredImplicitDependencies"),semantic,sourceOriginEvidence,writesPerformed=false,safeToApply=false,
                coverage="All bounded observed candidates and workspace maps verified. Relative headers, dynamic references, macro provenance and runtime equivalence are not proven. Requires explicit coverage acknowledgement and whole reviewed plan."});
        }
        finally{Control.Release();}
    }

    internal async Task<string> Apply(string planId,string semanticValidationId,Dictionary<string,string> expectedAfterHashes,
        bool acknowledgeCoverage,CancellationToken token)
    {
        if(!RefactoringTransaction.WriteEnabled)throw new InvalidOperationException("Refactoring writes disabled.");
        if(!acknowledgeCoverage)throw new ArgumentException("Explicit acknowledgement of bounded semantic coverage is required.");
        if(expectedAfterHashes is null||expectedAfterHashes.Count is <1 or >RenameRecoveryJournal.MaxFiles||
            expectedAfterHashes.Any(e=>string.IsNullOrWhiteSpace(e.Key)||e.Value is null||e.Value.Length!=64||e.Value.Any(c=>!char.IsAsciiHexDigit(c))))
            throw new ArgumentException("Supply exact reviewed file-to-afterSha256 mapping.");
        var reviewed=new Dictionary<string,string>(Paths);
        foreach(var pair in expectedAfterHashes)
            if(!reviewed.TryAdd(pair.Key,pair.Value.ToLowerInvariant()))throw new ArgumentException("Duplicate reviewed file path.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct=timeout.Token;
        await Control.WaitAsync(ct);
        try
        {
            var plan=latest;
            string Reject(string status,string detail)=>JsonSerializer.Serialize(new {status,detail,planId,
                currentRevision=workspace.CurrentRevision,writesPerformed=false,safeToApply=false});
            if(plan is null||plan.id!=planId)return Reject("plan_missing_or_replaced","unknown_plan");
            if(plan.semanticValidationId!=semanticValidationId)return Reject("precondition_failed","semantic_validation_missing_or_mismatched");
            if(workspace.CurrentRevision!=plan.revision){latest=null;return Reject("stale","workspace_revision_changed");}
            if(reviewed.Count!=plan.files.Length||plan.files.Any(f=>!reviewed.TryGetValue(f.file,out var h)||h!=f.afterSha256))
                return Reject("precondition_failed","reviewed_after_hash_mismatch");
            var expected=new Dictionary<string,string>(Paths);
            var writes=new List<RefactoringTransaction.WriteEntry>();
            var originals=new List<RenameUndoFile>();
            long bytes=0;
            try
            {
                foreach(var file in plan.files)
                {
                    var original=await RefactoringText.ReadTransaction(workspace,file.file,ct);
                    if(Hash(original)!=file.beforeSha256){latest=null;return Reject("stale","file_hash_changed");}
                    byte[] changed;
                    if(file.kind=="dm"&&Path.GetExtension(file.file).Equals(".dm",StringComparison.OrdinalIgnoreCase))
                    {
                        var group=plan.dmEdits.Where(e=>Paths.Equals(e.file,file.file)).ToArray();
                        if(group.Length==0||group.Any(e=>e.sha256!=file.beforeSha256))return Reject("precondition_failed","inconsistent_dm_plan");
                        changed=RefactoringText.Apply(original,group.Select(e=>new RefactoringText.TextEdit(
                            e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                        var parents=plan.parentInsertions.Where(e=>Paths.Equals(e.file,file.file)).OrderByDescending(e=>e.line).ToArray();
                        if(parents.Length>0)
                        {
                            if(Hash(changed)!=file.pathOnlySha256||parents.Any(e=>e.sha256!=file.beforeSha256))
                                return Reject("precondition_failed","parent_path_only_hash_mismatch");
                            foreach(var parent in parents)changed=TypeMoveSemanticProbe.InsertParent(changed,parent);
                        }
                        else if(file.pathOnlySha256 is not null)return Reject("precondition_failed","missing_parent_insertions");
                    }
                    else if(file.kind=="dmm"&&Path.GetExtension(file.file).Equals(".dmm",StringComparison.OrdinalIgnoreCase))
                    {
                        var group=plan.mapEdits.Where(e=>Paths.Equals(e.file,file.file)).ToArray();
                        if(group.Length==0)return Reject("precondition_failed","inconsistent_map_plan");
                        changed=MapTypeMoveTrial.Apply(original,group.Select(e=>new MapTypeMoveTrial.Edit(
                            e.startByte,e.endByteExclusive,e.expectedText,e.newText,e.sha256)),plan.sourcePath,plan.destinationPath);
                    }
                    else return Reject("precondition_failed","unsupported_transaction_file");
                    var hash=Hash(changed);
                    if(hash!=file.afterSha256||hash==file.beforeSha256)return Reject("precondition_failed","semantic_validation_output_mismatch");
                    bytes+=original.Length;
                    if(bytes>RenameRecoveryJournal.MaxOriginalBytes||changed.Length>RefactoringText.MaxBytes)
                        return Reject("precondition_failed","recovery_capacity_exceeded");
                    expected.Add(file.file,file.beforeSha256);
                    writes.Add(new(file.file,file.beforeSha256,changed));
                    originals.Add(new(file.file,file.beforeSha256,hash,original));
                }
                var receipt=new RenameUndoReceipt(Guid.NewGuid().ToString("N"),plan.id,originals.ToArray());
                var application=await workspace.RefactoringTransaction.ApplyLocked(plan.revision,expected,writes,receipt,async cancellation=>{
                    var worker=workspace.Tool("dm-mcp-resources","DM_MCP_RESOURCES");
                    bool matches=Path.IsPathFullyQualified(worker)&&File.Exists(worker)&&
                        await WorkerHash(worker,cancellation)==plan.resourceWorkerHash&&
                        await MatchesFingerprint(workspace,plan.fingerprint,cancellation);
                    if(!matches)latest=null;
                    return matches;
                },ct);
                var outcome=application.outcome;
                if(outcome.written==0&&!outcome.journalSaved)return Reject("precondition_failed",outcome.failure??"write_rejected");
                latest=null;
                return JsonSerializer.Serialize(new {status=outcome.written==writes.Count?"applied":outcome.written>0?"partially_applied":"precondition_failed",
                    detail=outcome.failure,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,plan.semanticValidationId,
                    semanticValidationUsed=true,files=plan.files,replacedFiles=outcome.written,writesPerformed=outcome.written>0,safeToApply=false,
                    journalRetained=outcome.journalSaved,rollbackId=application.rollbackId,
                    rollbackScope=application.persistent?"persistent_workspace_journal":"latest_successful_application_in_this_session",
                    coverage="Whole reviewed DM/DMM migration. File-by-file replacement with recovery, not atomic across files or runtime equivalence."});
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Reject("precondition_failed",e.Message);}
        }
        finally{Control.Release();}
    }
}
