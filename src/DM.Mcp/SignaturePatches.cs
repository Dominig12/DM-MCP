using System.Text.Json;

// Only complete, internally generated and semantically checked candidate
// sets are retained. The whole migration is reviewed/applied together;
// callers cannot supply replacement text or select a subset of edits.
internal sealed class SignaturePatches(Workspace workspace)
{
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private SemaphoreSlim Control=>workspace.RefactoringTransaction.Control;
    private sealed record Edit(int id,string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string role);
    private sealed record FileHash(string file,string beforeSha256,string afterSha256);
    private sealed record Plan(string id,string semanticValidationId,long revision,string symbolId,
        string fingerprint,Edit[] edits,FileHash[] files);
    private Plan? latest;
    internal void InvalidateAfterWrite()=>latest=null;

    internal async Task<string> Prepare(string path,string name,int[] newOrder,int? definitionIndex,long? expectedRevision,CancellationToken token)
    {
        if(workspace.Options.NavigationBackend!="native")
            throw new ArgumentException("Signature patch plans require native navigation.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var ct=timeout.Token;
        await Control.WaitAsync(ct);
        try
        {
            // A failed new attempt cannot leave an older signature receipt
            // available for accidental application.
            latest=null;
            var preview=await workspace.Graph("signature_change",path,name,false,0,100,ct,definitionIndex,
                code:JsonSerializer.Serialize(new {newOrder,addedParameters=Array.Empty<string>()}),expectedRevision:expectedRevision);
            preview=await SignatureSourceRanges.Enrich(workspace,preview,ct);
            preview=await SignatureSemanticProbe.Enrich(workspace,preview,ct);
            using var doc=JsonDocument.Parse(preview);
            var root=doc.RootElement;
            if(root.TryGetProperty("error",out _))return preview;
            var semantic=root.GetProperty("semantic");
            var text=root.GetProperty("textPlan");
            string Reject(string detail)=>JsonSerializer.Serialize(new {status="review_only",detail,preview=root,
                writesPerformed=false,safeToApply=false});
            if(text.GetProperty("status").GetString()!="text_candidates_verified"||
                semantic.GetProperty("status").GetString()!="observed_signature_consistent"||
                !semantic.GetProperty("literalParameterMappingMatches").GetBoolean()||
                !semantic.GetProperty("callInventoryMatches").GetBoolean()||
                !semantic.GetProperty("inputsCovered").GetBoolean())
                return Reject("consistent_semantic_validation_required");
            var revision=root.GetProperty("revision").GetInt64();
            if(workspace.CurrentRevision!=revision)return Reject("workspace_revision_changed");
            var edits=text.GetProperty("edits").Deserialize<Edit[]>()!;
            var files=text.GetProperty("files").Deserialize<FileHash[]>()!;
            if(edits.Length is <1 or >RefactoringText.MaxEdits||files.Length is <1 or >RenameRecoveryJournal.MaxFiles)
                return Reject("transaction_capacity_exceeded");
            if(files.Length>1&&!workspace.RefactoringTransaction.PersistentRecovery)
                return Reject("multi_file_recovery_required");
            var fingerprint=semantic.GetProperty("inputFingerprint").GetString();
            if(string.IsNullOrWhiteSpace(fingerprint))return Reject("semantic_fingerprint_missing");
            var sourceOriginEvidence=await RefactoringSourceOrigin.Check(workspace,edits.Select(e=>
                new RefactoringSourceOrigin.Range(e.file,e.sha256,e.line,e.startColumn,e.endColumnExclusive,e.expectedText)).ToArray(),revision,ct);
            if(sourceOriginEvidence.failure is not null)
                return JsonSerializer.Serialize(new {status="review_only",detail=sourceOriginEvidence.failure,
                    sourceOriginEvidence,preview=root,writesPerformed=false,safeToApply=false});
            latest=new(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),revision,
                root.GetProperty("procedure").GetProperty("symbolId").GetString()!,fingerprint,edits,files);
            return JsonSerializer.Serialize(new {status="review_required",plan=new {latest.id,latest.semanticValidationId,
                latest.revision,latest.symbolId,latest.edits,latest.files},semantic,sourceOriginEvidence,writesPerformed=false,safeToApply=false,
                coverage="Latest session-local signature plan, all edits required together. Bounded observed semantic correspondence only; no runtime equivalence proof. Explicit write permission, acknowledgement and exact reviewed hashes are required."});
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
            throw new ArgumentException("Supply the exact reviewed file-to-afterSha256 mapping.");
        var reviewed=new Dictionary<string,string>(Paths);
        foreach(var pair in expectedAfterHashes)
            if(!reviewed.TryAdd(pair.Key,pair.Value.ToLowerInvariant()))throw new ArgumentException("Duplicate reviewed file path.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct=timeout.Token;
        await Control.WaitAsync(ct);
        try
        {
            var plan=latest;
            string Reject(string status,string detail)=>JsonSerializer.Serialize(new {status,detail,planId,
                currentRevision=workspace.CurrentRevision,writesPerformed=false,safeToApply=false});
            if(plan is null||plan.id!=planId)return Reject("plan_missing_or_replaced","unknown_plan");
            if(string.IsNullOrWhiteSpace(semanticValidationId)||plan.semanticValidationId!=semanticValidationId)
                return Reject("precondition_failed","semantic_validation_missing_or_mismatched");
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
                    var original=await RefactoringText.Read(workspace,file.file,ct);
                    if(RefactoringText.Hash(original)!=file.beforeSha256)
                    {latest=null;return Reject("stale","file_hash_changed");}
                    var group=plan.edits.Where(e=>Paths.Equals(e.file,file.file)).ToArray();
                    if(group.Any(e=>e.sha256!=file.beforeSha256))
                        return Reject("precondition_failed","inconsistent_plan_hashes");
                    var output=RefactoringText.Apply(original,group.Select(e=>new RefactoringText.TextEdit(
                        e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                    var hash=RefactoringText.Hash(output);
                    if(hash!=file.afterSha256||hash==file.beforeSha256)
                        return Reject("precondition_failed","semantic_validation_output_mismatch");
                    bytes+=original.Length;
                    if(bytes>RenameRecoveryJournal.MaxOriginalBytes||output.Length>RefactoringText.MaxBytes)
                        return Reject("precondition_failed","recovery_capacity_exceeded");
                    expected.Add(file.file,file.beforeSha256);
                    writes.Add(new(file.file,file.beforeSha256,output));
                    originals.Add(new(file.file,file.beforeSha256,hash,original));
                }
                var receipt=new RenameUndoReceipt(Guid.NewGuid().ToString("N"),plan.id,originals.ToArray());
                var application=await workspace.RefactoringTransaction.ApplyLocked(plan.revision,expected,writes,receipt,async cancellation=>{
                    var matches=await SemanticSourceSnapshot.MatchesFingerprint(workspace,plan.fingerprint,cancellation);
                    if(!matches)latest=null;
                    return matches;
                },ct);
                var outcome=application.outcome;
                if(outcome.written==0&&!outcome.journalSaved)return Reject("precondition_failed",outcome.failure??"write_rejected");
                // Even a prepared-but-interrupted journal consumes the plan.
                latest=null;
                return JsonSerializer.Serialize(new {status=outcome.written==writes.Count?"applied":outcome.written>0?"partially_applied":"precondition_failed",
                    detail=outcome.failure,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,plan.symbolId,
                    plan.semanticValidationId,semanticValidationUsed=true,files=plan.files,replacedFiles=outcome.written,
                    writesPerformed=outcome.written>0,safeToApply=false,journalRetained=outcome.journalSaved,
                    rollbackId=application.rollbackId,rollbackScope=application.persistent?"persistent_workspace_journal":"latest_successful_application_in_this_session",
                    coverage="Whole reviewed migration, staged file-by-file replacement; not atomic across files. Bounded static correspondence, no complete runtime equivalence."});
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Reject("precondition_failed",e.Message);}
        }
        finally{Control.Release();}
    }
}
