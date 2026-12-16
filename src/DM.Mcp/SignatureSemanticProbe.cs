using System.Text.Json;
using static SemanticSourceSnapshot;

// Read-only proof of bounded observed correspondence, not runtime equivalence.
// Only host-generated text candidates enter this experiment.
internal static class SignatureSemanticProbe
{
    private sealed record Edit(string file,string sha256,int line,int startColumn,int endColumnExclusive,string expectedText,string newText,string role);
    private sealed record Point(string file,int line,int column);
    private sealed record Reference(Point point,string access);
    private sealed record Parameter(string name,Reference[] references);
    private sealed record Call(string caller,Point point,int count,string resolution,string parameterValues);
    private sealed record Observation(string[] inputs,Parameter[] parameters,Call[] calls);
    private static Point ReadPoint(JsonElement p,string root)
    {
        var path=Path.GetFullPath(p.GetProperty("file").GetString()!,root);
        if(!Inside(root,path))throw new InvalidOperationException("External source location.");
        var file=Relative(root,path);
        if(OperatingSystem.IsWindows())file=file.ToLowerInvariant();
        return new(file,p.GetProperty("line").GetInt32(),p.GetProperty("column").GetInt32());
    }
    private static Point Project(Point point,Edit[] edits)
    {
        int delta=0;
        foreach(var e in edits.Where(e=>Paths.Equals(e.file,point.file)&&e.line==point.line).OrderBy(e=>e.startColumn))
        {
            if(point.column<e.startColumn)break;
            if(point.column<e.endColumnExclusive)throw new InvalidOperationException("Observed reference overlaps a replacement.");
            delta+=e.newText.Length-e.expectedText.Length;
        }
        return point with {column=point.column+delta};
    }
    private static int Int(JsonElement e,string key)=>e.GetProperty(key).GetInt32();
    private static bool Flag(JsonElement e,string key)=>e.GetProperty(key).GetBoolean();
    private static string Str(JsonElement e,string key)=>e.GetProperty(key).GetString()!;
    private static async Task<Observation> Observe(Workspace workspace,string executable,string copy,string dme,
        string name,string symbolId,int definitionIndex,string file,int line,int[] parameterColumns,string[] names,CancellationToken token)
    {
        var psi=workspace.StartInfo(executable,[Path.Combine(copy,dme)]);
        psi.WorkingDirectory=copy;
        using var graph=new GraphSession(psi);
        await graph.Initialize(token);
        if(Flag(graph.Initialization,"fatalParse")||Int(graph.Initialization,"parseErrors")!=0)
            throw new InvalidOperationException("Native parse diagnostics prevent signature validation.");
        async Task<JsonElement> Query(object args)
        {
            var answer=await graph.Query(args,token);
            if(!answer.TryGetProperty("result",out var result))throw new InvalidOperationException("Native signature probe query failed.");
            return result;
        }
        var env=await Query(new {method="semantic_environment",compact=true});
        if(Int(env,"unresolvedObservedFiles")!=0)throw new InvalidOperationException("Unresolved parser inputs.");
        var inputs=env.GetProperty("observedFiles").EnumerateArray().Select(e=>{
            var path=e.GetString()!;
            if(!Path.IsPathFullyQualified(path)||!Inside(copy,path))throw new InvalidOperationException("External parser input.");
            return Relative(copy,path);
        }).Distinct(Paths).OrderBy(v=>v,StringComparer.Ordinal).ToArray();
        if(inputs.Length==0)throw new InvalidOperationException("No observed parser inputs.");
        var identityOrder=Enumerable.Range(0,names.Length).ToArray();
        // Nontrivial order forces body evidence, even when observing the
        // already permuted copy. It does not modify the source.
        var evidenceOrder=identityOrder.Reverse().ToArray();
        var report=await Query(new {method="signature_change",path="/",name,definitionIndex,offset=0,limit=100,
            code=JsonSerializer.Serialize(new {newOrder=evidenceOrder,addedParameters=Array.Empty<string>()})});
        var parameters=report.GetProperty("parameters").EnumerateArray().ToArray();
        var actual=parameters.Select(p=>Str(p,"name")).ToArray();
        var body=report.GetProperty("bodyNameEvidence");
        var calls=report.GetProperty("calls");
        var items=calls.GetProperty("items").EnumerateArray().ToArray();
        if(!actual.SequenceEqual(names)||Str(report.GetProperty("procedure"),"symbolId")!=symbolId||
            !Flag(report,"hasBody")||Flag(report,"varargs")||Flag(report,"hasDefaultsOrConstraints")||
            Flag(report,"scanLimited")||Flag(report,"virtualScanTruncated")||Flag(body,"scanLimited")||Int(body,"total")!=0||
            Int(report,"unresolvedSameNameSites")!=0||Int(report,"virtualCandidateSites")!=0||
            Int(report.GetProperty("signatureFamily"),"total")!=0||
            Int(report,"indexedIncomingSites")!=items.Length||Int(calls,"total")!=items.Length||items.Length>16)
            throw new InvalidOperationException("Signature or call inventory not supported by isolated validation.");
        var observations=new List<Parameter>();
        for(int i=0;i<names.Length;i++)
        {
            var refs=await Query(new {method="native_references",path=Path.Combine(copy,file),
                name=JsonSerializer.Serialize(new {line,column=parameterColumns[i]}),offset=0,limit=100});
            var symbol=refs.GetProperty("symbol");
            if(symbol.ValueKind!=JsonValueKind.Object||Str(symbol,"kind")!="parameter"||Str(symbol,"name")!=names[i]||
                ReadPoint(symbol.GetProperty("location"),copy)!=ReadPoint(parameters[i].GetProperty("location"),copy)||
                Int(refs,"annotationDiagnostics")!=0||Flag(refs,"accessScanTruncated"))
                throw new InvalidOperationException("Parameter declaration or reference scan not verified.");
            var rows=refs.GetProperty("items").EnumerateArray().Select(r=>new Reference(
                ReadPoint(r.GetProperty("location"),copy),Str(r,"access"))).ToArray();
            if(Int(refs,"total")!=rows.Length||rows.Length>100)
                throw new InvalidOperationException("Parameter reference page incomplete.");
            observations.Add(new(names[i],rows));
        }
        var incoming=new List<Call>();
        foreach(var row in items)
        {
            var call=row.GetProperty("call");var boundary=row.GetProperty("boundary");
            var args=boundary.GetProperty("arguments").EnumerateArray().ToArray();
            if(Str(call,"resolution")!="exact"||Str(boundary,"mappingStatus")!="positional_candidate"||
                Int(boundary,"argumentCount")!=names.Length||args.Length!=names.Length||
                args.Any(a=>Str(a.GetProperty("effects"),"classification")!="literal_syntax"||
                    a.GetProperty("literalValue").ValueKind!=JsonValueKind.Object))
                throw new InvalidOperationException("Nonliteral or unresolved incoming call.");
            var values=new SortedDictionary<string,string>(StringComparer.Ordinal);
            for(int i=0;i<args.Length;i++)
            {
                var parameter=args[i].GetProperty("parameter");
                if(Int(parameter,"index")!=i||Str(parameter,"name")!=names[i])
                    throw new InvalidOperationException("Native argument-to-parameter projection mismatch.");
                var literal=args[i].GetProperty("literalValue");
                values.Add(names[i],literal.GetRawText());
            }
            incoming.Add(new(Str(call.GetProperty("source"),"symbolId"),ReadPoint(call.GetProperty("location"),copy),
                names.Length,Str(call,"resolution"),JsonSerializer.Serialize(values)));
        }
        return new(inputs,observations.ToArray(),incoming.ToArray());
    }
    internal static async Task<string> Enrich(Workspace workspace,string preview,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.TryGetProperty("error",out _))return preview;
        object Report(string status,string reason)=>new {status,reason,complete=false,workspaceWritesPerformed=false};
        object? report=null;
        DirectoryInfo? temporary=null;
        var revision=root.GetProperty("revision").GetInt64();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        try
        {
            var textPlan=root.GetProperty("textPlan");
            var ranges=root.GetProperty("sourceRanges");
            if(Str(textPlan,"status")!="text_candidates_verified"||!Flag(root,"hasBody"))
                report=Report("unsupported","Complete text candidate inventory required.");
            else
            {
                var declaration=ranges.GetProperty("declaration");
                var names=root.GetProperty("parameters").EnumerateArray().Select(p=>Str(p,"name")).ToArray();
                var slots=declaration.GetProperty("slots").EnumerateArray().ToArray();
                var order=root.GetProperty("newOrder").EnumerateArray().Select(e=>e.GetInt32()).ToArray();
                var rows=root.GetProperty("calls").GetProperty("items").EnumerateArray().ToArray();
                if(names.Length<2||!slots.Select(s=>Str(s,"text")).SequenceEqual(names)||
                    rows.Any(r=>Str(r.GetProperty("boundary"),"mappingStatus")!="positional_candidate"||
                        r.GetProperty("boundary").GetProperty("arguments").EnumerateArray().Any(a=>Str(a.GetProperty("effects"),"classification")!="literal_syntax"))||
                    Int(root.GetProperty("bodyNameEvidence"),"total")!=0)
                    report=Report("unsupported","Only bare parameter declarations and full literal positional calls are supported.");
                else
                {
                    var edits=textPlan.GetProperty("edits").Deserialize<Edit[]>()!;
                    var decl=edits.Single(e=>e.role=="declaration");
                    var beforeColumns=slots.Select(s=>Int(s,"startColumn")).ToArray();
                    var afterNames=order.Select(i=>names[i]).ToArray();
                    var afterColumns=new List<int>();int column=decl.startColumn;
                    foreach(var n in afterNames){afterColumns.Add(column);column+=n.Length+2;}
                    var procedure=root.GetProperty("procedure");
                    var accepted=await workspace.WithRefactorWriteGate(revision,async ct=>{
                        var executable=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
                        if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable)){report=Report("unsupported","Absolute native worker path required.");return true;}
                        var dme=Relative(workspace.Root,workspace.Dme());
                        temporary=Directory.CreateTempSubdirectory("dm-mcp-signature-");
                        var copy=temporary.FullName;
                        if(Inside(workspace.Root,copy)){report=Report("unsupported","Temporary directory inside workspace.");return true;}
                        var workerHash=await WorkerHash(executable,ct);
                        var sources=await Scan(workspace.Root,copy,ct);
                        var manifest=sources.ToDictionary(s=>s.file,Paths);
                        if(edits.Any(e=>!manifest.TryGetValue(e.file,out var source)||source.sha256!=e.sha256))
                        {report=Report("stale","Source hashes changed.");return true;}
                        var baseline=await Observe(workspace,executable,copy,dme,Str(procedure,"name"),Str(procedure,"symbolId"),
                            Int(procedure,"definitionIndex"),decl.file,decl.line,beforeColumns,names,ct);
                        foreach(var group in edits.GroupBy(e=>e.file,Paths))
                        {
                            var path=Path.Combine(copy,group.Key);
                            var bytes=await File.ReadAllBytesAsync(path,ct);
                            var result=RefactoringText.Apply(bytes,group.Select(e=>new RefactoringText.TextEdit(e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                            var expected=textPlan.GetProperty("files").EnumerateArray().Single(e=>Paths.Equals(Str(e,"file"),group.Key));
                            if(Hash(result)!=Str(expected,"afterSha256"))throw new InvalidOperationException("Staged output hash mismatch.");
                            await File.WriteAllBytesAsync(path,result,ct);
                        }
                        var modified=await Observe(workspace,executable,copy,dme,Str(procedure,"name"),Str(procedure,"symbolId"),
                            Int(procedure,"definitionIndex"),decl.file,decl.line,afterColumns.ToArray(),afterNames,ct);
                        var finalSources=await Scan(workspace.Root,null,ct);
                        if(workspace.CurrentRevision!=revision||!sources.SequenceEqual(finalSources)||
                            !Paths.Equals(dme,Relative(workspace.Root,workspace.Dme()))||workerHash!=await WorkerHash(executable,ct))
                        {report=Report("stale","Inputs changed during isolated validation.");return true;}
                        var covered=baseline.inputs.All(manifest.ContainsKey)&&modified.inputs.All(manifest.ContainsKey)&&
                            new HashSet<string>(baseline.inputs,Paths).SetEquals(modified.inputs);
                        var parameterChecks=baseline.parameters.Select(p=>{
                            var next=modified.parameters.Single(n=>n.name==p.name);
                            var projected=p.references.Select(r=>r with {point=Project(r.point,edits)}).ToHashSet();
                            return new {p.name,beforeReferences=p.references.Length,afterReferences=next.references.Length,
                                matches=projected.SetEquals(next.references)};
                        }).ToArray();
                        var projectedCalls=baseline.calls.Select(c=>c with {point=Project(c.point,edits)}).ToArray();
                        var callMatches=projectedCalls.Select(c=>(c.caller,c.point,c.count,c.resolution)).ToHashSet()
                            .SetEquals(modified.calls.Select(c=>(c.caller,c.point,c.count,c.resolution)));
                        var literalMappingMatches=projectedCalls.Length==modified.calls.Length&&projectedCalls.ToHashSet().SetEquals(modified.calls);
                        var consistent=covered&&callMatches&&literalMappingMatches&&parameterChecks.All(p=>p.matches);
                        report=new {status=consistent?"observed_signature_consistent":"signature_mismatch_observed",complete=false,workspaceWritesPerformed=false,
                            inputFingerprint=Fingerprint(sources,dme,executable,workerHash),inputsCovered=covered,callInventoryMatches=callMatches,literalParameterMappingMatches=literalMappingMatches,
                            baselineCalls=baseline.calls.Length,modifiedCalls=modified.calls.Length,parameterChecks,
                            coverage="Two bounded isolated native parses, matching parameter declaration locations, name reference sets, exact literal-call inventory and parsed numeric/null literal values associated with each parameter name. Staged output hashes checked. No runtime, full binding coverage, argument expansion, implicit callbacks or evaluation equivalence proof; no write authorization."};
                        return true;
                    },timeout.Token);
                    if(!accepted)report=Report("stale","Workspace revision changed.");
                }
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {report=Report("incomplete",e.Message);}
        catch(OperationCanceledException){report=Report("incomplete","Isolated signature probe timed out.");}
        finally
        {
            if(temporary is not null)
                try{temporary.Delete(true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        output["semantic"]=JsonSerializer.SerializeToElement(report??Report("incomplete","No report."));
        return JsonSerializer.Serialize(output);
    }
}
