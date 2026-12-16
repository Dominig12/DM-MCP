using System.Text.Json;

// Only the host-generated latest plan can be validated. No caller-provided
// ranges, paths, replacement text or hashes are accepted at validation time.
internal sealed class RenamePatches(Workspace workspace)
{
    private const int MaxBytes=RefactoringText.MaxBytes, MaxEdits=RefactoringText.MaxEdits;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private SemaphoreSlim control=>workspace.RefactoringTransaction.Control;
    private sealed record Edit(int id,string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string[] roles,string confidence,string reason);
    private sealed record Plan(string id,long revision,string symbolId,string oldName,string newName,string originFile,string originSha256,
        Edit[] edits,JsonElement coverage,JsonElement collisionHints,JsonElement scopeConflicts,int totalLocations,int omittedLocations);
    private Plan? latest;
    private sealed record SemanticReceipt(string id,string planId,long revision,int[] editIds,
        Dictionary<string,string> afterHashes,string status,string? inputFingerprint);
    private SemanticReceipt? semanticReceipt;
    private static bool WriteEnabled=>RefactoringTransaction.WriteEnabled;

    internal async Task<string> Prepare(string file,int line,int column,string newName,string[]? referenceFiles,long? expectedRevision,CancellationToken token)
    {
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Rename patch plans require native navigation.");
        await control.WaitAsync(token);
        try
        {
            using var doc=JsonDocument.Parse(await workspace.PrepareRename(file,line,column,newName,0,MaxEdits,expectedRevision,token,referenceFiles));
            var preview=doc.RootElement;
            if(preview.TryGetProperty("error",out _))return preview.GetRawText();
            if(!preview.GetProperty("resolved").GetBoolean()||!preview.TryGetProperty("symbolId",out var symbol)||symbol.ValueKind!=JsonValueKind.String)
                return JsonSerializer.Serialize(new {status="unresolved_symbol",safeToApply=false,writesPerformed=false});
            var origin=preview.GetProperty("origin");
            var locations=preview.GetProperty("locations");
            var edits=new List<Edit>();
            foreach(var row in locations.GetProperty("items").EnumerateArray())
            {
                if(row.GetProperty("status").GetString()!="exact_token_candidate")continue;
                var replacement=row.GetProperty("replacement");
                edits.Add(new(edits.Count+1,row.GetProperty("file").GetString()!,row.GetProperty("sha256").GetString()!,
                    replacement.GetProperty("line").GetInt32(),replacement.GetProperty("startColumn").GetInt32(),
                    replacement.GetProperty("endColumnExclusive").GetInt32(),replacement.GetProperty("expectedText").GetString()!,
                    replacement.GetProperty("newText").GetString()!,row.GetProperty("roles").EnumerateArray().Select(v=>v.GetString()!).ToArray(),
                    "exact_token_candidate","Native reference/declaration location matches the source identifier; semantic review required."));
            }
            if(edits.Count==0)return JsonSerializer.Serialize(new {status="no_exact_candidates",safeToApply=false,writesPerformed=false});
            var revision=preview.GetProperty("revision").GetInt64();
            if(workspace.CurrentRevision!=revision)return JsonSerializer.Serialize(new {status="stale",revision,currentRevision=workspace.CurrentRevision,safeToApply=false,writesPerformed=false});
            var total=locations.GetProperty("total").GetInt32();
            latest=new(Guid.NewGuid().ToString("N"),revision,symbol.GetString()!,preview.GetProperty("oldName").GetString()!,
                newName,origin.GetProperty("file").GetString()!,origin.GetProperty("sha256").GetString()!,
                edits.ToArray(),preview.GetProperty("nativeCoverage").Clone(),preview.GetProperty("collisionHints").Clone(),
                preview.GetProperty("scopeConflicts").Clone(),total,Math.Max(0,total-edits.Count));
            semanticReceipt=null;
            return JsonSerializer.Serialize(new {status="review_required",plan=latest,safeToApply=false,writesPerformed=false,
                coverage="One bounded native rename preview; omitted locations and unsearched references may exist. Global name collision hints are not a scope proof. IDs are session-local and a new successful plan replaces the previous one."});
        }
        finally{control.Release();}
    }

    private Task<byte[]> Read(string file,CancellationToken token)=>RefactoringText.Read(workspace,file,token);
    private static string Hash(byte[] bytes)=>RefactoringText.Hash(bytes);
    internal Task<string> Validate(string planId,int[] editIds,CancellationToken token,bool semanticCheck=true)
        =>Process(planId,editIds,null,null,false,token,semanticCheck);

