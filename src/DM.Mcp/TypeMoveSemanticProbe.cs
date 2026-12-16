using System.Text.Json;
using static SemanticSourceSnapshot;

// Diagnostic-only trial of the partial text candidate set. Even identical
// structural projections never authorize a source write.
internal static class TypeMoveSemanticProbe
{
    private sealed record Edit(string file,string sha256,int line,int startColumn,int endColumnExclusive,string expectedText,string newText);
    private sealed record Shape(string path,string? parent,string fields,string procedures,string fieldTypes,string procedureSignatures,string procedureParentTargets,
        string effectiveFields,string effectiveProcedures,string bodyBindings,string constantPaths);
    private sealed record Observation(string[] inputs,Shape[] types,int parseErrors,
        int constantPathFields=0,int literalConstantPathFields=0,int unavailableInitializerFields=0);
    internal sealed record ParentInsertion(string file,string sha256,int line,string targetPath,string assignment);
    // Only insert after an exact top-level header with an immediate
    // indented body line. Reuse that indentation and the physical EOL.
    // Shared deterministic staging; authorization is separate.
    internal static byte[] InsertParent(byte[] bytes,ParentInsertion insertion)
    {
        if(bytes.Length>RefactoringText.MaxBytes)throw new IOException("Parent trial source exceeds limit.");
        var utf8=new System.Text.UTF8Encoding(false,true);
        var text=utf8.GetString(bytes);
        int start=0;
        for(int i=1;i<insertion.line;i++)
        {
            int next=text.IndexOf('\n',start);
            if(next<0)throw new InvalidOperationException("Parent trial header missing.");
            start=next+1;
        }
        int end=text.IndexOf('\n',start);
        if(end<0)throw new InvalidOperationException("Parent trial header has no body.");
        var header=text[start..end];
        var eol=header.EndsWith('\r')?"\r\n":"\n";
        if(header.TrimEnd('\r')!=insertion.targetPath)
            throw new InvalidOperationException("Parent trial target header differs.");
        int bodyStart=end+1;
        int bodyEnd=text.IndexOf('\n',bodyStart);
        if(bodyEnd<0)bodyEnd=text.Length;
        var body=text[bodyStart..bodyEnd].TrimEnd('\r');
        int indent=body.TakeWhile(c=>c is ' ' or '\t').Count();
        if(indent is <1 or >32||indent>=body.Length||!body.All(char.IsAscii)||
            body[..indent].Distinct().Count()!=1||
            !(char.IsAsciiLetter(body[indent])||body[indent]=='_'))
            throw new InvalidOperationException("Parent trial requires an immediate simple indented body.");
        if(!insertion.assignment.StartsWith("parent_type = /",StringComparison.Ordinal)||
            insertion.assignment.Length>1100||!insertion.assignment.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '/' or ' ' or '='))
            throw new InvalidOperationException("Invalid parent trial assignment.");
        var result=utf8.GetBytes(text.Insert(bodyStart,body[..indent]+insertion.assignment+eol));
        if(result.Length>RefactoringText.MaxBytes)throw new IOException("Parent trial output exceeds limit.");
        return result;
    }
    private static async Task<Observation> Observe(Workspace workspace,string executable,string copy,string dme,CancellationToken ct,string? source=null,string? destination=null)
    {
        var psi=workspace.StartInfo(executable,[Path.Combine(copy,dme)]);
        psi.WorkingDirectory=copy;
        using var graph=new GraphSession(psi);
        await graph.Initialize(ct);
        var errors=graph.Initialization.GetProperty("parseErrors").GetInt32();
        if(graph.Initialization.GetProperty("fatalParse").GetBoolean()||errors!=0)
            return new([],[],Math.Max(1,errors));
        async Task<JsonElement> Query(object args)
        {
            var answer=await graph.Query(args,ct);
            if(!answer.TryGetProperty("result",out var result))
                throw new InvalidOperationException(answer.TryGetProperty("error",out var e)?e.GetString():"Native type shape query failed.");
            return result;
        }
        var env=await Query(new {method="semantic_environment",compact=true});
        if(env.GetProperty("unresolvedObservedFiles").GetInt32()!=0)
            throw new InvalidOperationException("Unresolved parser inputs.");
        var inputs=env.GetProperty("observedFiles").EnumerateArray().Select(e=>{
            var path=e.GetString()!;
            if(!Path.IsPathFullyQualified(path)||!Inside(copy,path))
                throw new InvalidOperationException("External parser input.");
            return Relative(copy,path);
        }).Distinct(Paths).OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        if(inputs.Length==0)throw new InvalidOperationException("No observed parser inputs.");
        var inventory=await Query(new {method="type_move_shape",source,destination});
        var types=inventory.GetProperty("types").EnumerateArray().Select(t=>new Shape(
            t.GetProperty("path").GetString()!,t.GetProperty("parent").GetString(),
            t.GetProperty("fields").GetRawText(),t.GetProperty("procedures").GetRawText(),
            t.GetProperty("fieldTypes").GetRawText(),t.GetProperty("procedureSignatures").GetRawText(),
            t.GetProperty("procedureParentTargets").GetRawText(),t.GetProperty("effectiveFields").GetRawText(),
            t.GetProperty("effectiveProcedures").GetRawText(),t.GetProperty("bodyBindings").GetRawText(),
            t.GetProperty("constantPaths").GetRawText())).ToArray();
        if(types.Length==0||types.Length>8192||types.Select(t=>t.path).Distinct(StringComparer.Ordinal).Count()!=types.Length)
            throw new InvalidOperationException("Invalid bounded type shape inventory.");
        return new(inputs,types,inventory.GetProperty("parseErrors").GetInt32(),
            inventory.GetProperty("constantPathFields").GetInt32(),inventory.GetProperty("literalConstantPathFields").GetInt32(),
            inventory.GetProperty("unavailableInitializerFields").GetInt32());
    }

    // Detailed ordinal comparison is kept separate from procedure-group
    // equality. Missing and extra candidate sites are explicit, not
    // silently paired by name or by shifted source coordinates.
    private static void CompareBodySites(string typePath,string before,string after,
        List<object> callChanges,List<object> fieldChanges,ref int callCount,ref int fieldCount)
    {
        if(before==after)return;
        using var baselineDoc=JsonDocument.Parse(before);
        using var modifiedDoc=JsonDocument.Parse(after);
        static Dictionary<(string name,string index),JsonElement> Definitions(JsonElement type)
        {
            var definitions=new Dictionary<(string name,string index),JsonElement>();
            foreach(var procedure in type.EnumerateObject())
                foreach(var definition in procedure.Value.EnumerateObject())
                    definitions.Add((procedure.Name,definition.Name),definition.Value);
            return definitions;
        }
        static JsonElement[] Sites(JsonElement definition,string kind)=>
            definition.ValueKind==JsonValueKind.Object?definition.GetProperty(kind).EnumerateArray().ToArray():[];
        static void CompareSequence(string path,(string name,string index) definition,
            JsonElement[] expected,JsonElement[] actual,List<object> rows,ref int count)
        {
            for(int ordinal=0;ordinal<Math.Max(expected.Length,actual.Length);ordinal++)
            {
                JsonElement? oldSite=ordinal<expected.Length?expected[ordinal]:null;
                JsonElement? newSite=ordinal<actual.Length?actual[ordinal]:null;
                if(oldSite?.GetRawText()==newSite?.GetRawText())continue;
                count++;
                if(rows.Count<32)rows.Add(new {path,procedure=definition.name,definitionIndex=definition.index,ordinal,
                    change=oldSite is null?"added":newSite is null?"removed":"changed_candidate",
                    expected=oldSite?.Clone(),actual=newSite?.Clone()});
            }
        }
        var baseline=Definitions(baselineDoc.RootElement);
        var modified=Definitions(modifiedDoc.RootElement);
        foreach(var definition in baseline.Keys.Union(modified.Keys).OrderBy(k=>k.name,StringComparer.Ordinal).ThenBy(k=>k.index,StringComparer.Ordinal))
        {
            baseline.TryGetValue(definition,out var left);
            modified.TryGetValue(definition,out var right);
            CompareSequence(typePath,definition,Sites(left,"calls"),Sites(right,"calls"),callChanges,ref callCount);
            CompareSequence(typePath,definition,Sites(left,"fields"),Sites(right,"fields"),fieldChanges,ref fieldCount);
        }
    }

    internal static async Task<string> Enrich(Workspace workspace,string preview,CancellationToken token)
    {
        using var doc=JsonDocument.Parse(preview);
        var root=doc.RootElement;
        if(root.GetProperty("status").GetString()!="partial_text_candidates")return preview;
        var revision=root.GetProperty("revision").GetInt64();
        var source=root.GetProperty("sourcePath").GetString()!;
        var destination=root.GetProperty("destinationPath").GetString()!;
        bool InSubtree(string path)=>path==source||path.StartsWith(source+"/",StringComparison.Ordinal);
        string Project(string path)=>InSubtree(path)?destination+path[source.Length..]:path;
        object Report(string status,string reason)=>new {status,reason,complete=false,safeToApply=false,workspaceWritesPerformed=false};
        object? report=null;
        DirectoryInfo? temporary=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var edits=root.GetProperty("edits").Deserialize<Edit[]>()!;
            var accepted=await workspace.WithRefactorWriteGate(revision,async ct=>{
                var executable=workspace.Tool("dm-mcp-tree","DM_MCP_TREE");
                if(!Path.IsPathFullyQualified(executable)||!File.Exists(executable))
                {report=Report("incomplete","Absolute native worker path required.");return true;}
                var dme=Relative(workspace.Root,workspace.Dme());
                temporary=Directory.CreateTempSubdirectory("dm-mcp-type-move-");
                var copy=temporary.FullName;
                if(Inside(workspace.Root,copy)){report=Report("incomplete","Temporary directory inside workspace.");return true;}
                var workerHash=await WorkerHash(executable,ct);
                var sources=await Scan(workspace.Root,copy,ct);
                var manifest=sources.ToDictionary(s=>s.file,Paths);
                if(edits.Any(e=>!manifest.TryGetValue(e.file,out var s)||s.sha256!=e.sha256))
                {report=Report("stale","Candidate source hashes changed.");return true;}
                var baseline=await Observe(workspace,executable,copy,dme,ct,source,destination);
                if(baseline.parseErrors!=0){report=Report("incomplete","Baseline parse diagnostics prevent comparison.");return true;}
                if(!baseline.types.Any(t=>t.path==source)||baseline.types.Any(t=>t.path==destination))
                {report=Report("stale","Baseline source or destination identity differs.");return true;}
                foreach(var group in edits.GroupBy(e=>e.file,Paths))
                {
                    var path=Path.Combine(copy,group.Key);
                    var bytes=await File.ReadAllBytesAsync(path,ct);
                    if(Hash(bytes)!=group.First().sha256)throw new InvalidOperationException("Copied source hash mismatch.");
                    var result=RefactoringText.Apply(bytes,group.Select(e=>new RefactoringText.TextEdit(
                        e.line,e.startColumn,e.endColumnExclusive,e.expectedText,e.newText)));
                    var expected=root.GetProperty("files").EnumerateArray().Single(e=>Paths.Equals(e.GetProperty("file").GetString(),group.Key));
                    if(Hash(result)!=expected.GetProperty("afterSha256").GetString())
                        throw new InvalidOperationException("Staged output hash mismatch.");
                    await File.WriteAllBytesAsync(path,result,ct);
                }
                TypeMoveProjectPlan.JointMapObservation? jointMaps=null;
                string? jointMapError=null;
                if(root.TryGetProperty("projectPlan",out var project))
                {
                    if(project.GetProperty("status").GetString()!="bounded_project_candidates")
                        jointMapError="Project map inventory is incomplete.";
                    else
                    {
                        // Do not continue a DM-only trial in a partially
                        // transformed map copy if joint staging fails.
                        jointMaps=await TypeMoveProjectPlan.StageInCopy(workspace,copy,sources,project,source,destination,ct);
                    }
                }
                var pathOnly=await Observe(workspace,executable,copy,dme,ct);
                // Keep the ordinary path-only trial as evidence. Run a
                // second trial only for independently anchored proposals.
                var insertions=new List<ParentInsertion>();
                var skippedParents=new List<object>();
                var preservationFiles=new List<object>();
                Observation? preserved=null;
                string? preservationError=null;
                if(root.TryGetProperty("inheritanceReview",out var proposals))
                {
                    foreach(var proposal in proposals.EnumerateArray())
                    {
                        var oldPath=proposal.GetProperty("path").GetString()!;
                        var target=proposal.GetProperty("targetPath").GetString()!;
                        var assignment=proposal.GetProperty("proposedAssignment").GetString();
                        var anchor=proposal.GetProperty("anchor");
                        if(assignment is null||anchor.ValueKind!=JsonValueKind.Object||
                            proposal.GetProperty("observedActiveHeaders").GetInt32()!=1||
                            proposal.GetProperty("origin").GetString()!="no_own_parent_value_observed"||
                            anchor.GetProperty("column").GetInt32()!=1||!InSubtree(oldPath)||Project(oldPath)!=target)
                        {skippedParents.Add(new {path=oldPath,reason="no_unique_supported_parent_anchor"});continue;}
                        var file=Relative(workspace.Root,workspace.FileInRoot(anchor.GetProperty("file").GetString()!,".dm"));
                        var hash=proposal.GetProperty("anchorSha256").GetString()!;
                        var line=anchor.GetProperty("line").GetInt32();
                        if(!manifest.TryGetValue(file,out var original)||original.sha256!=hash||
                            !edits.Any(e=>Paths.Equals(e.file,file)&&e.line==line&&e.startColumn==1&&e.expectedText==oldPath&&e.newText==target))
                        {skippedParents.Add(new {path=oldPath,reason="parent_anchor_not_staged"});continue;}
                        insertions.Add(new(file,hash,line,target,assignment));
                    }
                }
                if(insertions.Count>0)
                {
                    try
                    {
                        if(insertions.Count>16)throw new InvalidOperationException("Parent trial insertion limit exceeded.");
                        foreach(var group in insertions.GroupBy(e=>e.file,Paths))
                        {
                            var file=Path.Combine(copy,group.Key);
                            var bytes=await File.ReadAllBytesAsync(file,ct);
                            var pathOnlyHash=Hash(bytes);
                            var expected=root.GetProperty("files").EnumerateArray().Single(e=>Paths.Equals(e.GetProperty("file").GetString(),group.Key));
                            if(pathOnlyHash!=expected.GetProperty("afterSha256").GetString())
                                throw new InvalidOperationException("Parent trial path-only source hash mismatch.");
                            int beforeBytes=bytes.Length;
                            if(group.Select(e=>e.line).Distinct().Count()!=group.Count())
                                throw new InvalidOperationException("Duplicate parent trial anchor.");
                            foreach(var insertion in group.OrderByDescending(e=>e.line))
                                bytes=InsertParent(bytes,insertion);
                            await File.WriteAllBytesAsync(file,bytes,ct);
                            preservationFiles.Add(new {file=group.Key,pathOnlySha256=pathOnlyHash,
                                afterSha256=Hash(bytes),beforeBytes,afterBytes=bytes.Length,insertions=group.Count()});
                        }
                        preserved=await Observe(workspace,executable,copy,dme,ct);
                    }
                    catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException)
                    {preservationError=e.Message;}
                }
                var finalSources=await Scan(workspace.Root,null,ct);
                if(workspace.CurrentRevision!=revision||!sources.SequenceEqual(finalSources)||
                    !Paths.Equals(dme,Relative(workspace.Root,workspace.Dme()))||workerHash!=await WorkerHash(executable,ct))
                {report=Report("stale","Semantic inputs changed during trial.");return true;}
                object CompareShapes(Observation modified,bool parentPreserved=false)
                {
                if(modified.parseErrors!=0)
                    return new {status="modified_parse_errors",parseErrors=modified.parseErrors,complete=false,safeToApply=false,workspaceWritesPerformed=false};
                var covered=baseline.inputs.All(manifest.ContainsKey)&&modified.inputs.All(manifest.ContainsKey)&&
                    new HashSet<string>(baseline.inputs,Paths).SetEquals(modified.inputs);
                var expectedTypes=baseline.types.Select(t=>t with {path=Project(t.path),parent=t.parent is null?null:Project(t.parent)})
                    .ToDictionary(t=>t.path,StringComparer.Ordinal);
                var actualTypes=modified.types.ToDictionary(t=>t.path,StringComparer.Ordinal);
                var insertedTargets=parentPreserved?insertions.Select(i=>i.targetPath).ToHashSet(StringComparer.Ordinal):new HashSet<string>(StringComparer.Ordinal);
                var parentControlChanges=new List<object>();int parentControlCount=0;
                // Only the specific compiler control field introduced by
                // an anchored insertion is normalized. Parent edges,
                // all ordinary fields and body bindings still compare.
                static Dictionary<string,JsonElement> Properties(string raw)=>
                    JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(raw)!;
                bool InsertedAncestor(string type,string owner)
                {
                    if(!insertedTargets.Contains(owner))return false;
                    var seen=new HashSet<string>(StringComparer.Ordinal);
                    string? current=type;
                    while(current is not null&&seen.Add(current)&&actualTypes.TryGetValue(current,out var entry))
                    {
                        if(current==owner)return true;
                        current=entry.parent;
                    }
                    return false;
                }
                var missing=expectedTypes.Keys.Except(actualTypes.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var unexpected=actualTypes.Keys.Except(expectedTypes.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var parents=new List<object>();var memberChanges=new List<object>();int parentCount=0,memberCount=0;
                var fieldTypeChanges=new List<object>();var signatureChanges=new List<object>();var parentTargetChanges=new List<object>();
                int fieldTypeCount=0,signatureCount=0,parentTargetCount=0;
                var effectiveFieldChanges=new List<object>();var effectiveProcedureChanges=new List<object>();
                int effectiveFieldCount=0,effectiveProcedureCount=0;
                var bodyBindingChanges=new List<object>();int bodyBindingCount=0;
                var bodyCallChanges=new List<object>();var bodyFieldChanges=new List<object>();
                int bodyCallCount=0,bodyFieldCount=0;
                var constantPathChanges=new List<object>();int constantPathCount=0;
                // Compare exact per-member JSON from the deterministic
                // native maps; retain bounded names, not the full metadata.
                static string[] Changed(string before,string after)
                {
                    using var a=JsonDocument.Parse(before);using var b=JsonDocument.Parse(after);
                    var left=a.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetRawText(),StringComparer.Ordinal);
                    var right=b.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetRawText(),StringComparer.Ordinal);
                    return left.Keys.Union(right.Keys,StringComparer.Ordinal).Where(k=>
                        !left.TryGetValue(k,out var l)||!right.TryGetValue(k,out var r)||l!=r).Order(StringComparer.Ordinal).ToArray();
                }
                static void Compare(string path,string before,string after,List<object> rows,ref int count)
                {
                    if(before==after)return;
                    var changed=Changed(before,after);
                    count+=changed.Length;
                    if(changed.Length>0&&rows.Count<50)rows.Add(new {path,changedMembers=changed.Take(32),total=changed.Length});
                }
                foreach(var pair in expectedTypes.OrderBy(p=>p.Key,StringComparer.Ordinal))
                {
                    if(!actualTypes.TryGetValue(pair.Key,out var actual))continue;
                    var expected=pair.Value;
                    if(parentPreserved)
                    {
                        if(insertedTargets.Contains(pair.Key))
                        {
                            var oldFields=Properties(expected.fields);var newFields=Properties(actual.fields);
                            var oldTypes=Properties(expected.fieldTypes);var newTypes=Properties(actual.fieldTypes);
                            if(!oldFields.ContainsKey("parent_type")&&!oldTypes.ContainsKey("parent_type")&&
                                newFields.TryGetValue("parent_type",out var control)&&control.ValueKind==JsonValueKind.False&&
                                newTypes.TryGetValue("parent_type",out var controlType)&&controlType.ValueKind==JsonValueKind.Null)
                            {
                                newFields.Remove("parent_type");newTypes.Remove("parent_type");
                                expected=expected with {fields=JsonSerializer.Serialize(oldFields),fieldTypes=JsonSerializer.Serialize(oldTypes)};
                                actual=actual with {fields=JsonSerializer.Serialize(newFields),fieldTypes=JsonSerializer.Serialize(newTypes)};
                                parentControlCount++;
                                if(parentControlChanges.Count<32)parentControlChanges.Add(new {path=pair.Key,role="added_own_parent_control"});
                            }
                        }
                        var before=Properties(expected.effectiveFields);var after=Properties(actual.effectiveFields);
                        if(after.TryGetValue("parent_type",out var newControl)&&newControl.ValueKind==JsonValueKind.Object&&
                            newControl.TryGetProperty("valueOwner",out var ownerValue)&&ownerValue.ValueKind==JsonValueKind.String&&
                            InsertedAncestor(pair.Key,ownerValue.GetString()!)&&
                            newControl.TryGetProperty("declaration",out var newDeclaration))
                        {
                            bool had=before.TryGetValue("parent_type",out var oldControl);
                            if((!had&&newDeclaration.ValueKind==JsonValueKind.Null)||
                                (had&&oldControl.TryGetProperty("declaration",out var oldDeclaration)&&oldDeclaration.GetRawText()==newDeclaration.GetRawText()))
                            {
                                if(!had||oldControl.GetRawText()!=newControl.GetRawText())
                                {
                                    if(had)after["parent_type"]=oldControl;else after.Remove("parent_type");
                                    expected=expected with {effectiveFields=JsonSerializer.Serialize(before)};
                                    actual=actual with {effectiveFields=JsonSerializer.Serialize(after)};
                                    parentControlCount++;
                                    if(parentControlChanges.Count<32)parentControlChanges.Add(new {path=pair.Key,role="effective_parent_control",owner=ownerValue.GetString()});
                                }
                            }
                        }
                    }
                    if(expected.parent!=actual.parent)
                    {parentCount++;if(parents.Count<50)parents.Add(new {path=pair.Key,expectedParent=expected.parent,actualParent=actual.parent});}
                    if(expected.fields!=actual.fields||expected.procedures!=actual.procedures)
                    {memberCount++;if(memberChanges.Count<50)memberChanges.Add(new {path=pair.Key,fieldsChanged=expected.fields!=actual.fields,proceduresChanged=expected.procedures!=actual.procedures});}
                    Compare(pair.Key,expected.fieldTypes,actual.fieldTypes,fieldTypeChanges,ref fieldTypeCount);
                    Compare(pair.Key,expected.procedureSignatures,actual.procedureSignatures,signatureChanges,ref signatureCount);
                    Compare(pair.Key,expected.procedureParentTargets,actual.procedureParentTargets,parentTargetChanges,ref parentTargetCount);
                    Compare(pair.Key,expected.effectiveFields,actual.effectiveFields,effectiveFieldChanges,ref effectiveFieldCount);
                    Compare(pair.Key,expected.effectiveProcedures,actual.effectiveProcedures,effectiveProcedureChanges,ref effectiveProcedureCount);
                    Compare(pair.Key,expected.constantPaths,actual.constantPaths,constantPathChanges,ref constantPathCount);
                    Compare(pair.Key,expected.bodyBindings,actual.bodyBindings,bodyBindingChanges,ref bodyBindingCount);
                    CompareBodySites(pair.Key,expected.bodyBindings,actual.bodyBindings,
                        bodyCallChanges,bodyFieldChanges,ref bodyCallCount,ref bodyFieldCount);
                }
                var remainingOld=actualTypes.Keys.Where(InSubtree).Order(StringComparer.Ordinal).ToArray();
                bool consistent=covered&&missing.Length==0&&unexpected.Length==0&&parentCount==0&&memberCount==0&&remainingOld.Length==0&&
                    fieldTypeCount==0&&signatureCount==0&&parentTargetCount==0&&effectiveFieldCount==0&&effectiveProcedureCount==0&&bodyBindingCount==0&&constantPathCount==0;
                return new {status=consistent?"observed_type_shape_consistent":"type_shape_mismatch_observed",
                    inputsCovered=covered,baselineTypes=baseline.types.Length,modifiedTypes=modified.types.Length,
                    movedBaselineTypes=baseline.types.Count(t=>InSubtree(t.path)),
                    missingTypes=missing.Length,missingTypePaths=missing.Take(50),unexpectedTypes=unexpected.Length,unexpectedTypePaths=unexpected.Take(50),
                    remainingOldTypes=remainingOld.Length,remainingOldTypePaths=remainingOld.Take(50),
                    parentMismatches=parentCount,parentChanges=parents,parentControlChanges,parentControlChangeCount=parentControlCount,
                    memberInventoryMismatches=memberCount,memberChanges,
                    fieldTypeMismatches=fieldTypeCount,fieldTypeChanges,procedureSignatureMismatches=signatureCount,signatureChanges,
                    procedureParentTargetMismatches=parentTargetCount,parentTargetChanges,
                    effectiveFieldMismatches=effectiveFieldCount,effectiveFieldChanges,
                    effectiveProcedureMismatches=effectiveProcedureCount,effectiveProcedureChanges,
                    constantPathMismatches=constantPathCount,constantPathChanges,
                    constantCoverage=new {baselinePathFields=baseline.constantPathFields,modifiedPathFields=modified.constantPathFields,
                        baselineLiteralPathFields=baseline.literalConstantPathFields,modifiedLiteralPathFields=modified.literalConstantPathFields,
                        baselineUnavailableInitializers=baseline.unavailableInitializerFields,modifiedUnavailableInitializers=modified.unavailableInitializerFields},
                    bodyBindingMismatches=bodyBindingCount,bodyBindingChanges,
                    bodyCallMismatches=bodyCallCount,bodyCallChanges,bodyFieldMismatches=bodyFieldCount,bodyFieldChanges,
                    complete=false,safeToApply=false,workspaceWritesPerformed=false,
                    coverage="Bounded isolated whole-object-tree projection of paths, actual parent edges, own member inventories, declared field types/flags, procedure signatures (parameter names/types/flags, default/constraint presence, declared return type, body presence), varargs/visibility and parent procedure targets. Includes effective instance field value/declaration owners and declared types, and statically resolved procedure owners/definition indices (globals separately). Also compares bounded traversal-order static call and field binding candidates by procedure definition, including unresolved candidates and lexical-shadow evidence. Compares projected folded field path dependencies, with ordered key/value literal shapes when supported; parent_type is represented by parent edges. Does not prove source-site correspondence, exact local identity, default values, arbitrary scalar or computed field values, dynamic dispatch, maps, macros or runtime semantics. No write authorization."};
                }
                var pathOnlyComparison=JsonSerializer.SerializeToElement(CompareShapes(pathOnly));
                var details=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(pathOnlyComparison.GetRawText())!;
                details["inputFingerprint"]=JsonSerializer.SerializeToElement(Fingerprint(sources,dme,executable,workerHash));
                object JointComparison(Observation observation,JsonElement comparison,string variant)
                {
                    var known=observation.types.Select(t=>t.path).ToHashSet(StringComparer.Ordinal);
                    var unresolved=jointMaps!.targets.Where(p=>!known.Contains(p)).ToArray();
                    bool consistent=comparison.GetProperty("status").GetString()=="observed_type_shape_consistent"&&unresolved.Length==0;
                    return new {
                        status=consistent?"observed_joint_shape_consistent":"joint_shape_mismatch_observed",
                        performed=true,variant,mapFiles=jointMaps.maps,mapEdits=jointMaps.edits,workerSha256=jointMaps.workerSha256,
                        projectedTargets=jointMaps.targets.Length,unresolvedTargets=unresolved.Length,unresolvedPaths=unresolved.Take(50),
                        complete=false,safeToApply=false,workspaceWritesPerformed=false,
                        coverage="DM and combined map projection in the same isolated copy; every edited map target must exist in the modified native type tree. No proof for dynamic references or write authorization."};
                }
                if(jointMaps is not null)
                {
                    var resourceExecutable=workspace.Tool("dm-mcp-resources","DM_MCP_RESOURCES");
                    if(!Path.IsPathFullyQualified(resourceExecutable)||!File.Exists(resourceExecutable)||
                        jointMaps.workerSha256!=await WorkerHash(resourceExecutable,ct))
                    {report=Report("stale","Resource worker changed during joint trial.");return true;}
                    details["projectMaps"]=JsonSerializer.SerializeToElement(JointComparison(pathOnly,pathOnlyComparison,"path_only"));
                }
                else if(jointMapError is not null)
                    details["projectMaps"]=JsonSerializer.SerializeToElement(new {status="review_only",reason=jointMapError,performed=false,
                        complete=false,safeToApply=false,workspaceWritesPerformed=false});
                if(insertions.Count>0||skippedParents.Count>0)
                {
                    var preservedComparison=preserved is not null?JsonSerializer.SerializeToElement(CompareShapes(preserved,true)):(JsonElement?)null;
                    details["inheritanceTrial"]=JsonSerializer.SerializeToElement(new {
                        status=preserved is not null?"compared":preservationError is not null?"incomplete":"no_supported_insertions",
                        proposedInsertions=insertions,skipped=skippedParents,error=preservationError,
                        files=preservationFiles,
                        comparison=preservedComparison,
                        projectMaps=preserved is not null&&jointMaps is not null?JointComparison(preserved,preservedComparison!.Value,"parent_preserved"):null,
                        complete=false,safeToApply=false,workspaceWritesPerformed=false});
                }
                report=details;
                return true;
            },timeout.Token);
            if(!accepted)report=Report("stale","Workspace revision changed.");
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){report=Report("incomplete","Isolated type move trial timed out.");}
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {report=Report("incomplete",e.Message);}
        finally
        {
            if(temporary is not null)
                try{temporary.Delete(true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        var output=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(preview)!;
        output["semantic"]=JsonSerializer.SerializeToElement(report??Report("incomplete","No report."));
        if(output.TryGetValue("projectPlan",out var projectOutput)&&
            output["semantic"].TryGetProperty("projectMaps",out var joint))
        {
            var projectDetails=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(projectOutput.GetRawText())!;
            projectDetails["jointSemanticCheck"]=joint.GetProperty("performed").Clone();
            projectDetails["jointSemanticStatus"]=joint.GetProperty("status").Clone();
            output["projectPlan"]=JsonSerializer.SerializeToElement(projectDetails);
        }
        return JsonSerializer.Serialize(output);
    }
}
