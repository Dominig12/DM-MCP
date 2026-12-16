using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Only the host-generated latest plan can be validated. No caller-provided
// ranges, paths, replacement text or hashes are accepted at validation time.
internal sealed class RenamePatches(Workspace workspace)
{
    private const int MaxBytes=4*1024*1024, MaxEdits=100;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private readonly SemaphoreSlim control=new(1,1);
    private sealed record Edit(int id,string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string[] roles,string confidence,string reason);
    private sealed record Plan(string id,long revision,string symbolId,string oldName,string newName,string originFile,string originSha256,
        Edit[] edits,JsonElement coverage,JsonElement collisionHints,JsonElement scopeConflicts,int totalLocations,int omittedLocations);
    private Plan? latest;
    private sealed record SemanticReceipt(string id,string planId,long revision,int[] editIds,
        Dictionary<string,string> afterHashes,string status,string? inputFingerprint);
    private SemanticReceipt? semanticReceipt;
    private static bool RequireSemanticValidation=>Environment.GetEnvironmentVariable("DM_MCP_REQUIRE_SEMANTIC_REFACTOR")=="1";
    private readonly RenameRecoveryJournal journal=new(workspace);
    private RenameUndoReceipt? undo;
    private sealed record WriteEntry(string file,string beforeSha256,byte[] bytes);
    private sealed record WriteOutcome(int written,string? failure,bool journalSaved);
    private static bool WriteEnabled=>Environment.GetEnvironmentVariable("DM_MCP_ALLOW_REFACTOR_WRITE")=="1";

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