    internal Task<string> Apply(string planId,int[] editIds,string expectedAfterSha256,string semanticValidationId,bool acknowledgePartialRename,CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_REFACTOR_WRITE")!="1")
            throw new InvalidOperationException("Refactoring writes disabled. Set DM_MCP_ALLOW_REFACTOR_WRITE=1 explicitly.");
        if(!acknowledgePartialRename)throw new ArgumentException("Explicit acknowledgement of partial rename coverage is required.");
        if(expectedAfterSha256 is null||expectedAfterSha256.Length!=64||expectedAfterSha256.Any(c=>!char.IsAsciiHexDigit(c)))
            throw new ArgumentException("Supply the expected afterSha256 from the reviewed dry run.");
        return Process(planId,editIds,expectedAfterSha256.ToLowerInvariant(),null,true,token,semanticValidationId:semanticValidationId);
    }

    internal Task<string> ApplyTransaction(string planId,int[] editIds,Dictionary<string,string> expectedAfterHashes,string semanticValidationId,bool acknowledgePartialRename,CancellationToken token)
    {
        if(!WriteEnabled)throw new InvalidOperationException("Refactoring writes disabled.");
        if(!acknowledgePartialRename)throw new ArgumentException("Explicit acknowledgement of partial rename coverage is required.");
        if(!workspace.RefactoringTransaction.PersistentRecovery)throw new InvalidOperationException("Multi-file application requires DM_MCP_REFACTOR_JOURNAL_DIR.");
        if(expectedAfterHashes is null||expectedAfterHashes.Count is <2 or >RenameRecoveryJournal.MaxFiles||
            expectedAfterHashes.Any(e=>string.IsNullOrWhiteSpace(e.Key)||e.Value is null||e.Value.Length!=64||e.Value.Any(c=>!char.IsAsciiHexDigit(c))))
            throw new ArgumentException("Supply the exact file-to-afterSha256 mapping from the reviewed dry run (2..8 files).");
        var hashes=expectedAfterHashes.ToDictionary(e=>e.Key,e=>e.Value.ToLowerInvariant(),Paths);
        return Process(planId,editIds,null,hashes,true,token,semanticValidationId:semanticValidationId);
    }

