using System.Text.Json;

// Shared physical range evidence; never a proof of complete macro provenance.
// Callers retain their own semantic receipt and write authorization.
internal static class RefactoringSourceOrigin
{
    internal sealed record Range(string file,string sha256,int line,int startColumn,int endColumnExclusive,string expectedText);
    internal sealed record Row(string file,int line,int startColumn,int endColumnExclusive,string status);
    internal sealed record Evidence(int checkedRanges,int incompleteRanges,int requests,int observedOverlaps,Row[] items,
        string? failure=null,Range? failedRange=null,JsonElement? sourceOrigin=null)
    {
        public bool complete=>false;
        public bool preprocessorOriginVerified=>false;
    }

    internal static async Task<Evidence> Check(Workspace workspace,Range[] ranges,long revision,CancellationToken token)
    {
        if(ranges.Length is <1 or >RefactoringText.MaxEdits)
            return new(0,0,0,0,[],"source_origin_range_unavailable_or_changed");
        var paths=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var rows=new Row?[ranges.Length];
        int incomplete=0,requests=0,overlaps=0;
        Evidence Result(string? failure=null,Range? failed=null,JsonElement? origin=null)
        {
            var retained=rows.OfType<Row>().ToArray();
            return new(retained.Length,incomplete,requests,overlaps,retained,failure,failed,origin);
        }
        foreach(var group in ranges.Select((range,index)=>(range,index)).GroupBy(x=>x.range.file,paths))
        {
            foreach(var batch in group.Chunk(8))
            {
                token.ThrowIfCancellationRequested();
                if(batch.Any(x=>x.range.line<1||x.range.startColumn<1||
                    x.range.endColumnExclusive<=x.range.startColumn||x.range.endColumnExclusive>ushort.MaxValue||
                    x.range.endColumnExclusive-x.range.startColumn>2048))
                    return Result("source_origin_range_unavailable_or_changed");
                var raw=await workspace.Graph("native_source_origin",workspace.FileInRoot(group.Key,".dm"),
                    JsonSerializer.Serialize(new {ranges=batch.Select(x=>new {x.range.line,x.range.startColumn,x.range.endColumnExclusive})}),
                    false,0,1,token,expectedRevision:revision);
                requests++;
                using var doc=JsonDocument.Parse(raw);
                var answer=doc.RootElement;
                if(answer.TryGetProperty("error",out _)||
                    !answer.TryGetProperty("revision",out var returnedRevision)||returnedRevision.GetInt64()!=revision||
                    !answer.TryGetProperty("items",out var items)||items.GetArrayLength()!=batch.Length)
                    return Result("source_origin_range_unavailable_or_changed");
                for(int i=0;i<batch.Length;i++)
                {
                    var (range,index)=batch[i];
                    var origin=items[i];
                    try
                    {
                        if(origin.GetProperty("sha256").GetString()!=range.sha256||
                            origin.GetProperty("line").GetInt32()!=range.line||
                            origin.GetProperty("startColumn").GetInt32()!=range.startColumn||
                            origin.GetProperty("endColumnExclusive").GetInt32()!=range.endColumnExclusive||
                            origin.GetProperty("sourceText").GetString()!=range.expectedText)
                            return Result("source_origin_range_unavailable_or_changed",range);
                        var status=origin.GetProperty("status").GetString()??"incomplete";
                        var macroOverlaps=origin.GetProperty("macroOverlaps");
                        var argumentOverlaps=origin.GetProperty("macroArgumentOverlaps");
                        if(macroOverlaps.ValueKind!=JsonValueKind.Array||argumentOverlaps.ValueKind!=JsonValueKind.Array)
                            return Result("source_origin_response_invalid",range,origin.Clone());
                        var macroCount=macroOverlaps.GetArrayLength();
                        var count=macroCount+argumentOverlaps.GetArrayLength();
                        var scanLimited=origin.GetProperty("scanLimited").GetBoolean();
                        var invocationScanLimited=origin.GetProperty("invocationScanLimited").GetBoolean();
                        var diagnostics=origin.GetProperty("annotationDiagnostics").GetInt32();
                        rows[index]=new(range.file,range.line,range.startColumn,range.endColumnExclusive,status);
                        if(status!="no_macro_overlap_observed")incomplete++;
                        overlaps+=count;
                        if(count>0)
                            return Result(macroCount>0?"observed_macro_overlap":"observed_macro_argument_overlap",range,origin.Clone());
                        // Absence of a reported overlap is only usable when the
                        // bounded scan actually completed cleanly. A limited
                        // scan or annotation diagnostic cannot authorize a
                        // write-capable receipt.
                        if(status!="no_macro_overlap_observed"||scanLimited||invocationScanLimited||diagnostics!=0)
                            return Result("source_origin_incomplete",range,origin.Clone());
                    }
                    catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or JsonException)
                    {
                        return Result("source_origin_response_invalid",range,origin.Clone());
                    }
                }
            }
        }
        if(workspace.CurrentRevision!=revision)return Result("workspace_revision_changed");
        return Result();
    }
}
