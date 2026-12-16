using System.Text.Json;

// Candidate replacements, not a transaction plan. Only a permutation of
// an ordinary fixed-arity global procedure is considered at this stage.
// No semantic receipt or apply API accepts this output.
internal static class SignatureTextPlan
{
    private sealed record Candidate(int id,string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string role);
    internal static async Task<object> Build(Workspace workspace,JsonElement preview,JsonElement ranges,CancellationToken token)
    {
        object Report(string status,string reason)=>new {status,reason,edits=Array.Empty<object>(),files=Array.Empty<object>(),
            complete=false,writesPerformed=false,safeToApply=false};
        if(!preview.GetProperty("orderChanged").GetBoolean()||preview.GetProperty("arityChanged").GetBoolean())
            return Report("review_only","only_nontrivial_permutations_supported");
        if(preview.GetProperty("procedure").GetProperty("owner").GetString()!="/"||
            preview.GetProperty("varargs").GetBoolean()||!preview.GetProperty("uniqueParameterNames").GetBoolean()||
            preview.GetProperty("hasDefaultsOrConstraints").GetBoolean()||preview.GetProperty("signatureFamily").GetProperty("total").GetInt32()!=0)
            return Report("review_only","unsupported_signature_shape");
        var order=preview.GetProperty("newOrder").EnumerateArray().Select(e=>e.GetInt32()).ToArray();
        var candidates=new List<Candidate>();
        var reasons=new List<object>();
        bool Add(JsonElement range,int[] indices,string role)
        {
            if(range.GetProperty("status").GetString()!="verified_source_candidate")return false;
            var slots=range.GetProperty("slots").EnumerateArray().ToArray();
            if(indices.Length!=slots.Length||indices.Any(i=>i<0||i>=slots.Length)||indices.Distinct().Count()!=indices.Length)return false;
            var expected=range.GetProperty("expectedText").GetString()!;
            var replacement=string.Join(", ",indices.Select(i=>slots[i].GetProperty("text").GetString()!));
            // An unchanged slot order is not a request to reformat source.
            if(indices.Select((v,i)=>v==i).All(v=>v)||expected==replacement)return true;
            candidates.Add(new(candidates.Count+1,range.GetProperty("file").GetString()!,range.GetProperty("sha256").GetString()!,
                range.GetProperty("line").GetInt32(),range.GetProperty("startColumn").GetInt32(),range.GetProperty("endColumnExclusive").GetInt32(),
                expected,replacement,role));
            return true;
        }
        if(!Add(ranges.GetProperty("declaration"),order,"declaration"))
            return Report("review_only","declaration_range_unverified");
        var calls=preview.GetProperty("calls");
        var rows=calls.GetProperty("items").EnumerateArray().ToArray();
        var examined=new HashSet<int>();
        foreach(var item in ranges.GetProperty("calls").EnumerateArray())
        {
            var index=item.GetProperty("pageIndex").GetInt32();
            examined.Add(index);
            var row=rows[index];
            var status=row.GetProperty("status").GetString();
            var boundary=row.GetProperty("boundary");
            if(status=="named_labels_unchanged_review")continue; // no positional rewrite suggested
            if(status!="argument_order_review"&&status!="positional_slots_unchanged_review"||
                boundary.GetProperty("argumentCount").GetInt32()!=order.Length||
                row.GetProperty("requiresDispatchReview").GetBoolean()||
                row.GetProperty("argumentOrderEvidence").GetProperty("riskyPairs").GetInt32()!=0||
                boundary.GetProperty("arguments").EnumerateArray().Any(a=>a.GetProperty("effects").GetProperty("classification").GetString()!="literal_syntax"||
                    a.GetProperty("literalValue").ValueKind!=JsonValueKind.Object))
            {reasons.Add(new {pageIndex=index,reason="argument_mapping_or_evaluation_requires_review"});continue;}
            if(!Add(item.GetProperty("range"),order,"call_arguments"))
                reasons.Add(new {pageIndex=index,reason="call_range_unverified"});
        }
        bool limited=calls.GetProperty("offset").GetInt32()!=0||calls.GetProperty("total").GetInt32()!=rows.Length||
            examined.Count!=rows.Length||preview.GetProperty("scanLimited").GetBoolean()||
            preview.GetProperty("virtualScanTruncated").GetBoolean()||preview.GetProperty("unresolvedSameNameSites").GetInt32()!=0||
            preview.GetProperty("virtualCandidateSites").GetInt32()!=0||
            preview.GetProperty("indexedIncomingSites").GetInt32()!=calls.GetProperty("total").GetInt32();
        if(candidates.Count==0)return Report("review_only","no_changed_ranges");
        var files=new List<object>();
        try
        {
            foreach(var group in candidates.GroupBy(c=>c.file,OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal))
            {
                var bytes=await RefactoringText.Read(workspace,group.Key,token);
                var hash=RefactoringText.Hash(bytes);
                if(group.Any(e=>e.sha256!=hash))return Report("stale","source_hash_changed");
                var result=RefactoringText.Apply(bytes,group.Select(e=>new RefactoringText.TextEdit(
                    e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                files.Add(new {file=group.Key,beforeSha256=hash,afterSha256=RefactoringText.Hash(result),
                    beforeBytes=bytes.Length,afterBytes=result.Length});
            }
        }
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {return Report("review_only",e.Message);}
        return new {status=limited||reasons.Count>0?"partial_text_candidates":"text_candidates_verified",
            edits=candidates,files,reviewSites=reasons,scanLimited=limited,complete=false,writesPerformed=false,safeToApply=false,
            coverage="Physical replacements and output hashes only; no persisted plan, semantic validation or write authorization. Global fixed-arity permutation without defaults; only literal positional call reorder candidates. Other call sites, implicit args and runtime behavior require separate proof."};
    }
}