    private async Task<string> Process(string planId,int[] editIds,string? expectedAfterSha256,Dictionary<string,string>? expectedAfterHashes,bool apply,CancellationToken token,bool semanticCheck=false,string? semanticValidationId=null)
    {
        if(editIds is null||editIds.Length is <1 or >MaxEdits||editIds.Distinct().Count()!=editIds.Length)
            throw new ArgumentException("Select one to 100 distinct edit IDs.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(semanticCheck?180:60));
        var ct=timeout.Token;
        await control.WaitAsync(ct);
        try
        {
            var plan=latest;
            if(plan is null||plan.id!=planId)
                return JsonSerializer.Serialize(new {status="plan_missing_or_replaced",safeToApply=false,writesPerformed=false});
            var semanticWriteBlocked=plan.scopeConflicts.GetProperty("blockingConflicts").GetInt32()>0;
            RefactoringSourceOrigin.Evidence? sourceOriginEvidence=null;
            string Report(string status,string? detail=null,object? files=null,object? semantic=null)=>JsonSerializer.Serialize(new {
                status,detail,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,plan.symbolId,
                selectedEdits=editIds.Length,files,safeToApply=false,writesPerformed=false,
                semanticWriteBlocked,plan.scopeConflicts,semantic,sourceOriginEvidence,semanticValidationRequired=true,
                semanticValidation=semanticCheck&&semanticReceipt?.planId==plan.id?new {semanticReceipt.id,semanticReceipt.status,
                    eligible=semanticReceipt.status=="selected_bindings_consistent"&&semanticReceipt.inputFingerprint is not null}:null,
                coverage="Text validation alone cannot authorize application. A current consistent semantic receipt and all write preconditions are mandatory. Bounded semantic evidence does not prove complete equivalence or exclude concurrent external writes."});
            var selected=plan.edits.Where(e=>editIds.Contains(e.id)).ToArray();
            if(selected.Length!=editIds.Length)throw new ArgumentException("Unknown edit ID in current plan.");
            var selectedFiles=selected.Select(e=>e.file).ToHashSet(Paths);
            if(apply&&expectedAfterHashes is null&&selectedFiles.Count!=1)
                throw new ArgumentException("Use dm_apply_rename_transaction for multiple files.");
            if(expectedAfterHashes is not null&&(selectedFiles.Count<2||!selectedFiles.SetEquals(expectedAfterHashes.Keys)))
                throw new ArgumentException("Reviewed hash mapping must exactly match selected files.");
            if(workspace.CurrentRevision!=plan.revision)return Report("stale","workspace_revision_changed");
            if(apply&&semanticWriteBlocked)
                return Report("precondition_failed",plan.scopeConflicts.TryGetProperty("kind",out var conflictKind)&&conflictKind.GetString()=="parameter"
                    ?"same_procedure_parameter_conflict":"same_owner_member_conflict");
            SemanticReceipt? checkedReceipt=null;
            if(semanticCheck)semanticReceipt=null;
            if(apply)
            {
                if(string.IsNullOrWhiteSpace(semanticValidationId))return Report("precondition_failed","semantic_validation_required");
                checkedReceipt=semanticReceipt;
                if(checkedReceipt is null||checkedReceipt.id!=semanticValidationId||checkedReceipt.planId!=plan.id||
                    checkedReceipt.revision!=plan.revision||!checkedReceipt.editIds.SequenceEqual(editIds.OrderBy(id=>id)))
                    return Report("precondition_failed","semantic_validation_missing_or_mismatched");
                if(checkedReceipt.status!="selected_bindings_consistent"||checkedReceipt.inputFingerprint is null)
                    return Report("precondition_failed","semantic_validation_not_consistent");
            }
            try
            {
                var expected=new Dictionary<string,string>(Paths){{plan.originFile,plan.originSha256}};
                foreach(var e in plan.edits)
                {
                    if(expected.TryGetValue(e.file,out var previous)&&previous!=e.sha256)
                        return Report("stale","inconsistent_plan_hashes");
                    expected[e.file]=e.sha256;
                }
                var files=new List<object>();long total=0;
                var writes=new List<RefactoringTransaction.WriteEntry>();
                var proposed=new Dictionary<string,byte[]>(Paths);
                var originals=new List<RenameUndoFile>();
                long originalBytes=0;
                foreach(var entry in expected.OrderBy(e=>e.Key,StringComparer.Ordinal))
                {
                    var bytes=await Read(entry.Key,ct);
                    total+=bytes.Length;
                    if(total>32L*1024*1024)throw new IOException("Plan verification exceeds 32 MiB.");
                    if(Hash(bytes)!=entry.Value)return Report("stale","file_hash_changed: "+entry.Key);
                    var chosen=selected.Where(e=>Paths.Equals(e.file,entry.Key)).ToArray();
                    if(chosen.Length==0)continue;
                    var result=RefactoringText.Apply(bytes,chosen.Select(e=>new RefactoringText.TextEdit(
                        e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText,true)));
                    if(semanticCheck)proposed.Add(entry.Key,result);
                    if(apply)
                    {
                        if(result.Length>MaxBytes)return Report("precondition_failed","applied_file_exceeds_rollback_limit");
                        var after=Hash(result);
                        var reviewed=expectedAfterHashes is null?expectedAfterSha256:expectedAfterHashes[entry.Key];
                        if(after!=reviewed||after==entry.Value)return Report("precondition_failed","reviewed_after_hash_mismatch_or_no_change");
                        originalBytes+=bytes.Length;
                        if(originalBytes>RenameRecoveryJournal.MaxOriginalBytes)return Report("precondition_failed","recovery_originals_exceed_limit");
                        writes.Add(new(entry.Key,entry.Value,result));
                        originals.Add(new(entry.Key,entry.Value,after,bytes));
                    }
                    files.Add(new {file=entry.Key,beforeSha256=entry.Value,afterSha256=Hash(result),beforeBytes=bytes.Length,afterBytes=result.Length,
                        editIds=chosen.Select(e=>e.id).OrderBy(id=>id).ToArray()});
                }
                ct.ThrowIfCancellationRequested();
                if(workspace.CurrentRevision!=plan.revision)return Report("stale","workspace_revision_changed");
                if(!apply)
                {
                    if(!semanticCheck)return Report("text_preconditions_verified",files:files);
                    var probes=selected.Select(e=>new RenameSemanticProbe.Edit(e.id,e.file,e.line,e.startColumn,e.endColumnExclusive,e.newText.Length)).ToArray();
                    var unselected=plan.edits.Where(e=>!editIds.Contains(e.id))
                        .Select(e=>new RenameSemanticProbe.Edit(e.id,e.file,e.line,e.startColumn,e.endColumnExclusive,e.newText.Length)).ToArray();
                    var semantic=await RenameSemanticProbe.Check(workspace,plan.revision,plan.symbolId,plan.newName,expected,proposed,probes,unselected,plan.scopeConflicts,ct);
                    if(workspace.CurrentRevision!=plan.revision)return Report("stale","workspace_revision_changed");
                    var evidence=JsonSerializer.SerializeToElement(semantic);
                    var semanticStatus=evidence.GetProperty("status").GetString()??"incomplete";
                    var fingerprint=evidence.TryGetProperty("inputFingerprint",out var fp)&&fp.ValueKind==JsonValueKind.String?fp.GetString():null;
                    // Only a consistent semantic probe can authorize a write.
                    // Check the exact selected physical ranges before issuing its receipt.
                    if(semanticStatus=="selected_bindings_consistent")
                    {
                        sourceOriginEvidence=await RefactoringSourceOrigin.Check(workspace,selected.Select(e=>
                            new RefactoringSourceOrigin.Range(e.file,e.sha256,e.line,e.startColumn,e.endColumnExclusive,e.expectedText)).ToArray(),plan.revision,ct);
                        if(workspace.CurrentRevision!=plan.revision)return Report("stale","workspace_revision_changed",files,semantic);
                        if(sourceOriginEvidence.failure is not null)
                        {
                            semanticStatus=sourceOriginEvidence.failure;
                            fingerprint=null;
                        }
                    }
                    semanticReceipt=new(Guid.NewGuid().ToString("N"),plan.id,plan.revision,editIds.OrderBy(id=>id).ToArray(),
                        proposed.ToDictionary(e=>e.Key,e=>Hash(e.Value),Paths),semanticStatus,fingerprint);
                    return Report("text_preconditions_verified",files:files,semantic:semantic);
                }
                if(checkedReceipt is not null&&(checkedReceipt.afterHashes.Count!=writes.Count||
                    writes.Any(w=>!checkedReceipt.afterHashes.TryGetValue(w.file,out var h)||h!=Hash(w.bytes))))
                    return Report("precondition_failed","semantic_validation_output_mismatch");
                var pendingUndo=new RenameUndoReceipt(Guid.NewGuid().ToString("N"),plan.id,originals.ToArray());
                // The receipt was checked above; the shared engine never
                // accepts a forward write without a verifier.
                if(checkedReceipt?.inputFingerprint is not string verifiedFingerprint)
                    return Report("precondition_failed","semantic_validation_required");
                var application=await workspace.RefactoringTransaction.ApplyLocked(plan.revision,expected,writes,pendingUndo,
                    async cancellation=>{
                        var matches=await SemanticSourceSnapshot.MatchesFingerprint(workspace,verifiedFingerprint,cancellation);
                        if(!matches)semanticReceipt=null;
                        return matches;
                    },ct);
                var outcome=application.outcome;
                if(outcome.written==0&&!outcome.journalSaved)
                    return Report("precondition_failed",outcome.failure);
                // Once a persistent receipt may exist, or any source was
                // replaced, the old plan/receipt cannot be reused even if no
                // file move was reached. A new plan requires a new semantic
                // check and a fresh reviewed output hash.
                latest=null;semanticReceipt=null;
                // Any persisted receipt must be discoverable even if no source
                // was replaced. Partial operations retain all original bytes.
                return JsonSerializer.Serialize(new {status=outcome.written==writes.Count?"applied":outcome.written>0?"partially_applied":"precondition_failed",
                    detail=outcome.failure,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,
                    plan.symbolId,selectedEdits=editIds.Length,files,writesPerformed=outcome.written>0,safeToApply=false,
                    replacedFiles=outcome.written,journalRetained=outcome.journalSaved,
                    semanticValidationId=checkedReceipt?.id,semanticValidationUsed=checkedReceipt is not null,
                    rollbackId=application.rollbackId,rollbackScope=application.persistent?"persistent_workspace_journal":"latest_successful_application_in_this_session",
                    coverage="Staged file-by-file replacements, not an atomic tree transaction. Persistent receipts preserve originals for interrupted multi-file operations. No complete semantic rename or external writer exclusion."});
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Report("precondition_failed",e.Message);}
        }
        finally{control.Release();}
    }

    internal void InvalidateAfterWrite(){latest=null;semanticReceipt=null;}
    internal Task<string> Rollback(string rollbackId,long expectedRevision,bool acknowledgeRollback,CancellationToken token)
        =>workspace.RefactoringTransaction.Rollback(rollbackId,expectedRevision,acknowledgeRollback,token);
    internal Task<string> RecoveryStatus(CancellationToken token)=>workspace.RefactoringTransaction.RecoveryStatus(token);
    internal Task<string> DiscardRecovery(string rollbackId,bool acknowledgeDiscard,CancellationToken token)
        =>workspace.RefactoringTransaction.DiscardRecovery(rollbackId,acknowledgeDiscard,token);
}