    private async Task<byte[]> Read(string file,CancellationToken token)
    {
        var full=workspace.FileInRoot(file,".dm");
        for(FileSystemInfo? item=new FileInfo(full);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
            if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked source paths are unsupported.");
        await using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        if(stream.Length>MaxBytes)throw new IOException("Source exceeds 4 MiB limit.");
        using var buffer=new MemoryStream();
        var chunk=new byte[65536];int n;
        while((n=await stream.ReadAsync(chunk.AsMemory(),token))>0)
        {
            if(buffer.Length+n>MaxBytes)throw new IOException("Source exceeds 4 MiB limit.");
            buffer.Write(chunk,0,n);
        }
        return buffer.ToArray();
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Identifier(char c)=>char.IsAsciiLetterOrDigit(c)||c=='_';

    private static (int start,int end) Range(string text,int[] starts,Edit edit)
    {
        if(edit.line<1||edit.line>starts.Length)throw new InvalidOperationException("Planned line is outside the file.");
        int start=starts[edit.line-1];
        // Preview strips a UTF-8 BOM and normalizes CRLF only for coordinates.
        // Keep the original text, BOM and all newline bytes in the dry run.
        if(edit.line==1&&text.StartsWith('\uFEFF'))start++;
        int end=edit.line<starts.Length?starts[edit.line]-1:text.Length;
        if(end>start&&text[end-1]=='\r'&&edit.line<starts.Length)end--;
        var line=text.AsSpan(start,end-start);
        foreach(var ch in line)if(!char.IsAscii(ch))throw new InvalidOperationException("Non-ASCII planned line.");
        int a=edit.startColumn-1,b=edit.endColumnExclusive-1;
        if(a<0||b<a||b>line.Length||b-a!=edit.expectedText.Length||
            !line[a..b].SequenceEqual(edit.expectedText.AsSpan())||
            (a>0&&Identifier(line[a-1]))||(b<line.Length&&Identifier(line[b])))
            throw new InvalidOperationException("Planned token range no longer matches.");
        return(start+a,start+b);
    }
    internal Task<string> Validate(string planId,int[] editIds,CancellationToken token,bool semanticCheck=false)
        =>Process(planId,editIds,null,null,false,token,semanticCheck);

    internal Task<string> Apply(string planId,int[] editIds,string expectedAfterSha256,bool acknowledgePartialRename,CancellationToken token,string? semanticValidationId=null)
    {
        if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_REFACTOR_WRITE")!="1")
            throw new InvalidOperationException("Refactoring writes disabled. Set DM_MCP_ALLOW_REFACTOR_WRITE=1 explicitly.");
        if(!acknowledgePartialRename)throw new ArgumentException("Explicit acknowledgement of partial rename coverage is required.");
        if(expectedAfterSha256 is null||expectedAfterSha256.Length!=64||expectedAfterSha256.Any(c=>!char.IsAsciiHexDigit(c)))
            throw new ArgumentException("Supply the expected afterSha256 from the reviewed dry run.");
        return Process(planId,editIds,expectedAfterSha256.ToLowerInvariant(),null,true,token,semanticValidationId:semanticValidationId);
    }

    internal Task<string> ApplyTransaction(string planId,int[] editIds,Dictionary<string,string> expectedAfterHashes,bool acknowledgePartialRename,CancellationToken token,string? semanticValidationId=null)
    {
        if(!WriteEnabled)throw new InvalidOperationException("Refactoring writes disabled.");
        if(!acknowledgePartialRename)throw new ArgumentException("Explicit acknowledgement of partial rename coverage is required.");
        if(!journal.Enabled)throw new InvalidOperationException("Multi-file application requires DM_MCP_REFACTOR_JOURNAL_DIR.");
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
            string Report(string status,string? detail=null,object? files=null,object? semantic=null)=>JsonSerializer.Serialize(new {
                status,detail,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,plan.symbolId,
                selectedEdits=editIds.Length,files,safeToApply=false,writesPerformed=false,
                semanticWriteBlocked,plan.scopeConflicts,semantic,semanticValidationRequired=RequireSemanticValidation,
                semanticValidation=semanticCheck&&semanticReceipt?.planId==plan.id?new {semanticReceipt.id,semanticReceipt.status,
                    eligible=semanticReceipt.status=="selected_bindings_consistent"&&semanticReceipt.inputFingerprint is not null}:null,
                coverage="Text validation is separate from semantic conflict evidence. Reported blockers prevent writes; absence of blockers does not prove semantic completeness or exclude concurrent external writes."});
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
            if(apply&&(RequireSemanticValidation||semanticValidationId is not null))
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
                var writes=new List<WriteEntry>();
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
                    var text=Utf8.GetString(bytes);
                    var starts=new List<int>{0};
                    for(int i=0;i<text.Length;i++)if(text[i]=='\n')starts.Add(i+1);
                    var lines=starts.ToArray();
                    var ranges=chosen.Select(e=>(edit:e,range:Range(text,lines,e))).OrderByDescending(e=>e.range.start).ToArray();
                    int boundary=text.Length;
                    var edited=new StringBuilder(text);
                    foreach(var item in ranges)
                    {
                        if(item.range.end>boundary)throw new InvalidOperationException("Overlapping planned edits.");
                        boundary=item.range.start;
                        edited.Remove(item.range.start,item.range.end-item.range.start).Insert(item.range.start,item.edit.newText);
                    }
                    var result=Utf8.GetBytes(edited.ToString());
                    if(result.Length>MaxBytes+MaxEdits*128)throw new IOException("Dry-run output exceeds limit.");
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
                    semanticReceipt=new(Guid.NewGuid().ToString("N"),plan.id,plan.revision,editIds.OrderBy(id=>id).ToArray(),
                        proposed.ToDictionary(e=>e.Key,e=>Hash(e.Value),Paths),semanticStatus,fingerprint);
                    return Report("text_preconditions_verified",files:files,semantic:semantic);
                }
                if(checkedReceipt is not null&&(checkedReceipt.afterHashes.Count!=writes.Count||
                    writes.Any(w=>!checkedReceipt.afterHashes.TryGetValue(w.file,out var h)||h!=Hash(w.bytes))))
                    return Report("precondition_failed","semantic_validation_output_mismatch");
                var pendingUndo=new RenameUndoReceipt(Guid.NewGuid().ToString("N"),plan.id,originals.ToArray());
                using var lease=journal.Open();
                if(lease is null&&writes.Count!=1)throw new InvalidOperationException("Multi-file application requires persistent recovery.");
                if(lease is not null&&await lease.Load(ct) is not null)
                    return Report("precondition_failed","outstanding_recovery_journal");
                var outcome=await ReplaceBatch(plan.revision,expected,writes,lease,pendingUndo,ct,checkedReceipt?.inputFingerprint);
                if(outcome.written==0&&!outcome.journalSaved)
                    return Report("precondition_failed",outcome.failure);
                // Any persisted receipt must be discoverable even if no source
                // was replaced. Partial operations retain all original bytes.
                return JsonSerializer.Serialize(new {status=outcome.written==writes.Count?"applied":outcome.written>0?"partially_applied":"precondition_failed",
                    detail=outcome.failure,planId=plan.id,plan.revision,currentRevision=workspace.CurrentRevision,
                    plan.symbolId,selectedEdits=editIds.Length,files,writesPerformed=outcome.written>0,safeToApply=false,
                    replacedFiles=outcome.written,journalRetained=outcome.journalSaved,
                    semanticValidationId=checkedReceipt?.id,semanticValidationUsed=checkedReceipt is not null,
                    rollbackId=pendingUndo.id,rollbackScope=lease is null?"latest_successful_application_in_this_session":"persistent_workspace_journal",
                    coverage="Staged file-by-file replacements, not an atomic tree transaction. Persistent receipts preserve originals for interrupted multi-file operations. No complete semantic rename or external writer exclusion."});
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Report("precondition_failed",e.Message);}
        }
        finally{control.Release();}
    }

    // The workspace gate serializes cooperating MCP operations. After the
    // first move, our own writes advance the watcher revision. Recheck all
    // known file hashes before every move instead of ignoring revision drift
    // silently. This is not a filesystem-wide transaction.
    private async Task<WriteOutcome> ReplaceBatch(long revision,Dictionary<string,string> expected,
        List<WriteEntry> writes,RenameRecoveryJournal.Lease? lease,RenameUndoReceipt? save,CancellationToken token,string? semanticFingerprint=null)
    {
        int written=0;bool journalSaved=false;string? failure=null;
        var temps=new List<(WriteEntry entry,string full,string temp)>();
        var observed=new Dictionary<string,string>(expected,Paths);
        async Task<bool> Matches(CancellationToken ct)
        {
            foreach(var pair in observed)
                if(Hash(await Read(pair.Key,ct))!=pair.Value)return false;
            return true;
        }
        try
        {
            var completed=await workspace.WithRefactorWriteGate(revision,async ct=>{
                foreach(var entry in writes)
                {
                    var full=workspace.FileInRoot(entry.file,".dm");
                    var temp=Path.Combine(Path.GetDirectoryName(full)!,".dm-mcp-"+Guid.NewGuid().ToString("N")+".tmp");
                    await using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                    {
                        temps.Add((entry,full,temp));
                        await stream.WriteAsync(entry.bytes.AsMemory(),ct);
                        await stream.FlushAsync(ct);
                        stream.Flush(true);
                    }
                    if(!OperatingSystem.IsWindows())File.SetUnixFileMode(temp,File.GetUnixFileMode(full));
                }
                if(semanticFingerprint is not null&&!await RenameSemanticProbe.MatchesFingerprint(workspace,semanticFingerprint,ct))
                {failure="semantic_validation_inputs_changed";semanticReceipt=null;return false;}
                if(!await Matches(ct)||workspace.CurrentRevision!=revision||!WriteEnabled)return false;
                if(lease is not null&&save is not null)
                {
                    await lease.Save(save,ct);
                    journalSaved=true;
                }
                foreach(var item in temps)
                {
                    ct.ThrowIfCancellationRequested();
                    if(!await Matches(ct)||!WriteEnabled||(written==0&&workspace.CurrentRevision!=revision))return false;
                    ct.ThrowIfCancellationRequested();
                    File.Move(item.temp,item.full,true);
                    written++;
                    latest=null;
                    semanticReceipt=null;
                    undo=save;
                    workspace.Invalidate();
                    observed[item.entry.file]=Hash(item.entry.bytes);
                }
                return true;
            },token);
            if(!completed)failure??="final_write_preconditions_failed";
        }
        catch(OperationCanceledException) when(written>0||journalSaved)
        {failure="interrupted_after_recovery_prepared";}
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {failure=e.Message;}
        finally
        {
            foreach(var item in temps)
                try{File.Delete(item.temp);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return new(written,failure,journalSaved);
    }

    internal async Task<string> Rollback(string rollbackId,long expectedRevision,bool acknowledgeRollback,CancellationToken token)
    {
        if(!WriteEnabled)throw new InvalidOperationException("Refactoring writes disabled.");
        if(!acknowledgeRollback)throw new ArgumentException("Explicit rollback acknowledgement is required.");
        if(expectedRevision<0)throw new ArgumentException("Expected revision must be nonnegative.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct=timeout.Token;
        await control.WaitAsync(ct);
        try
        {
            using var lease=journal.Open();
            var receipt=lease is null?undo:await lease.Load(ct);
            if(receipt is null||receipt.id!=rollbackId)
                return JsonSerializer.Serialize(new {status="rollback_missing_or_replaced",writesPerformed=false});
            var first=receipt.files[0];
            string Report(string status,int written=0,string? detail=null)=>JsonSerializer.Serialize(new {
                status,detail,rollbackId=receipt.id,receipt.planId,file=receipt.files.Length==1?first.file:null,
                beforeSha256=receipt.files.Length==1?first.beforeSha256:null,afterSha256=receipt.files.Length==1?first.afterSha256:null,
                expectedRevision,currentRevision=workspace.CurrentRevision,writesPerformed=written>0,restoredFiles=written,
                persistent=lease is not null,journalRetained=lease is not null,
                coverage="Restore applied files only, requiring all journal files to match original or applied hashes before first write. Interrupted rollback can be retried from retained journal. No atomic tree rollback."
            });
            if(workspace.CurrentRevision!=expectedRevision)return Report("stale",detail:"workspace_revision_changed");
            try
            {
                var expected=new Dictionary<string,string>(Paths);
                var writes=new List<WriteEntry>();
                foreach(var entry in receipt.files)
                {
                    var hash=Hash(await Read(entry.file,ct));
                    if(hash==entry.beforeSha256&&lease is not null){expected.Add(entry.file,hash);continue;}
                    if(hash!=entry.afterSha256)return Report("precondition_failed",detail:"content_conflict: "+entry.file);
                    expected.Add(entry.file,hash);
                    writes.Add(new(entry.file,hash,entry.original));
                }
                if(workspace.CurrentRevision!=expectedRevision)return Report("stale",detail:"workspace_revision_changed");
                if(writes.Count==0)return Report("already_original");
                var outcome=await ReplaceBatch(expectedRevision,expected,writes,lease,null,ct);
                return outcome.written==writes.Count?Report("rolled_back",outcome.written):
                    Report(outcome.written>0?"partially_rolled_back":"precondition_failed",outcome.written,outcome.failure);
            }
            catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
            {return Report("precondition_failed",detail:e.Message);}
        }
        finally{control.Release();}
    }

    internal async Task<string> RecoveryStatus(CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            using var lease=journal.Open();
            if(lease is null)return JsonSerializer.Serialize(new {status="disabled",persistent=false});
            var receipt=await lease.Load(token);
            if(receipt is null)return JsonSerializer.Serialize(new {status="empty",persistent=true});
            var revision=workspace.CurrentRevision;
            var rows=new List<(RenameUndoFile entry,string status,string? hash,string? detail)>();
            foreach(var entry in receipt.files)
            {
                try
                {
                    var hash=Hash(await Read(entry.file,token));
                    rows.Add((entry,hash==entry.beforeSha256?"original_present":hash==entry.afterSha256?"applied_present":"content_conflict",hash,null));
                }
                catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
                {rows.Add((entry,"observation_unavailable",null,e.Message));}
            }
            var status=revision!=workspace.CurrentRevision?"changed_during_inspection":
                rows.Any(r=>r.status=="observation_unavailable")?"observation_unavailable":
                rows.Any(r=>r.status=="content_conflict")?"content_conflict":
                rows.All(r=>r.status=="original_present")?"original_present":
                rows.All(r=>r.status=="applied_present")?"applied_present":"partially_applied";
            var first=rows[0];bool single=rows.Count==1;
            return JsonSerializer.Serialize(new {status,persistent=true,rollbackId=receipt.id,receipt.planId,
                file=single?first.entry.file:null,beforeSha256=single?first.entry.beforeSha256:null,
                afterSha256=single?first.entry.afterSha256:null,observedSha256=single?first.hash:null,detail=single?first.detail:null,
                currentRevision=workspace.CurrentRevision,originalBytes=receipt.files.Sum(e=>e.original.Length),writesPerformed=false,
                files=rows.Select(r=>new {r.entry.file,r.status,observedSha256=r.hash,r.detail,r.entry.beforeSha256,r.entry.afterSha256}),
                coverage="Observed current file hashes against persisted originals and planned outputs. Mixed original/applied state can be rolled back explicitly; conflicts require review. No automatic recovery."});
        }
        finally{control.Release();}
    }

    internal async Task<string> DiscardRecovery(string rollbackId,bool acknowledgeDiscard,CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_REFACTOR_WRITE")!="1")
            throw new InvalidOperationException("Refactoring writes disabled.");
        if(!acknowledgeDiscard)throw new ArgumentException("Explicit acknowledgement of permanent journal removal required.");
        await control.WaitAsync(token);
        try
        {
            using var lease=journal.Open()??throw new InvalidOperationException("Recovery journal disabled.");
            var receipt=await lease.Load(token);
            if(receipt is null||receipt.id!=rollbackId)
                return JsonSerializer.Serialize(new {status="rollback_missing_or_replaced",journalRemoved=false,writesPerformed=false});
            token.ThrowIfCancellationRequested();
            lease.Discard();
            undo=null;
            return JsonSerializer.Serialize(new {status="discarded",rollbackId,journalRemoved=true,writesPerformed=false});
        }
        finally{control.Release();}
    }
}
