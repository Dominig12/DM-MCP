using System.Text.Json;

// A bounded dry-run of internally verified physical candidates only.
// Never persist a partial migration as an applicable transaction.
internal static class TypeMoveTextPlan
{
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private sealed record Edit(string file,string sha256,int line,int startColumn,int endColumnExclusive,
        string expectedText,string newText,string symbolId);
    private sealed record FieldKey(string owner,string name,string path,string projectedPath,string declarationId);
    private const int PageSize=16,MaxPagesPerInventory=4;
    private sealed record Inventory(string kind,int totalObserved,int pageItems,int? nextOffset,bool scanLimited,int verified,int reviewOnly,
        int pagesInspected,bool pageBudgetReached,bool oversizedItem,int omittedByInventoryCap)
    {
        public int unvisitedObserved=>totalObserved-pageItems;
        public bool allObservedRowsInspected=>unvisitedObserved==0&&nextOffset is null&&!scanLimited&&!oversizedItem&&omittedByInventoryCap==0;
        public bool allObservedRowsVerified=>allObservedRowsInspected&&verified==pageItems&&reviewOnly==0;
    }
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
        var inheritanceRows=new List<JsonElement>();
        var deferredTypes=new List<(JsonElement row,int offset,int index,JsonElement range)>();
        var relativeCoverage=new List<object>();
        var verifiedFields=new Dictionary<FieldKey,Edit>();
        var coveredImplicit=new List<object>();
        var accountedByInventory=new Dictionary<string,int>(StringComparer.Ordinal);
        var sourceLoader=new RenamePreview(workspace);
        static FieldKey Key(JsonElement row,string identity)=>new(row.GetProperty("owner").GetString()!,
            row.GetProperty("name").GetString()!,row.GetProperty("referencedPath").GetString()!,
            row.GetProperty("projectedPath").GetString()!,identity);
        string RelativeFile(string file)=>Path.GetRelativePath(workspace.Root,workspace.FileInRoot(file,".dm")).Replace('\\','/');
        bool ValidRevision(JsonElement root)=>!root.TryGetProperty("error",out _)&&root.GetProperty("revision").GetInt64()==revision;
        try
        {
            foreach(var method in new[]{"type_move","type_move_expressions","type_move_dependencies","type_move_constants"})
            {
                bool probe=true;
                string pageName=method=="type_move"?"inventory":method=="type_move_dependencies"?"dependencies":"references";
                int offset=0,pages=0,items=0,verified=0,reviewOnly=0,total=-1,omitted=-1;
                int? next=0;
                bool scanLimited=false,oversized=false;
                while(next is not null&&pages<MaxPagesPerInventory)
                {
                    offset=next.Value;
                    var raw=await workspace.Graph(method,path,destinationPath,false,offset,PageSize,ct,expectedRevision:revision);
                    using(var initial=JsonDocument.Parse(raw))
                    {
                        if(!ValidRevision(initial.RootElement))return Reject("review_only","inventory_unavailable_or_stale");
                        if(method=="type_move"&&initial.RootElement.GetProperty("blockingConflicts").GetInt32()>0)
                            return Reject("conflicts_detected","destination_type_collision");
                    }
                    if(probe)raw=await TypeMoveSourceRanges.Enrich(workspace,raw,method=="type_move",ct,
                        typedDeclarations:method=="type_move_dependencies",constants:method=="type_move_constants");
                    using var doc=JsonDocument.Parse(raw);
                    var root=doc.RootElement;
                    if(!ValidRevision(root))return Reject("stale","source_range_inventory_changed");
                    var page=root.GetProperty(pageName);
                    int count=page.GetProperty("items").GetArrayLength();
                    int observed=page.GetProperty("totalObserved").GetInt32();
                    int omittedHere=page.GetProperty("omittedByInventoryCap").GetInt32();
                    if((total>=0&&total!=observed)||(omitted>=0&&omitted!=omittedHere)||
                        page.GetProperty("offset").GetInt32()!=offset||count>PageSize||
                        observed<0||omittedHere<0||omittedHere>observed||offset<0||
                        offset>observed-omittedHere||count>observed-omittedHere-offset)
                        return Reject("stale","inventory_pagination_changed");
                    total=observed;omitted=omittedHere;
                    pages++;items+=count;
                    if(method=="type_move")
                        foreach(var row in page.GetProperty("items").EnumerateArray())
                            if(row.GetProperty("kind").GetString()=="moved_type"&&
                                row.GetProperty("parentPreservation").GetProperty("required").GetBoolean())
                                inheritanceRows.Add(row.Clone());
                    scanLimited|=root.GetProperty("scanLimited").GetBoolean();
                    oversized|=page.GetProperty("oversizedItem").GetBoolean();
                    next=page.GetProperty("nextOffset").ValueKind==JsonValueKind.Number?page.GetProperty("nextOffset").GetInt32():null;
                    if(next is not null&&(count==0||next.Value!=offset+count||next.Value>=total-omitted))
                        return Reject("review_only","invalid_inventory_pagination");
                    if(next is null&&!oversized&&offset+count!=total-omitted)
                        return Reject("review_only","inventory_ended_before_retained_rows");
                    if(probe)
                    {
                        var ranges=root.GetProperty("sourceRanges");
                        int pageVerified=ranges.GetProperty("verified").GetInt32();
                        int pageReview=ranges.GetProperty("reviewOnly").GetInt32();
                        if(pageVerified<0||pageReview<0||pageVerified>count||pageReview!=count-pageVerified)
                            return Reject("review_only","invalid_source_range_counts");
                        var rangeItems=ranges.GetProperty("items");
                        if(rangeItems.GetArrayLength()!=count)
                            return Reject("review_only","missing_source_range_rows");
                        var seen=new HashSet<int>();
                        int verifiedRows=0;
                        foreach(var item in rangeItems.EnumerateArray())
                        {
                            int index=item.GetProperty("pageIndex").GetInt32();
                            if(index<0||index>=count||!seen.Add(index))
                                return Reject("review_only","invalid_source_range_index");
                            var range=item.GetProperty("range");
                            if(range.GetProperty("status").GetString()!="verified_source_candidate")
                            {
                                var row=page.GetProperty("items")[index];
                                if(method=="type_move"&&row.GetProperty("kind").GetString()=="moved_type"&&
                                    range.GetProperty("reason").GetString()=="unsupported_or_ambiguous_source_syntax")
                                {
                                    deferredTypes.Add((row.Clone(),offset,index,range.Clone()));
                                    continue;
                                }
                                if(method=="type_move_constants"&&row.GetProperty("kind").GetString()=="typed_null"&&
                                    row.GetProperty("targetResolved").GetBoolean()&&
                                    row.TryGetProperty("typedNullDeclarationSymbolId",out var nullId)&&nullId.ValueKind==JsonValueKind.String&&
                                    verifiedFields.TryGetValue(Key(row,nullId.GetString()!),out var fieldEdit))
                                {
                                    var point=row.GetProperty("location");
                                    var file=workspace.FileInRoot(point.GetProperty("file").GetString()!,".dm");
                                    var physical=sourceLoader.Load(file);
                                    var name=row.GetProperty("name").GetString();
                                    var declaration="var"+fieldEdit.expectedText+"/"+name;
                                    var owner=row.GetProperty("owner").GetString()!;
                                    var physicalLine=fieldEdit.line>=1&&fieldEdit.line<=physical.lines.Length?
                                        physical.lines[fieldEdit.line-1]:"";
                                    // A declaration with no initializer has no
                                    // second physical path to edit. Reject
                                    // comments, explicit values and macros.
                                    if(Paths.Equals(physical.file,fieldEdit.file)&&physical.sha256==fieldEdit.sha256&&
                                        point.GetProperty("line").GetInt32()==fieldEdit.line&&
                                        fieldEdit.line>=1&&fieldEdit.line<=physical.lines.Length&&
                                        (physicalLine.Trim()==declaration||
                                            (owner=="/"&&physicalLine.Trim()=="/"+declaration)||
                                            (owner!="/"&&physicalLine.TrimEnd()==owner+"/"+declaration)))
                                    {
                                        coveredImplicit.Add(new {inventory=method,pageOffset=offset,pageIndex=index,
                                            kind="typed_null",owner=row.GetProperty("owner").GetString(),name,
                                            declarationSymbolId=nullId.GetString(),file=fieldEdit.file,line=fieldEdit.line,
                                            referencedPath=fieldEdit.expectedText,projectedPath=fieldEdit.newText,
                                            status="covered_by_verified_declaration",additionalEditRequired=false});
                                        accountedByInventory[method]=accountedByInventory.GetValueOrDefault(method)+1;
                                        continue;
                                    }
                                }
                                review.Add(new {inventory=method,pageOffset=offset,pageIndex=index,
                                    reason=range.GetProperty("reason").GetString(),evidence=range.Clone()});
                                continue;
                            }
                            var first=range.Deserialize<Edit>()!;
                            candidates.Add(first);
                            var inventoryRow=page.GetProperty("items")[index];
                            if(method=="type_move_dependencies"&&inventoryRow.GetProperty("kind").GetString()=="field_type"&&
                                range.TryGetProperty("declarationSymbolId",out var fieldId)&&fieldId.ValueKind==JsonValueKind.String)
                            {
                                if(!verifiedFields.TryAdd(Key(inventoryRow,fieldId.GetString()!),first))
                                    return Reject("review_only","duplicate_verified_field_identity");
                            }
                            if(range.TryGetProperty("additionalRanges",out var extras))
                            {
                                if(extras.GetArrayLength()>15)return Reject("review_only","extra_source_range_capacity");
                                var previous=first;
                                foreach(var extra in extras.EnumerateArray())
                                {
                                    var edit=extra.Deserialize<Edit>()!;
                                    if(method!="type_move_constants"||!Paths.Equals(first.file,edit.file)||
                                        edit.line<previous.line||edit.line-first.line>=16||
                                        first.sha256!=edit.sha256||first.symbolId!=edit.symbolId||first.expectedText!=edit.expectedText||
                                        first.newText!=edit.newText||(edit.line==previous.line&&edit.startColumn<previous.endColumnExclusive))
                                        return Reject("review_only","invalid_additional_constant_range");
                                    candidates.Add(edit);
                                    previous=edit;
                                }
                            }
                            verifiedRows++;
                        }
                        if(verifiedRows!=pageVerified)
                            return Reject("review_only","source_range_status_count_mismatch");
                        verified+=pageVerified;
                        reviewOnly+=pageReview;
                    }
                    else reviewOnly+=count;
                    if(candidates.Count>RefactoringText.MaxEdits*2)
                        return Reject("review_only","candidate_capacity_exceeded");
                }
                if(!probe&&items>0)review.Add(new {inventory=method,reason="no_verified_physical_ranges",observed=total});
                if(next is not null||oversized||omitted>0||scanLimited)
                    review.Add(new {inventory=method,reason="incomplete_inventory_coverage",nextOffset=next,
                        oversizedItem=oversized,omittedByInventoryCap=omitted,scanLimited});
                inventories.Add(new(method,total,items,next,scanLimited,verified,reviewOnly,pages,
                    next is not null&&pages==MaxPagesPerInventory,oversized,omitted));
            }
            if(workspace.CurrentRevision!=revision)return Reject("stale","workspace_revision_changed");
            // Reopening evidence carries the SHA-256 of the bytes used
            // for the active annotation branch parse. Recheck it before
            // adding any exact standalone header to the dry run.
            var headerRaw=await workspace.Graph("type_move_headers",path,
                JsonSerializer.Serialize(new {destination=destinationPath,root=workspace.Root}),false,0,1,ct,expectedRevision:revision);
            using var headerDoc=JsonDocument.Parse(headerRaw);
            var headerEvidence=headerDoc.RootElement.Clone();
            if(workspace.CurrentRevision!=revision||headerEvidence.GetProperty("revision").GetInt64()!=revision)
                return Reject("stale","header_inventory_changed");
            int headerCandidates=0,memberCandidates=0,relativeHeaderCandidates=0;
            if(!headerEvidence.TryGetProperty("error",out _))
            {
                if(headerEvidence.GetProperty("status").GetString()!="bounded_header_evidence")
                    return Reject("review_only","unexpected_header_inventory");
                var loader=new RenamePreview(workspace);
                var rows=headerEvidence.GetProperty("items");
                if(rows.GetArrayLength()>128||rows.GetArrayLength()!=headerEvidence.GetProperty("retained").GetInt32())
                    return Reject("review_only","invalid_header_inventory_count");
                foreach(var row in rows.EnumerateArray())
                {
                    if(row.GetProperty("status").GetString()!="active_absolute_header")continue;
                    var oldPath=row.GetProperty("path").GetString()!;
                    var target=row.GetProperty("projectedPath").GetString()!;
                    var identity=row.GetProperty("symbolId").GetString()!;
                    if((oldPath!=path&&!oldPath.StartsWith(path+"/",StringComparison.Ordinal))||
                        target!=destinationPath+oldPath[path.Length..]||
                        identity!=JsonSerializer.Serialize(new object[]{1,"type",oldPath}))
                        return Reject("review_only","invalid_header_projection");
                    var point=row.GetProperty("location");
                    var source=loader.Load(workspace.FileInRoot(point.GetProperty("file").GetString()!,".dm"));
                    if(source.sha256!=row.GetProperty("sha256").GetString())
                        return Reject("stale","header_source_hash_changed");
                    int line=point.GetProperty("line").GetInt32(),column=point.GetProperty("column").GetInt32();
                    if(line<1||line>source.lines.Length)
                        return Reject("review_only","invalid_header_line");
                    var text=source.lines[line-1];
                    if(!text.All(char.IsAscii)||text.Trim()!=oldPath||
                        column!=text.IndexOf(oldPath,StringComparison.Ordinal)+1)
                        return Reject("review_only","header_text_mismatch");
                    candidates.Add(new(source.file,source.sha256,line,column,column+oldPath.Length,oldPath,target,identity));
                    headerCandidates++;
                }
                var members=headerEvidence.GetProperty("memberItems");
                var relatives=headerEvidence.GetProperty("relativeItems");
                if(members.GetArrayLength()+rows.GetArrayLength()+relatives.GetArrayLength()>128||
                    members.GetArrayLength()+headerEvidence.GetProperty("memberOmittedRows").GetInt32()!=headerEvidence.GetProperty("memberTotalObserved").GetInt32())
                    return Reject("review_only","invalid_member_inventory_count");
                foreach(var member in members.EnumerateArray())
                {
                    if(member.GetProperty("status").GetString()!="active_absolute_member")
                    {review.Add(new {inventory="type_move_headers",reason="absolute_member_unverified",member=member.Clone()});continue;}
                    var old=member.GetProperty("owner").GetString()!;
                    var target=member.GetProperty("projectedOwner").GetString()!;
                    var identity=member.GetProperty("symbolId").GetString()!;
                    if((old!=path&&!old.StartsWith(path+"/",StringComparison.Ordinal))||
                        target!=destinationPath+old[path.Length..]||
                        identity!=JsonSerializer.Serialize(new object[]{1,"type",old})||
                        member.GetProperty("memberSymbolId").ValueKind!=JsonValueKind.String)
                        return Reject("review_only","invalid_member_projection");
                    var point=member.GetProperty("location");
                    var physical=loader.Load(workspace.FileInRoot(point.GetProperty("file").GetString()!,".dm"));
                    int line=point.GetProperty("line").GetInt32();
                    if(physical.sha256!=member.GetProperty("sha256").GetString()||line<1||line>physical.lines.Length||
                        point.GetProperty("column").GetInt32()!=1)return Reject("stale","member_source_changed");
                    var text=physical.lines[line-1];
                    var suffix=text.StartsWith(old,StringComparison.Ordinal)?text[old.Length..]:"";
                    if(!text.All(char.IsAscii)||!(suffix.StartsWith("/proc/",StringComparison.Ordinal)||
                        suffix.StartsWith("/verb/",StringComparison.Ordinal)||suffix.StartsWith("/var/",StringComparison.Ordinal)))
                        return Reject("review_only","member_text_mismatch");
                    candidates.Add(new(physical.file,physical.sha256,line,1,old.Length+1,old,target,identity));
                    memberCandidates++;
                }
                if(headerEvidence.GetProperty("memberOmittedRows").GetInt32()!=0)review.Add(new {inventory="type_move_headers",reason="absolute_member_inventory_truncated"});
                if(relatives.GetArrayLength()+headerEvidence.GetProperty("relativeOmittedRows").GetInt32()!=headerEvidence.GetProperty("relativeTotalObserved").GetInt32())
                    return Reject("review_only","invalid_relative_header_inventory_count");
                var verifiedRelativeParents=new Dictionary<(string file,int line),(string path,string prefix,int anchorLine,string anchorPath,int? relativeRootLine)>();
                var lexicalParent=path[..path.LastIndexOf('/')];
                var destinationParent=destinationPath[..destinationPath.LastIndexOf('/')];
                foreach(var relative in relatives.EnumerateArray())
                {
                    var relativeStatus=relative.GetProperty("status").GetString();
                    bool direct=relativeStatus=="active_relative_header";
                    bool followsRelative=relativeStatus=="covered_by_relative_ancestor";
                    if(!direct&&!followsRelative&&relativeStatus!="covered_by_absolute_ancestor")
                    {review.Add(new {inventory="type_move_headers",reason="relative_header_unverified",relative=relative.Clone()});continue;}
                    var old=relative.GetProperty("path").GetString()!;
                    var target=relative.GetProperty("projectedPath").GetString()!;
                    var anchor=relative.GetProperty("anchorPath").GetString()!;
                    var point=relative.GetProperty("location");
                    var physical=loader.Load(workspace.FileInRoot(point.GetProperty("file").GetString()!,".dm"));
                    int line=point.GetProperty("line").GetInt32(),column=point.GetProperty("column").GetInt32();
                    int anchorLine=relative.GetProperty("anchorLine").GetInt32(),parentLine=relative.GetProperty("parentLine").GetInt32();
                    var spelling=relative.GetProperty("spelling").GetString()!;
                    bool contextAnchor=direct||followsRelative;
                    if((old!=path&&!old.StartsWith(path+"/",StringComparison.Ordinal))||
                        (!direct&&old==path)||
                        (contextAnchor?(lexicalParent.Length==0||lexicalParent!=destinationParent||anchor!=lexicalParent):
                            !(anchor==path||anchor.StartsWith(path+"/",StringComparison.Ordinal)))||
                        !old.StartsWith(anchor+"/",StringComparison.Ordinal)||target!=destinationPath+old[path.Length..]||
                        relative.GetProperty("symbolId").GetString()!=JsonSerializer.Serialize(new object[]{1,"type",old})||
                        physical.sha256!=relative.GetProperty("sha256").GetString()||line<1||line>physical.lines.Length||
                        anchorLine<1||anchorLine>parentLine||parentLine>=line||column<=1||
                        physical.lines[line-1].Trim()!=spelling||physical.lines[line-1].IndexOf(spelling,StringComparison.Ordinal)+1!=column||
                        (contextAnchor?physical.lines[anchorLine-1].TrimEnd()!=anchor:
                        !candidates.Any(e=>Paths.Equals(e.file,physical.file)&&e.sha256==physical.sha256&&e.line==anchorLine&&
                            e.startColumn==1&&e.expectedText==anchor&&e.newText==destinationPath+anchor[path.Length..])))
                        return Reject("review_only","relative_header_anchor_mismatch");
                    var prefix=physical.lines[line-1][..(column-1)];
                    if(!(prefix.All(c=>c==' ')||prefix.All(c=>c=='\t')))
                        return Reject("review_only","relative_header_mixed_indent");
                    string parentPath,parentPrefix;
                    int? relativeRootLine=null;
                    if(parentLine==anchorLine){parentPath=anchor;parentPrefix="";}
                    else
                    {
                        if(!verifiedRelativeParents.TryGetValue((physical.file,parentLine),out var parent)||
                            parent.anchorLine!=anchorLine||parent.anchorPath!=anchor)
                            return Reject("review_only","relative_header_parent_unverified");
                        parentPath=parent.path;parentPrefix=parent.prefix;relativeRootLine=parent.relativeRootLine;
                    }
                    if(prefix.Length<=parentPrefix.Length||!prefix.StartsWith(parentPrefix,StringComparison.Ordinal)||
                        old!=parentPath+"/"+spelling)
                        return Reject("review_only","relative_header_parent_mismatch");
                    if(direct)
                    {
                        var replacement=relative.GetProperty("replacementSpelling").GetString();
                        if(old!=path||parentLine!=anchorLine||relativeRootLine is not null||
                            spelling!=path[(path.LastIndexOf('/')+1)..]||
                            replacement!=destinationPath[(destinationPath.LastIndexOf('/')+1)..]||spelling==replacement)
                            return Reject("review_only","relative_root_projection_mismatch");
                        candidates.Add(new(physical.file,physical.sha256,line,column,column+spelling.Length,spelling,replacement!,
                            relative.GetProperty("symbolId").GetString()!));
                        relativeHeaderCandidates++;relativeRootLine=line;
                    }
                    else
                    {
                        if(followsRelative!=(relativeRootLine is not null))return Reject("review_only","relative_root_anchor_missing");
                        relativeCoverage.Add(new {file=physical.file,line,path=old,projectedPath=target,anchorLine,anchorPath=anchor,
                            relativeRootLine,status=relativeStatus,additionalEditRequired=false});
                    }
                    if(!verifiedRelativeParents.TryAdd((physical.file,line),(old,prefix,anchorLine,anchor,relativeRootLine)))
                        return Reject("review_only","duplicate_relative_header");
                    if(relative.GetProperty("primaryDeclaration").GetBoolean())
                    {
                        var matching=deferredTypes.Where(d=>d.row.GetProperty("path").GetString()==old&&
                            d.row.GetProperty("location").GetProperty("line").GetInt32()==line&&
                            Paths.Equals(RelativeFile(d.row.GetProperty("location").GetProperty("file").GetString()!),physical.file)).ToArray();
                        if(matching.Length==1)
                        {
                            deferredTypes.Remove(matching[0]);
                            accountedByInventory["type_move"]=accountedByInventory.GetValueOrDefault("type_move")+1;
                        }
                    }
                }
                if(headerEvidence.GetProperty("relativeOmittedRows").GetInt32()!=0)review.Add(new {inventory="type_move_headers",reason="relative_header_inventory_truncated"});
            }
            else review.Add(new {inventory="type_move_headers",reason="header_inventory_unavailable"});
            foreach(var pending in deferredTypes)review.Add(new {inventory="type_move",pageOffset=pending.offset,pageIndex=pending.index,
                reason=pending.range.GetProperty("reason").GetString(),evidence=pending.range});
            // Parent preservation is an explicit review proposal, not
            // a single-line text edit. It is not passed to the shared
            // text engine or the isolated trial at this stage.
            var inheritanceReview=new List<object>();
            foreach(var row in inheritanceRows)
            {
                var oldPath=row.GetProperty("path").GetString();
                var preservation=row.GetProperty("parentPreservation");
                var headers=headerEvidence.TryGetProperty("items",out var headerItems)?
                    headerItems.EnumerateArray().Where(h=>h.GetProperty("path").GetString()==oldPath&&
                        h.GetProperty("status").GetString()=="active_absolute_header").ToArray():Array.Empty<JsonElement>();
                var primary=headers.Where(h=>h.GetProperty("primaryDeclaration").GetBoolean()).ToArray();
                var proposal=preservation.GetProperty("proposedAssignment").GetString();
                inheritanceReview.Add(new {path=oldPath,targetPath=row.GetProperty("targetPath").GetString(),
                    actualParent=row.GetProperty("actualParent").GetString(),
                    projectedPreservedParent=row.GetProperty("projectedPreservedParent").GetString(),
                    newLexicalParent=row.GetProperty("newLexicalParent").GetString(),
                    status=preservation.GetProperty("status").GetString(),origin=preservation.GetProperty("origin").GetString(),
                    ownExpressionLocation=preservation.GetProperty("ownExpressionLocation").Clone(),
                    proposedAssignment=proposal,
                    observedActiveHeaders=headers.Length,
                    anchor=proposal is not null&&primary.Length==1?primary[0].GetProperty("location").Clone():(JsonElement?)null,
                    anchorSha256=proposal is not null&&primary.Length==1?primary[0].GetProperty("sha256").GetString():null,
                    staged=false,automaticEdit=false});
            }
            if(candidates.Count==0)return Reject("review_only","no_verified_source_candidates");
            if(candidates.Count>RefactoringText.MaxEdits*2)
                return Reject("review_only","candidate_capacity_exceeded");
            // Refuse the edit set before staging any bytes. The cap applies
            // to unique edits rather than repeated observations.
            if(candidates.Distinct().Count()>RefactoringText.MaxEdits)
                return Reject("review_only","edit_capacity_exceeded");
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
                files,inventories,headerEvidence,headerCandidates,memberCandidates,relativeHeaderCandidates,inheritanceReview,reviewSites=review,duplicateObservations=candidates.Count-edits.Count,
                allObservedRowsInspected=inventories.All(i=>i.allObservedRowsInspected),
                allObservedRowsVerified=inventories.All(i=>i.allObservedRowsVerified),
                coveredImplicitDependencies=coveredImplicit,coveredRelativeHeaders=relativeCoverage,
                allObservedRowsAccountedFor=inventories.All(i=>i.allObservedRowsInspected&&
                    i.verified+accountedByInventory.GetValueOrDefault(i.kind)==i.pageItems)&&review.Count==0,
                mapsInspected=false,preprocessorOriginsVerified=false,allDeclarationReopeningsVerified=false,
                complete=false,writesPerformed=false,safeToApply=false,
                coverage="Up to four pages of sixteen rows per declaration, procedure expression, typed declaration and folded initializer inventory. Stages verified physical DM ranges, including simple typed fields, bare parameters, standalone typed locals, explicit return type suffixes and literal parent_type references. Reports unvisited pages and oversized or omitted evidence. Adds exact standalone active absolute headers, including observed reopenings, after SHA-256 and projection checks, and literal field initializer type paths in simple positional nested lists, retaining repeated physical occurrences. No implicit parent-preserving insertion, map edits, macro origin proof, complete declaration coverage or semantic validation. No plan ID or apply endpoint."});
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(OperationCanceledException){return Reject("review_only","text_plan_timeout");}
        catch(Exception e) when(e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {return Reject("review_only",e.Message);}
    }
}
