// SPDX-License-Identifier: GPL-3.0-or-later
use super::loc;
use dreammaker as dm;
use dm::annotation::{Annotation,AnnotationTree};
use dm::objtree::{ObjectTree,TypeRef,ProcRef};
use dm::preprocessor::DefineHistory;
use dm::ast::{Ident,PathOp};
use serde_json::{Value,json};
use std::path::{Path,PathBuf};
use std::io::Read;
use sha2::{Digest,Sha256};
use std::collections::{BTreeMap,VecDeque};

struct FileAnnotations {
    file:dm::FileId,
    context:dm::Context,
    annotations:AnnotationTree,
    key:PathBuf,
    errors:usize,
    diagnostic_items:Vec<Value>,
    branch_includes:bool,
    source:Vec<u8>,
    line_starts:Vec<usize>,
}
// One result batch per semantic worker. No unbounded project-wide
// annotation or JSON cache; a new query replaces the previous batch.
struct ReferenceBatch {
    key:Value,
    rows:Vec<Value>,
    metadata:Value,
    bytes:usize,
}
impl ReferenceBatch{
    fn page(&self,offset:usize,limit:usize,hit:bool)->Value{
        let total=self.rows.len();
        let start=offset.min(total);
        let mut bytes=0;
        let items:Vec<_>=self.rows.iter().skip(start).take(limit).take_while(|v|{
            bytes+=v.to_string().len();bytes<=100_000
        }).cloned().collect();
        let next=start+items.len();
        let mut result=self.metadata.clone();
        result["total"]=json!(total);
        result["offset"]=json!(start);
        result["items"]=json!(items);
        result["nextOffset"]=json!(if next<total&&next>start{Some(next)}else{None});
        result["oversizedItem"]=json!(next==start&&start<total);
        result["referenceCache"]=json!({"hit":hit,"retained":self.bytes<=4*1024*1024,
            "serializedBytes":self.bytes,"maxSerializedBytes":4*1024*1024});
        result
    }
}
#[derive(Default)]
pub(super) struct PositionIndex {
    cached:Option<FileAnnotations>,
    reference_batch:Option<ReferenceBatch>,
    access_index:super::call_analysis::VariableAccessIndex,
    semantic_references:SemanticReferenceIndex,
    annotation_loads:u64,
    last_load_ms:f64,
    last_cache_hit:bool,
}
fn source_location(ctx:&dm::Context,l:dm::Location)->Value{
    if l.is_builtins()||l.file==dm::FileId::UNKNOWN{Value::Null}else{loc(ctx,l)}
}
fn owner(t:TypeRef<'_>)->&str{if t.is_root(){"/"}else{t.get().path.as_str()}}
fn parts_path(parts:&[Ident])->String{
    format!("/{}",parts.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"))
}
fn type_for<'a>(tree:&'a ObjectTree,parts:&[Ident])->Option<TypeRef<'a>>{
    tree.type_by_path(parts.iter())
}
fn proc_owner<'a>(tree:&'a ObjectTree,parts:&[Ident])->Option<(TypeRef<'a>,String)>{
    let (name,prefix)=parts.split_last()?;
    let end=prefix.iter().position(|p|matches!(p.as_str(),"proc"|"verb")).unwrap_or(prefix.len());
    Some((type_for(tree,&prefix[..end])?,name.to_string()))
}
pub(super) fn resolve_var<'a>(mut ty:TypeRef<'a>,name:&str)->Option<(TypeRef<'a>,dm::Location)>{
    for _ in 0..128{
        if let Some(v)=ty.get().vars.get(name){return Some((ty,v.value.location));}
        ty=ty.parent_type()?;
    }
    None
}
fn proc_value(ctx:&dm::Context,p:ProcRef,reason:&str)->Value{
    json!({"kind":"proc","name":p.name(),"owner":owner(p.ty()),"definitionIndex":p.index(),
        "location":source_location(ctx,p.get().location),"resolution":reason})
}
fn var_value(ctx:&dm::Context,ty:TypeRef,name:&str,l:dm::Location,reason:&str)->Value{
    json!({"kind":"var","name":name,"owner":owner(ty),"location":source_location(ctx,l),"resolution":reason,
        "declarationLocation":ty.get_var_declaration(name).map(|d|source_location(ctx,d.location))})
}
fn type_value(ctx:&dm::Context,ty:TypeRef)->Value{
    json!({"kind":"type","name":ty.name(),"owner":owner(ty),"location":source_location(ctx,ty.location),"resolution":"absolute_type"})
}
fn bounded(s:&str,limit:usize)->String{s.chars().take(limit).collect()}
fn enrich_hover(tree:&ObjectTree,v:&mut Value){
    let kind=v["kind"].as_str().unwrap_or("").to_owned();
    let name=v["name"].as_str().unwrap_or("").to_owned();
    let Some(path)=v["owner"].as_str() else{return;};
    let Some(ty)=tree.find(if path=="/"{""}else{path}) else{return;};
    match kind.as_str(){
        "type"=>{v["documentation"]=json!(bounded(&ty.docs.text(),8000));v["parentType"]=json!(ty.parent_type_without_root().map(owner));}
        "var"=>{
            if let Some(decl)=ty.get_var_declaration(&name){
                v["declaredType"]=json!(decl.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>());
                v["flags"]=json!(format!("{:?}",decl.var_type.flags));
            }
            if let Some(var)=ty.get().vars.get(name.as_str()){
                v["documentation"]=json!(bounded(&var.value.docs.text(),8000));
            }
        }
        "proc"=>{
            let index=v["definitionIndex"].as_u64().unwrap_or(0);
            if let Some(proc)=ty.iter_self_procs().find(|p|p.name()==name.as_str()&&p.index() as u64==index){
                v["documentation"]=json!(bounded(&proc.get().docs.text(),8000));
                v["parameters"]=json!(proc.get().parameters.iter().take(64).map(|p|json!({
                    "name":p.name.to_string(),"signature":bounded(&p.to_string(),256),
                    "declaredType":p.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>()
                })).collect::<Vec<_>>());
                v["parameterCount"]=json!(proc.get().parameters.len());
                if let Some(d)=proc.get_declaration(){
                    v["returnType"]=json!(bounded(&format!("{:?}",d.return_type),2048));
                    v["flags"]=json!(format!("{:?}",d.flags));
                    v["declarationKind"]=json!(d.kind.name());
                }
            }
        }
        _=>{}
    }
}
// Scoped annotations do not encode dot versus dynamic colon operators.
// Accept only a directly observed same-line identifier chain with checked dots.
// Macro substitutions, continuations and complex receivers remain conservative.
fn checked_chain(f:&FileAnnotations,start:dm::Location,priors:&[Ident],name:&str)->bool{
    if priors.is_empty()||priors.len()>16{return false;}
    let Some(line_index)=(start.line as usize).checked_sub(1) else{return false;};
    let Some(&begin)=f.line_starts.get(line_index) else{return false;};
    let end=f.line_starts.get(line_index+1).copied().unwrap_or(f.source.len());
    let Ok(line)=std::str::from_utf8(&f.source[begin..end]) else{return false;};
    let Some(column)=(start.column as usize).checked_sub(1) else{return false;};
    let Some(mut prefix)=line.get(..column) else{return false;};
    if !prefix.is_ascii(){return false;}
    let Some(suffix)=line.get(column..).and_then(|s|s.strip_prefix(name)) else{return false;};
    if suffix.starts_with(|c:char|c.is_ascii_alphanumeric()||c=='_'){return false;}
    for prior in priors.iter().rev(){
        prefix=prefix.trim_end_matches([' ','\t']);
        let Some(rest)=prefix.strip_suffix('.') else{return false;};
        prefix=rest.strip_suffix('?').unwrap_or(rest).trim_end_matches([' ','\t']);
        let Some(rest)=prefix.strip_suffix(prior.as_str()) else{return false;};
        prefix=rest;
    }
    !prefix.ends_with(|c:char|c.is_ascii_alphanumeric()||matches!(c,'_'|'.'|':'|'?'))
}
// Match the actual identifier under the cursor, rather than a path prefix,
// initializer, or unrelated token inside a broad declaration annotation.
fn source_identifier<'a>(f:&'a FileAnnotations,location:dm::Location)->Option<(&'a str,&'a str,&'a str)>{
    let index=(location.line as usize).checked_sub(1)?;
    let begin=*f.line_starts.get(index)?;
    let end=f.line_starts.get(index+1).copied().unwrap_or(f.source.len());
    let line=std::str::from_utf8(&f.source[begin..end]).ok()?;
    let column=(location.column as usize).checked_sub(1)?;
    let ident=|b:u8|b.is_ascii_alphanumeric()||b==b'_';
    let bytes=line.as_bytes();
    if !line.get(..column)?.is_ascii()||!ident(*bytes.get(column)?){return None;}
    let mut left=column;
    let mut right=column+1;
    while left>0&&ident(bytes[left-1]){left-=1;}
    while right<bytes.len()&&ident(bytes[right]){right+=1;}
    Some((&line[left..right],&line[..left],&line[right..]))
}
// Match AST locations to source identifier annotations. A field's AST
// location points to the operator; confirm the exact gap is an access operator.
fn classify_access(f:&FileAnnotations,location:dm::Location,name:&str,sites:&super::call_analysis::AccessSites)->&'static str{
    let Some((token,before,_))=source_identifier(f,location) else{return "unknown";};
    if token!=name{return "unknown";}
    if f.annotations.get_location(location).any(|(span,a)|span.start<=location&&location<=span.end
        &&matches!(a,Annotation::MacroUse{..})){return "unknown";}
    if let Some(mode)=sites.get(&(location,false)){return *mode;}
    let prefix=before.trim_end_matches([' ','\t']);
    for op in ["?.","?:","::",".",":"]{
        if prefix.ends_with(op){
            let mut operator=location;
            let col=prefix.len()-op.len()+1;
            let Ok(col)=u16::try_from(col) else{return "unknown";};
            operator.column=col;
            return sites.get(&(operator,true)).copied().unwrap_or("unknown");
        }
    }
    "unknown"
}
// Local scope starts follow the declaration token in the parser. Require
// the same source line and a unique nearby scope start, not a name-only hit.
fn local_declaration(f:&FileAnnotations,location:dm::Location,name:&str,before:&str)->Option<Value>{
    let prefix=before.trim_start();
    if !prefix.starts_with("var/"){return None;}
    let start=location;
    let end=dm::Location{column:u16::MAX,..location};
    let mut candidates=f.annotations.get_range(start..end).filter_map(|(span,a)|{
        let Annotation::LocalVarScope(v,n)=a else{return None;};
        if n.as_str()!=name||span.start.file!=f.file||span.start.line!=location.line||span.start<location{return None;}
        Some((span.start,v))
    }).collect::<Vec<_>>();
    candidates.sort_by_key(|(l,_)|*l);
    let (point,v)=candidates.first()?;
    if candidates.get(1).is_some_and(|(other,_)|other==point){return None;}
    Some(json!({"kind":"local","name":name,"location":loc(&f.context,*point),"resolution":"local_declaration",
        "declaredType":v.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>() }))
}
// The declaration identity is the anchor: a parameter with the same spelling
// in another override or procedure cannot contribute a blocking conflict.
fn parameter_rename_conflicts(f:&FileAnnotations,tree:&ObjectTree,location:dm::Location,target:&Value,new_name:&str)->Value{
    let unsupported=|reason:&str|json!({"status":"unsupported","reason":reason,"kind":"parameter",
        "blockingConflicts":0,"total":0,"items":[],"complete":false,"lexicalScopesChecked":false});
    let old_name=target["name"].as_str().unwrap_or("");
    let mut contexts:Vec<_>=f.annotations.get_location(location).filter(|(s,a)|s.start.file==f.file
        &&(s.end.file==f.file||(s.end.file==dm::FileId::UNKNOWN&&matches!(a,Annotation::ProcBody(..))))
        &&s.start<=location&&location<=s.end&&matches!(a,Annotation::ProcBody(..)|Annotation::ProcHeader(..))).collect();
    contexts.sort_by_key(|(span,_)|(std::cmp::Reverse(span.start),span.end));
    let Some((ty,name))=contexts.iter().find_map(|(_,a)|match a{
        Annotation::ProcBody(p,_)|Annotation::ProcHeader(p,_)=>proc_owner(tree,p),_=>None
    }) else{return unsupported("No enclosing procedure annotation.");};
    let mut matching=None;
    for (i,p) in ty.iter_self_procs().filter(|p|p.name()==name.as_str()&&p.get().location.file==f.file).enumerate(){
        if i>=4096||p.get().parameters.len()>4096{return unsupported("Procedure or parameter scan limit.");}
        if p.get().parameters.iter().any(|v|v.name.as_str()==old_name&&source_location(&f.context,v.location)==target["location"]){
            if matching.is_some(){return unsupported("Ambiguous parameter declaration owner.");}
            matching=Some(p);
        }
    }
    let Some(p)=matching else{return unsupported("Parameter declaration owner could not be verified.");};
    let rows:Vec<_>=p.get().parameters.iter().filter(|v|old_name!=new_name&&v.name.as_str()==new_name).take(100)
        .map(|v|json!({"kind":"parameter","name":new_name,"owner":owner(ty),"procedure":name,
            "definitionIndex":p.index(),"location":source_location(&f.context,v.location),
            "relation":"same_procedure","reason":"existing_parameter_name","blocking":true})).collect();
    let total=p.get().parameters.iter().filter(|v|old_name!=new_name&&v.name.as_str()==new_name).count();
    json!({"status":if total>0{"blocking_conflict"}else{"no_parameter_conflicts_observed"},
        "kind":"parameter","owner":owner(ty),"procedure":name,"definitionIndex":p.index(),
        "oldName":old_name,"newName":new_name,"blockingConflicts":total,"total":total,"omitted":total-rows.len(),
        "items":rows,"complete":false,"lexicalScopesChecked":false,"parameterListChecked":true,
        "coverage":"Exact-name parameters in the verified procedure definition only. Local scopes, named arguments, dynamic dispatch and changed reference binding are not checked."})
}
// Scope ranges are parser evidence, not proof of binding after an edit.
// A nested or later declaration can legally shadow another name, so keep
// overlaps review-only until a fresh semantic comparison is available.
fn local_rename_conflicts(f:&FileAnnotations,tree:&ObjectTree,location:dm::Location,target:&Value,new_name:&str)->Value{
    const MAX_ANNOTATIONS:usize=100_000;
    const MAX_CANDIDATES:usize=4096;
    let unsupported=|reason:&str|json!({"status":"unsupported","reason":reason,"kind":"local",
        "blockingConflicts":0,"total":0,"items":[],"complete":false,"lexicalScopesChecked":false});
    let old_name=target["name"].as_str().unwrap_or("");
    let mut bodies:Vec<_>=f.annotations.get_location(location).filter(|(s,a)|s.start.file==f.file
        &&(s.end.file==f.file||s.end.file==dm::FileId::UNKNOWN)
        &&s.start<=location&&location<=s.end&&matches!(a,Annotation::ProcBody(..))).collect();
    bodies.sort_by_key(|(span,_)|(std::cmp::Reverse(span.start),span.end));
    let Some((body,Annotation::ProcBody(parts,_)))=bodies.first() else{return unsupported("No enclosing procedure body annotation.");};
    let Some((ty,name))=proc_owner(tree,parts) else{return unsupported("Unknown enclosing procedure.");};
    let start=body.start;
    let end=if body.end.file==f.file{body.end}else{dm::Location{file:f.file,line:u32::MAX,column:u16::MAX}};
    let mut anchors=Vec::new();
    let mut candidates=Vec::new();
    let mut scanned=0usize;
    let mut limited=false;
    for (span,a) in f.annotations.get_range(start..end){
        if scanned>=MAX_ANNOTATIONS{limited=true;break;}
        scanned+=1;
        let Annotation::LocalVarScope(_,n)=a else{continue;};
        if span.start.file!=f.file||span.start<start||span.start>end{continue;}
        if n.as_str()!=old_name&&n.as_str()!=new_name{continue;}
        let inferred=span.end.file==dm::FileId::UNKNOWN;
        if !inferred&&span.end.file!=f.file{limited=true;continue;}
        let scope_end=if inferred{end}else{span.end.min(end)};
        if scope_end<span.start{limited=true;continue;}
        let range=(span.start,scope_end,inferred);
        if n.as_str()==old_name&&loc(&f.context,span.start)==target["location"]{
            if !anchors.contains(&range){anchors.push(range);}
            if anchors.len()>1{return unsupported("Ambiguous declaration scope range.");}
        }
        if old_name!=new_name&&n.as_str()==new_name{
            if candidates.len()>=MAX_CANDIDATES{limited=true;continue;}
            candidates.push(range);
        }
    }
    let Some(&(scope_start,scope_end,scope_inferred))=anchors.first() else{return unsupported("Declaration scope range could not be verified.");};
    candidates.sort();candidates.dedup();
    let mut rows=Vec::new();let mut total=0usize;let mut row_bytes=0usize;
    let mut add=|row:Value|{
        total+=1;
        let bytes=row.to_string().len();
        if rows.len()<100&&row_bytes+bytes<=40_000{row_bytes+=bytes;rows.push(row);}
    };
    for (candidate_start,candidate_end,inferred) in candidates{
        if candidate_start>scope_end||scope_start>candidate_end{continue;}
        let relation=if candidate_start<=scope_start&&candidate_end>=scope_end{"enclosing_or_equal"}
            else if scope_start<=candidate_start&&scope_end>=candidate_end{"contained"}else{"overlapping"};
        add(json!({"kind":"local","name":new_name,"owner":owner(ty),"procedure":name,
            "location":loc(&f.context,candidate_start),"rangeEndInclusive":loc(&f.context,candidate_end),
            "rangeEndInferred":inferred,"relation":relation,"reason":"overlapping_local_scope","blocking":false}));
    }
    // Verify the exact global procedure body or the unique same-file
    // declaration fallback used by the position resolver.
    let mut definitions=ty.iter_self_procs().filter(|p|p.name()==name.as_str()&&p.get().location.file==f.file);
    let first=definitions.next();
    let unique=first.filter(|p|p.get().location<=start&&definitions.next().is_none());
    let exact=ty.iter_self_procs().filter(|p|p.name()==name.as_str()&&p.get().location.file==f.file)
        .find(|p|p.get().body_range.as_ref().is_some_and(|r|r.start==start));
    let mut parameters_checked=false;
    if let Some(p)=exact.or(unique){
        if p.get().parameters.len()<=4096{
            parameters_checked=true;
            for v in p.get().parameters.iter().filter(|v|old_name!=new_name&&v.name.as_str()==new_name){
                add(json!({"kind":"parameter","name":new_name,"owner":owner(ty),"procedure":name,
                    "definitionIndex":p.index(),"location":source_location(&f.context,v.location),
                    "relation":"same_procedure","reason":"potential_parameter_shadowing","blocking":false}));
            }
        }
    }
    let omitted=total-rows.len();
    json!({"status":if total>0{"review_required"}else if limited||!parameters_checked{"incomplete"}else{"no_local_conflicts_observed"},
        "kind":"local","owner":owner(ty),"procedure":name,"oldName":old_name,"newName":new_name,
        "declarationScope":{"start":loc(&f.context,scope_start),"endInclusive":loc(&f.context,scope_end),"endInferred":scope_inferred},
        "blockingConflicts":0,"total":total,"items":rows,"omitted":omitted,"scanLimited":limited,
        "annotationsInspected":scanned,"parameterListChecked":parameters_checked,"localScopeRangesChecked":!limited,
        "complete":false,"lexicalScopesChecked":false,
        "coverage":"Overlapping local scope annotations and verified same-procedure parameter names are review evidence only. No post-edit binding comparison, field capture, macro or complete lexical safety proof."})
}
// Inspect actual, currently resolved unqualified use sites, rather than
// treating every same-name declaration as a changed binding. This is a
// pre-edit prediction, not a second parse of a proposed source revision.
fn rename_capture_evidence(f:&FileAnnotations,tree:&ObjectTree,location:dm::Location,target:&Value,scope:&Value,new_name:&str)->Value{
    const MAX_ANNOTATIONS:usize=100_000;
    const MAX_SITES:usize=2048;
    let unsupported=|reason:&str|json!({"status":"unsupported","reason":reason,"complete":false,"items":[]});
    let old_name=target["name"].as_str().unwrap_or("");
    let kind=target["kind"].as_str().unwrap_or("");
    let Some(target_id)=symbol_id(target)else{return unsupported("No verified declaration identity.");};
    if scope["status"]=="unsupported"{return unsupported("Declaration scope could not be verified.");}
    if old_name==new_name{return json!({"status":"unchanged_name","total":0,"items":[],"complete":false});}
    let mut bodies:Vec<_>=f.annotations.get_location(location).filter(|(s,a)|s.start.file==f.file
        &&(s.end.file==f.file||s.end.file==dm::FileId::UNKNOWN)
        &&s.start<=location&&location<=s.end&&matches!(a,Annotation::ProcBody(..))).collect();
    bodies.sort_by_key(|(span,_)|(std::cmp::Reverse(span.start),span.end));
    let Some((body,Annotation::ProcBody(parts,_)))=bodies.first()else{return unsupported("Anchor a use inside a procedure body.");};
    let Some((ty,name))=proc_owner(tree,parts)else{return unsupported("Unknown enclosing procedure.");};
    if scope["owner"].as_str()!=Some(owner(ty))||scope["procedure"].as_str()!=Some(name.as_str()){
        return unsupported("Enclosing procedure identity differs.");
    }
    let body_start=body.start;
    let inferred_body_end=body.end.file==dm::FileId::UNKNOWN;
    let body_end=if inferred_body_end{dm::Location{file:f.file,line:u32::MAX,column:u16::MAX}}else{body.end};
    let parse_point=|point:&Value|->Option<dm::Location>{
        let line=u32::try_from(point["line"].as_u64()?).ok()?;
        let column=u16::try_from(point["column"].as_u64()?).ok()?;
        Some(dm::Location{file:f.file,line,column})
    };
    let (start,end,inferred)=if kind=="local"{
        let d=&scope["declarationScope"];
        let (Some(a),Some(b))=(parse_point(&d["start"]),parse_point(&d["endInclusive"]))else{
            return unsupported("Missing local scope range.");
        };
        (a,b.min(body_end),inferred_body_end||d["endInferred"].as_bool().unwrap_or(true))
    }else if kind=="parameter"&&scope["parameterListChecked"]==true{
        (body_start,body_end,inferred_body_end)
    }else{return unsupported("Only verified local and parameter declarations are supported.");};
    if start<body_start||end<start{return unsupported("Invalid declaration scope range.");}
    let mut candidates=std::collections::BTreeSet::new();
    let mut scanned=0usize;let mut limited=false;
    for (span,a) in f.annotations.get_range(start..end){
        if scanned>=MAX_ANNOTATIONS{limited=true;break;}
        scanned+=1;
        if span.start.file!=f.file||span.end.file!=f.file||span.start<start||span.start>end{continue;}
        let Annotation::UnscopedVar(n)=a else{continue;};
        if n.as_str()!=old_name&&n.as_str()!=new_name{continue;}
        if candidates.len()>=MAX_SITES&&!candidates.contains(&span.start){limited=true;break;}
        candidates.insert(span.start);
    }
    let mut rows=Vec::new();let mut total=0usize;let mut examined=0usize;let mut unresolved=0usize;let mut bytes=0usize;
    for site in candidates{
        examined+=1;
        // Exact token only: macro expansions and approximate coordinates
        // are not enough to claim a source-level use site.
        let Some((token,_,_))=source_identifier(f,site)else{unresolved+=1;continue;};
        if token!=old_name&&token!=new_name{unresolved+=1;continue;}
        let (Some(current),_)=resolve_point(f,tree,site,false)else{unresolved+=1;continue;};
        let Some(current_id)=symbol_id(&current)else{unresolved+=1;continue;};
        if current["name"].as_str()!=Some(token){unresolved+=1;continue;}
        let mut competing=None;
        let reason=if token==new_name&&current_id!=target_id{
            // A local introduced after an existing local declaration may
            // shadow it; a parameter cannot shadow an inner local.
            let may_capture=match current["kind"].as_str(){
                Some("var"|"parameter")=>true,
                Some("local") if kind=="local"=>parse_point(&current["location"]).is_some_and(|p|p<=start),
                _=>false,
            };
            if !may_capture{continue;}
            "existing_reference_may_be_captured"
        }else if token==old_name&&current_id==target_id{
            // Renaming an outer local or a parameter to the name of an
            // active inner local may redirect this previously bound use.
            let mut active:Vec<_>=f.annotations.get_location(site).filter(|(s,a)|s.start.file==f.file
                &&(s.end.file==f.file||s.end.file==dm::FileId::UNKNOWN)&&s.start<=site&&site<=s.end
                &&matches!(a,Annotation::LocalVarScope(_,n) if n.as_str()==new_name)
                &&(kind=="parameter"||s.start>=start)).collect();
            active.sort_by_key(|(s,_)|(std::cmp::Reverse(s.start),s.end));
            let Some((s,_))=active.first()else{continue;};
            let declaration=loc(&f.context,s.start);
            competing=declaration_id("local",new_name,&declaration).map(|id|json!({"symbolId":id,"kind":"local","name":new_name,"location":declaration}));
            "renamed_reference_may_bind_to_local"
        }else{continue;};
        total+=1;
        let row=json!({"location":loc(&f.context,site),"sourceToken":token,"reason":reason,
            "currentSymbol":{"symbolId":current_id,"kind":current["kind"],"name":current["name"],"location":current["location"]},
            "competingSymbol":competing,"renamedSymbolId":target_id,"blocking":false});
        let size=row.to_string().len();
        if rows.len()<100&&bytes+size<=40_000{bytes+=size;rows.push(row);}
    }
    json!({"status":if total>0{"review_required"}else if limited||unresolved>0{"incomplete"}else{"no_capture_candidates_observed"},
        "total":total,"omitted":total-rows.len(),"items":rows,"complete":false,
        "annotationsInspected":scanned,"sitesExamined":examined,"unresolvedSites":unresolved,
        "scanLimited":limited,"scopeEndInferred":inferred,
        "coverage":"Pre-edit, exact-token unqualified variable use candidates inside one verified scope. Current SymbolIds and active local declarations are evidence only; named labels, macros, dynamic resolution, declaration initializers, parameter defaults and post-edit binding equivalence are not proven. No writes or hard blockers."})
}
fn resolve_point(f:&FileAnnotations,tree:&ObjectTree,location:dm::Location,hover:bool)->(Option<Value>,bool){
    let ctx=&f.context;
        // At EOF the parser may close contextual ranges using UNKNOWN as
        // the end file. Accept that sentinel only for enclosing scopes,
        // never as the range of an identifier or macro token.
        let mut at:Vec<_>=f.annotations.get_location(location).filter(|(s,a)|s.start.file==f.file
            &&(s.end.file==f.file||(s.end.file==dm::FileId::UNKNOWN&&matches!(a,
                Annotation::ProcBody(..)|Annotation::TreeBlock(..)|Annotation::LocalVarScope(..))))
            &&s.start<=location&&location<=s.end).collect();
        // Prefer innermost scope; the parser's interval order is not a
        // guarantee of lexical shadowing.
        at.sort_by_key(|(span,a)|(!matches!(a,Annotation::MacroUse{..}),std::cmp::Reverse(span.start),span.end));
        let current=at.iter().find_map(|(_,a)|match a{
            Annotation::ProcBody(p,_)|Annotation::ProcHeader(p,_)=>proc_owner(tree,p),_=>None
        });
        let ty=current.as_ref().map(|(t,_)|*t).or_else(||at.iter().find_map(|(_,a)|match a{
            Annotation::TreeBlock(p)=>type_for(tree,p),_=>None
        })).unwrap_or_else(||tree.root());
        // Match actual global-tree proc by body range/file, rather than the
        // branch-local override index (which can differ across files).
        let body_start=at.iter().find_map(|(span,a)|if matches!(a,Annotation::ProcBody(..)){Some(span.start)}else{None});
        let active_proc=current.as_ref().and_then(|(ty,name)|{
            let mut candidates=ty.iter_self_procs().filter(|p|p.name()==name.as_str()&&p.get().location.file==f.file);
            if let Some(p)=ty.iter_self_procs().filter(|p|p.name()==name.as_str()&&p.get().location.file==f.file).find(|p|p.get().body_range.as_ref().is_some_and(|range|
                range.start.file==f.file&&range.start<=location&&(location<=range.end||Some(range.start)==body_start))){
                return Some(p);
            }
            // A branch-local body annotation identifies the owner/name and
            // lexical extent. The global parser's EOF end may be in a
            // different file. Only accept a unique same-file definition.
            let start=body_start?;
            let first=candidates.next()?;
            if first.get().location<=start&&candidates.next().is_none(){Some(first)}else{None}
        });
        let mut target=None;
        let mut recognized=false;
        for (span,a) in &at{
            match a{
                Annotation::MacroUse{name,definition_location,docs}=>{
                    target=Some(json!({"kind":"macro","name":name,"location":source_location(ctx,*definition_location),"resolution":"preprocessor_definition"}));
                    if hover {if let (Some(v),Some(d))=(target.as_mut(),docs.as_ref()){v["documentation"]=json!(bounded(&d.text(),8000));}}
                    recognized=true;break;
                }
                Annotation::MacroDefinition(name)=>{
                    recognized=true;
                    if source_identifier(f,location).is_some_and(|(token,_,_)|token==name.as_str()){
                        target=Some(json!({"kind":"macro","name":name.as_str(),"location":loc(ctx,span.start),"resolution":"macro_declaration"}));
                    }
                    break;
                }
                Annotation::UnscopedVar(name)=>{
                    recognized=true;
                    let name=name.as_str();
                    if let Some((span,Annotation::LocalVarScope(v,_)))=at.iter().find(|(_,a)|matches!(a,Annotation::LocalVarScope(_,n) if n.as_str()==name)){
                        target=Some(json!({"kind":"local","name":name,"location":loc(ctx,span.start),"resolution":"lexical_scope","declaredType":v.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>()}));
                    }else if let Some(param)=active_proc.and_then(|p|p.get().parameters.iter().find(|p|p.name.as_str()==name)){
                        target=Some(json!({"kind":"parameter","name":name,"location":loc(ctx,param.location),"resolution":"parameter","declaredType":param.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>()}));
                    }else if current.is_none()||active_proc.is_some(){
                        target=resolve_var(ty,name).map(|(t,l)|var_value(ctx,t,name,l,"static_candidate"));
                    }
                    break;
                }
                Annotation::UnscopedCall(name)=>{
                    recognized=true;
                    target=ty.get_proc(name.as_str()).map(|p|{let mut v=proc_value(ctx,p,"static_candidate");v["receiverType"]=json!(owner(ty));v});break;
                }
                Annotation::ScopedCall(priors,name)|Annotation::ScopedVar(priors,name)=>{
                    recognized=true;
                    let is_call=matches!(a,Annotation::ScopedCall(..));
                    // The initial receiver respects lexical shadowing; each
                    // subsequent receiver must have a declared semantic type.
                    if !checked_chain(f,span.start,priors,name.as_str()){break;}
                    let mut receiver=match priors[0].as_str(){
                        "src"=>Some(ty),"global"=>Some(tree.root()),"usr"=>tree.find("/mob"),
                        first=>{
                            if let Some((_,Annotation::LocalVarScope(v,_)))=at.iter().find(|(_,a)|matches!(a,Annotation::LocalVarScope(_,n) if n.as_str()==first)){
                                if v.type_path.is_empty(){None}else{tree.type_by_path(v.type_path.iter())}
                            }else if let Some(p)=active_proc.and_then(|p|p.get().parameters.iter().find(|p|p.name.as_str()==first)){
                                if p.var_type.type_path.is_empty(){None}else{tree.type_by_path(p.var_type.type_path.iter())}
                            }else if current.is_none()||active_proc.is_some(){
                                ty.get_var_declaration(first).or_else(||tree.root().get_var_declaration(first)).and_then(|v|{
                                    let v=v.get();
                                    if v.var_type.type_path.is_empty(){None}else{tree.type_by_path(v.var_type.type_path.iter())}
                                })
                            }else{None}
                        }
                    };
                    for part in &priors[1..]{
                        receiver=receiver.and_then(|r|r.get_var_declaration(part.as_str())).and_then(|decl|{
                            if decl.var_type.type_path.is_empty(){None}else{tree.type_by_path(decl.var_type.type_path.iter())}
                        });
                        if receiver.is_none(){break;}
                    }
                    target=receiver.and_then(|r|if is_call{r.get_proc(name.as_str()).map(|p|{let mut v=proc_value(ctx,p,"static_candidate");v["receiverType"]=json!(owner(r));v})}
                        else{resolve_var(r,name.as_str()).map(|(t,l)|{let mut v=var_value(ctx,t,name.as_str(),l,"static_candidate");v["receiverType"]=json!(owner(r));v})});
                    break;
                }
                // The parser preserves explicit type qualification independently
                // of receiver-chain annotations. Resolve only absolute paths.
                Annotation::TypePathVar(parts,name)=>{
                    recognized=true;
                    if parts.iter().all(|(op,_)|*op==PathOp::Slash){
                        target=tree.type_by_path(parts.iter().map(|(_,n)|n.as_str()))
                            .and_then(|r|resolve_var(r,name.as_str()))
                            .map(|(t,l)|var_value(ctx,t,name.as_str(),l,"absolute_type_field"));
                    }
                    break;
                }
                Annotation::ParentCall=>{
                    recognized=true;target=active_proc.and_then(|p|p.parent_proc()).map(|p|proc_value(ctx,p,"parent_definition"));break;
                }
                Annotation::TypePath(parts) if parts.iter().all(|(op,_)|*op==PathOp::Slash)=>{
                    recognized=true;
                    target=tree.type_by_path(parts.iter().map(|(_,n)|n.as_str())).map(|t|type_value(ctx,t));break;
                }
                Annotation::TreePath(absolute,parts)=>{
                    recognized=true;
                    if let Some((token,before,after))=source_identifier(f,location){
                        if parts.last().is_some_and(|n|n.as_str()==token){
                            if current.is_some(){
                                target=local_declaration(f,location,token,before);
                                if target.is_some(){break;}
                            }
                            // Resolve a procedure header against the global tree
                            // by source range, not a branch-local override index.
                            for (header,a) in &at{
                                let Annotation::ProcHeader(full,_)=a else{continue;};
                                let Some((t,name))=proc_owner(tree,full) else{continue;};
                                if name==token&&!before.contains('(')&&after.trim_start().starts_with('('){
                                    let mut defs=t.iter_self_procs().filter(|p|p.name()==token
                                        &&header.start<=p.get().location&&p.get().location<=header.end);
                                    if let Some(p)=defs.next(){
                                        if defs.next().is_none(){
                                            let mut candidate=proc_value(ctx,p,"procedure_declaration");
                                            if let Some(d)=p.get_declaration(){
                                                if let dm::ast::ProcReturnType::TypePath(path)=&d.return_type{
                                                    candidate["declaredReturnType"]=json!(path.iter().map(|n|n.to_string()).collect::<Vec<_>>());
                                                }
                                            }
                                            target=Some(candidate);
                                        }
                                    }
                                }
                                if target.is_some(){break;}
                                // A parameter's semantic location follows its
                                // path. Require a unique matching header definition
                                // and the same physical line, before its delimiter.
                                let mut defs=t.iter_self_procs().filter(|p|p.name()==name.as_str()
                                    &&header.start<=p.get().location&&p.get().location<=header.end);
                                if let Some(p)=defs.next(){
                                    if defs.next().is_none(){
                                        let next_line_closes=after.trim().is_empty()&&
                                            f.line_starts.get(location.line as usize).is_some_and(|begin|{
                                                let end=f.line_starts.get(location.line as usize+1).copied().unwrap_or(f.source.len());
                                                std::str::from_utf8(&f.source[*begin..end]).ok().is_some_and(|line|line.trim_start().starts_with(')'))
                                            });
                                        let mut matching=p.get().parameters.iter().filter(|p|p.name.as_str()==token
                                            &&p.location.file==f.file&&p.location>=span.start&&p.location<=header.end&&
                                            ((p.location.line==location.line&&p.location.column<=span.end.column.saturating_add(2))||
                                             (next_line_closes&&p.location.line==location.line.saturating_add(1))));
                                        if let Some(param)=matching.next().filter(|_|matching.next().is_none()){
                                            target=Some(json!({"kind":"parameter","name":token,"location":loc(ctx,param.location),
                                                "resolution":"parameter_declaration","declaredType":param.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>()}));
                                        }
                                    }
                                }
                                if target.is_some(){break;}
                            }
                            if target.is_none()&&!before.contains('=')&&!before.contains('('){
                                // Variable annotations reconstruct type flags
                                // without the literal var marker. Use the actual
                                // semantic declaration/value location to select an
                                // unambiguous owner from the possible prefixes.
                                for (entry,a) in &at{
                                    let Annotation::Variable(full)=a else{continue;};
                                    if !full.last().is_some_and(|n|n.as_str()==token)||entry.start.line!=span.start.line{continue;}
                                    let mut found=None;
                                    let mut ambiguous=false;
                                    for count in 0..full.len(){
                                        let Some(t)=type_for(tree,&full[..count]) else{continue;};
                                        let Some(v)=t.get().vars.get(token) else{continue;};
                                        let value=v.value.location;
                                        let declaration=t.get_var_declaration(token).map(|d|d.location);
                                        let within=|l:dm::Location|l.file==f.file&&entry.start<=l&&l<=entry.end;
                                        if within(value)||declaration.is_some_and(within){
                                            if found.is_some(){ambiguous=true;break;}
                                            found=Some(var_value(ctx,t,token,value,"field_declaration"));
                                        }
                                    }
                                    if !ambiguous{target=found;}
                                    if target.is_some(){break;}
                                }
                            }
                            if target.is_none()&&current.is_none()&&!before.contains('=')&&!before.contains('('){
                                for (block,a) in &at{
                                    let Annotation::TreeBlock(full)=a else{continue;};
                                    if block.start.line!=span.start.line||!full.ends_with(parts){continue;}
                                    if let Some(t)=type_for(tree,full){
                                        let mut v=type_value(ctx,t);v["resolution"]=json!("type_declaration");
                                        target=Some(v);break;
                                    }
                                }
                            }
                        }
                    }
                    if target.is_none()&&*absolute{target=type_for(tree,parts).map(|t|type_value(ctx,t));}
                    break;
                }
                _=>{}
            }
        }
    // A bare typed field without an initializer can have a semantic
    // declaration point on the delimiter after the Variable span.
    // Reconcile the full physical prefix, annotation and own declaration
    // on the same line. Never use an inherited declaration or a name-only
    // match, and preserve lexical/macro resolution precedence.
    if current.is_none()&&target.is_none()&&!at.iter().any(|(_,a)|matches!(a,Annotation::MacroUse{..}|Annotation::MacroDefinition(_)|Annotation::LocalVarScope(..))){
        if let Some((token,before,after))=source_identifier(f,location){
            let prefix=before.trim_start();
            let global=prefix.starts_with("/var/");
            let absolute_owner=if before==prefix&&!global&&prefix.starts_with('/'){
                prefix.split_once("/var/").map(|(owner,_)|owner)
                    .filter(|owner|super::valid_move_path(owner))
            }else{None};
            let suffix=after.trim_start();
            if (global||absolute_owner.is_some()||prefix.starts_with("var/"))&&(suffix.is_empty()||suffix.starts_with('=')){
                let start=dm::Location{column:1,..location};
                let end=dm::Location{column:u16::MAX,..location};
                let mut found:Option<Value>=None;
                let mut ambiguous=false;
                let mut inspected=0usize;
                'annotations: for (span,a) in f.annotations.get_range(start..end){
                    inspected+=1;
                    if inspected>256{ambiguous=true;break;}
                    let Annotation::Variable(full)=a else{continue;};
                    if span.start.file!=f.file||span.start.line!=location.line||
                        !full.last().is_some_and(|n|n.as_str()==token){continue;}
                    for count in 0..full.len(){
                        let Some(t)=type_for(tree,&full[..count]) else{continue;};
                        if global&&!t.is_root(){continue;}
                        if absolute_owner.is_some_and(|owner|t.path!=owner){continue;}
                        let Some(v)=t.get().vars.get(token) else{continue;};
                        let Some(d)=v.declaration.as_ref() else{continue;};
                        if d.location.file!=f.file||d.location.line!=location.line||d.location.is_builtins(){continue;}
                        if d.var_type.type_path.is_empty(){continue;}
                        let type_path=d.var_type.type_path.iter().map(|n|n.as_str()).collect::<Vec<_>>().join("/");
                        let expected=if let Some(owner)=absolute_owner{format!("{owner}/var/{type_path}/")}
                            else{format!("{}var/{type_path}/",if global{"/"}else{""})};
                        if prefix!=expected{continue;}
                        let mut candidate=var_value(ctx,t,token,v.value.location,"field_declaration");
                        candidate["declaredType"]=json!(d.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>());
                        if let Some(previous)=&found{
                            if previous["owner"]!=candidate["owner"]||previous["declarationLocation"]!=candidate["declarationLocation"]{
                                ambiguous=true;break 'annotations;
                            }
                        }else{found=Some(candidate);}
                    }
                }
                if !ambiguous&&found.is_some(){target=found;recognized=true;}
            }
        }
    }
    // A TreeBlock scope can start after its physical header. Do not
    // require its span to start on the same line as the TreePath token:
    // an exact absolute header at the original ObjectTree declaration
    // point is additional role evidence, independent of the block extent.
    // Preserve macro precedence and never classify an ordinary expression
    // or a reopened type merely because its path exists in the tree.
    if current.is_none()&&!at.iter().any(|(_,a)|matches!(a,Annotation::MacroUse{..}|Annotation::MacroDefinition(_))){
        if let Some((token,before,after))=source_identifier(f,location){
            let text=format!("{before}{token}{after}");
            let path=text.trim();
            if path.starts_with('/')&&path.rsplit('/').next()==Some(token){
                let annotated=at.iter().any(|(_,a)|match a{
                    Annotation::TreePath(true,parts)=>parts_path(parts)==path,
                    Annotation::TypePath(parts)=>parts.iter().all(|(op,_)|*op==PathOp::Slash)
                        &&format!("/{}",parts.iter().map(|(_,n)|n.as_str()).collect::<Vec<_>>().join("/"))==path,
                    _=>false,
                });
                if annotated&&target.as_ref().is_none_or(|v|v["kind"]=="type"&&v["owner"]==path){
                    if let Some(t)=tree.find(path){
                        if !t.location.is_builtins()&&t.location.file==f.file&&t.location.line==location.line{
                            let mut value=type_value(ctx,t);
                            value["resolution"]=json!("type_declaration");
                            target=Some(value);
                            recognized=true;
                        }
                    }
                }
            }
        }
    }
    if hover {if let Some(v)=target.as_mut(){enrich_hover(tree,v);}}
    (target,recognized)
}
// Versioned, structural, revision-local identity. JSON arrays avoid
// delimiter ambiguity and do not require a resident symbol registry.
// Effective inherited value locations are not declaration identities.
pub(super) fn type_id(path:&str)->String{
    json!([1,"type",if path.is_empty(){"/"}else{path}]).to_string()
}
pub(super) fn proc_id(path:&str,name:&str,index:usize)->String{
    json!([1,"proc",if path.is_empty(){"/"}else{path},name,index]).to_string()
}
fn valid_point(v:&Value)->bool{
    v["file"].as_str().is_some_and(|s|!s.is_empty()&&s!="(unknown)")
        &&v["line"].as_u64().is_some_and(|n|n>0)
        &&v["column"].as_u64().is_some_and(|n|n>0)
}
pub(super) fn declaration_id(kind:&str,name:&str,point:&Value)->Option<String>{
    if !valid_point(point){return None;}
    Some(json!([1,kind,name,point["file"],point["line"],point["column"]]).to_string())
}
fn symbol_id(v:&Value)->Option<String>{
    let kind=v["kind"].as_str()?;
    let name=v["name"].as_str()?;
    match kind{
        "type"=>Some(type_id(v["owner"].as_str()?)),
        "proc"=>Some(proc_id(v["owner"].as_str()?,name,usize::try_from(v["definitionIndex"].as_u64()?).ok()?)),
        "var"=>declaration_id(kind,name,&v["declarationLocation"]).or_else(||{
            let point=&v["location"];
            if !valid_point(point){return None;}
            Some(json!([1,"var_effective",v["owner"].as_str()?,name,point["file"],point["line"],point["column"]]).to_string())
        }),
        "macro"|"local"|"parameter"=>declaration_id(kind,name,&v["location"]),
        _=>None,
    }
}
fn document_var_owner<'a>(tree:&'a ObjectTree,f:&FileAnnotations,start:dm::Location,end:dm::Location,parts:&[Ident])->Option<TypeRef<'a>>{
    let name=parts.last()?.as_str();
    let within=|l:dm::Location|l.file==f.file&&start<=l&&l<=end;
    let mut found=None;
    for count in 0..parts.len(){
        let Some(ty)=type_for(tree,&parts[..count]) else{continue;};
        let Some(v)=ty.get().vars.get(name) else{continue;};
        if within(v.value.location)||v.declaration.as_ref().is_some_and(|d|within(d.location)){
            if found.is_some(){return None;}
            found=Some(ty);
        }
    }
    found
}
fn document_symbol_id(ctx:&dm::Context,tree:&ObjectTree,f:&FileAnnotations,start:dm::Location,end:dm::Location,a:&Annotation)->Option<String>{
    match a{
        Annotation::TreeBlock(parts)=>type_for(tree,parts).map(|t|type_id(&t.path)),
        Annotation::ProcHeader(parts,_)=>{
            let (ty,name)=proc_owner(tree,parts)?;
            let mut defs=ty.iter_self_procs().filter(|p|p.name()==name.as_str()
                &&p.get().location.file==f.file&&start<=p.get().location&&p.get().location<=end);
            let p=defs.next()?;
            if defs.next().is_some(){return None;}
            Some(proc_id(&ty.path,&name,p.index()))
        }
        Annotation::Variable(parts)=>{
            let name=parts.last()?.as_str();
            let ty=document_var_owner(tree,f,start,end,parts)?;
            let v=ty.get().vars.get(name)?;
            symbol_id(&var_value(ctx,ty,name,v.value.location,"field_declaration"))
        }
        Annotation::LocalVarScope(_,name)=>declaration_id("local",name,&loc(ctx,start)),
        Annotation::MacroDefinition(name)=>declaration_id("macro",name,&loc(ctx,start)),
        _=>None,
    }
}
fn same_symbol(a:&Value,b:&Value)->bool{
    symbol_id(a).is_some_and(|id|symbol_id(b).as_ref()==Some(&id))
}
pub(super) fn field_id(ctx: &dm::Context, ty: TypeRef<'_>, name: &str, location: dm::Location) -> Option<String> {
    symbol_id(&var_value(ctx,ty,name,location,"field"))
}
// Compact revision-local inverted index. Candidate counts retain the
// existing selector semantics: unscoped variables can resolve to locals,
// parameters or fields, while scoped/type-qualified variables are fields.
const REF_FIELD:u8=1;
const REF_LEXICAL:u8=2;
const REF_TYPE:u8=4;
const MAX_SHARD_CANDIDATES:usize=8192;
const MAX_SHARD_STRING_BYTES:usize=2*1024*1024;
const MAX_SHARD_FILES:usize=8;
const MAX_RETAINED_CANDIDATES:usize=32768;
const MAX_RETAINED_STRING_BYTES:usize=8*1024*1024;
#[derive(Clone,Copy,Default)]
struct CandidateCounts{examined:usize,unresolved:usize}
struct IndexedUse{
    start:(u32,u16),
    end:(u32,u16),
    selectors:u8,
    resolution:String,
    access:&'static str,
}
struct ReferenceShard{
    // Path and coordinates are independent of transient parser FileIds.
    source_file:String,
    annotation_errors:usize,
    access_truncated:bool,
    branch_includes:bool,
    by_id:BTreeMap<String,Vec<IndexedUse>>,
    counts:BTreeMap<(String,u8),CandidateCounts>,
    candidates:usize,
    string_bytes:usize,
}
// Export bounded pages without materializing every row (a structural
// symbol ID can be much larger than an individual use).
fn export_page<I:Iterator<Item=Value>>(rows:I,total:usize,offset:usize,limit:usize)->Value{
    let start=offset.min(total);
    let mut bytes=0usize;
    let items:Vec<_>=rows.skip(start).take(limit).take_while(|row|{
        bytes=bytes.saturating_add(row.to_string().len());bytes<=40_000
    }).collect();
    let next=start+items.len();
    json!({"total":total,"offset":start,"returned":items.len(),
        "nextOffset":if next<total&&next>start{Some(next)}else{None},
        "oversizedItem":next==start&&start<total,"items":items})
}
impl ReferenceShard{
    fn restore(tree: &ObjectTree, saved: &Value, source_file: &str, source: &[u8]) -> Result<Self, String> {
        let invalid = "Invalid saved reference shard";
        if saved.as_object().map(|object| object.len()) != Some(8)
            || saved["formatVersion"] != 1 || saved["symbolIdVersion"] != 1
            || saved["sourceFile"].as_str() != Some(source_file) {
            return Err(invalid.into());
        }
        let candidates = bounded_count(&saved["candidateCount"], MAX_SHARD_CANDIDATES).ok_or(invalid)?;
        let rows = saved["uses"].as_array().filter(|rows| rows.len() <= candidates).ok_or(invalid)?;
        let count_rows = saved["counts"].as_array().filter(|rows| rows.len() <= candidates * 2).ok_or(invalid)?;
        let lines: Vec<_> = source.split(|&byte| byte == b'\n').map(<[u8]>::len).take(1_000_001).collect();
        if lines.len() > 1_000_000 { return Err("Restored shard exceeds source line limit".into()); }
        let mut shard = Self { source_file: source_file.into(), annotation_errors: 0, access_truncated: false, branch_includes: true,
            by_id: BTreeMap::new(), counts: BTreeMap::new(), candidates, string_bytes: source_file.len() };
        let mut examined = 0;
        for row in count_rows {
            let name = row["name"].as_str().filter(|name| !name.is_empty() && name.len() <= 16_384).ok_or(invalid)?;
            let selector = row["selectorMask"].as_u64().filter(|selector| matches!(selector, 1 | 2 | 4)).ok_or(invalid)? as u8;
            let total = bounded_count(&row["examined"], candidates).filter(|&count| count > 0).ok_or(invalid)?;
            let unresolved = bounded_count(&row["unresolved"], total).ok_or(invalid)?;
            if row.as_object().map(|object| object.len()) != Some(4) ||
                shard.counts.insert((name.into(), selector), CandidateCounts { examined: total, unresolved }).is_some() {
                return Err(invalid.into());
            }
            examined += total;
            shard.string_bytes += name.len();
        }
        if !(candidates..=2 * candidates).contains(&examined) { return Err(invalid.into()); }
        let mut previous_id = "";
        let mut last_position = None;
        for row in rows {
            let id = row["symbolId"].as_str().filter(|id| id.len() <= 16_384).ok_or(invalid)?;
            if row.as_object().map(|object| object.len()) != Some(6) || id < previous_id { return Err(invalid.into()); }
            if id != previous_id || last_position.is_none() {
                if !valid_restored_id(tree, id) { return Err(invalid.into()); }
                previous_id = id;
                last_position = None;
                shard.string_bytes += id.len();
            }
            let start = restored_point(&row["start"], &lines).filter(|point| point.1 != 0).ok_or(invalid)?;
            let end = restored_point(&row["endInclusive"], &lines).ok_or(invalid)?;
            if start > end || last_position.is_some_and(|position| position > (start, end)) {
                return Err(invalid.into());
            }
            last_position = Some((start, end));
            let selectors = row["selectorMask"].as_u64().filter(|selector| matches!(selector, 1 | 3 | 4)).ok_or(invalid)? as u8;
            let resolution = row["resolution"].as_str()
                .filter(|text| !text.is_empty() && text.len() <= 64 && text.bytes().all(|b| b.is_ascii_lowercase() || b == b'_'))
                .ok_or(invalid)?;
            let access = match row["access"].as_str() {
                Some("read") => "read", Some("write") => "write", Some("read_write") => "read_write",
                Some("unknown") => "unknown", _ => return Err(invalid.into()),
            };
            if selectors == REF_TYPE && access != "unknown" { return Err(invalid.into()); }
            shard.string_bytes += resolution.len();
            shard.by_id.entry(id.into()).or_default().push(IndexedUse {
                start, end, selectors, resolution: resolution.into(), access,
            });
        }
        if shard.string_bytes > MAX_SHARD_STRING_BYTES || saved["symbolCount"].as_u64() != Some(shard.by_id.len() as u64) {
            return Err(invalid.into());
        }
        Ok(shard)
    }

    fn export(&self,uses_offset:usize,counts_offset:usize,limit:usize)->Value{
        let total_uses=self.by_id.values().map(Vec::len).sum();
        let uses=self.by_id.iter().flat_map(|(id,sites)|sites.iter().map(move |site|json!({
            "symbolId":id,"start":{"line":site.start.0,"column":site.start.1},
            "endInclusive":{"line":site.end.0,"column":site.end.1},
            "selectorMask":site.selectors,"resolution":site.resolution,"access":site.access
        })));
        let counts=self.counts.iter().map(|((name,selector),count)|json!({
            "name":name,"selectorMask":selector,"examined":count.examined,"unresolved":count.unresolved
        }));
        json!({"format":"dm-mcp-reference-shard","formatVersion":1,"symbolIdVersion":1,
            "status":"exported","sourceFile":self.source_file,"annotationDiagnostics":self.annotation_errors,
            "accessScanTruncated":self.access_truncated,"candidateCount":self.candidates,
            "retainedStringBytes":self.string_bytes,"symbolCount":self.by_id.len(),
            "selectors":{"field":REF_FIELD,"lexical":REF_LEXICAL,"type":REF_TYPE},
            "uses":export_page(uses,total_uses,uses_offset,limit),
            "candidateCounts":export_page(counts,self.counts.len(),counts_offset,limit),
            "complete":false,"semanticReuseAllowed":false})
    }
    fn build(f:&FileAnnotations,tree:&ObjectTree,access_index:&mut super::call_analysis::VariableAccessIndex)->Option<Self>{
        let start=dm::Location{file:f.file,line:1,column:1};
        let end=dm::Location{file:f.file,line:u32::MAX,column:u16::MAX};
        let mut candidates=BTreeMap::<(String,dm::Location,dm::Location),u8>::new();
        let mut name_bytes=0usize;
        for (span,a) in f.annotations.get_range(start..end){
            if span.start.file!=f.file||span.end.file!=f.file{continue;}
            let (name,selectors)=match a{
                Annotation::UnscopedVar(n)=>(n.as_str(),REF_FIELD|REF_LEXICAL),
                Annotation::ScopedVar(_,n)|Annotation::TypePathVar(_,n)=>(n.as_str(),REF_FIELD),
                Annotation::TypePath(parts) if parts.iter().all(|(op,_)|*op==PathOp::Slash)=>{
                    let Some(name)=parts.nameof()else{continue;};
                    (name,REF_TYPE)
                }
                _=>continue,
            };
            let key=(name.to_owned(),span.start,span.end);
            if let Some(old)=candidates.get_mut(&key){*old|=selectors;continue;}
            name_bytes=name_bytes.saturating_add(name.len());
            if candidates.len()>=MAX_SHARD_CANDIDATES||name_bytes>MAX_SHARD_STRING_BYTES{return None;}
            candidates.insert(key,selectors);
        }
        let empty=BTreeMap::new();
        let (accesses,access_truncated)=if candidates.values().any(|&v|v&(REF_FIELD|REF_LEXICAL)!=0){
            access_index.file_sites(tree,f.file)
        }else{(&empty,false)};
        let source_file=f.context.file_path(f.file).to_string_lossy().into_owned();
        let string_bytes=source_file.len();
        let mut shard=Self{source_file,annotation_errors:f.errors,access_truncated,branch_includes:f.branch_includes,
            by_id:BTreeMap::new(),counts:BTreeMap::new(),candidates:candidates.len(),string_bytes};
        for ((name,start,end),selectors) in candidates{
            let (resolved,_)=resolve_point(f,tree,start,false);
            for selector in [REF_FIELD,REF_LEXICAL,REF_TYPE]{
                if selectors&selector==0{continue;}
                let key=(name.clone(),selector);
                if !shard.counts.contains_key(&key){shard.string_bytes=shard.string_bytes.saturating_add(name.len());}
                let c=shard.counts.entry(key).or_default();
                c.examined+=1;
                if resolved.is_none(){c.unresolved+=1;}
            }
            if let Some(other)=resolved{
                // Preserve the name filter of the original reference scan.
                if other["name"].as_str()==Some(name.as_str()){
                    if let Some(id)=symbol_id(&other){
                        let resolution=other["resolution"].as_str().unwrap_or("").to_owned();
                        if !shard.by_id.contains_key(&id){shard.string_bytes=shard.string_bytes.saturating_add(id.len());}
                        shard.string_bytes=shard.string_bytes.saturating_add(resolution.len());
                        let empty_sites=super::call_analysis::AccessSites::new();
                        let access=if selectors&(REF_FIELD|REF_LEXICAL)==0{"unknown"}else{
                            classify_access(f,start,&name,accesses.get(&name).unwrap_or(&empty_sites))
                        };
                        shard.by_id.entry(id).or_default().push(IndexedUse{
                            start:(start.line,start.column),end:(end.line,end.column),selectors,resolution,access
                        });
                    }
                }
            }
            if shard.string_bytes>MAX_SHARD_STRING_BYTES{return None;}
        }
        Some(shard)
    }
}
fn bounded_count(value: &Value, max: usize) -> Option<usize> {
    usize::try_from(value.as_u64()?).ok().filter(|&count| count <= max)
}

fn restored_point(value: &Value, lines: &[usize]) -> Option<(u32, u16)> {
    if value.as_object()?.len() != 2 { return None; }
    let line = u32::try_from(value["line"].as_u64()?).ok()?.checked_sub(1)?;
    let column = u16::try_from(value["column"].as_u64()?).ok()?;
    // The lexer can end a span at the next line's column zero. A start
    // must be positive. Byte length bounds lexer offsets even with Unicode.
    (usize::from(column) <= lines.get(line as usize)?.saturating_add(1))
        .then_some((line + 1, column))
}

fn valid_restored_id(tree: &ObjectTree, id: &str) -> bool {
    let Ok(Value::Array(parts)) = serde_json::from_str::<Value>(id) else { return false; };
    if parts.first().and_then(Value::as_u64) != Some(1) { return false; }
    let text = |value: &Value| value.as_str().is_some_and(|s| !s.is_empty() && !s.contains('\0'));
    let point = |line: &Value, column: &Value| {
        line.as_u64().is_some_and(|n| (1..=u32::MAX as u64).contains(&n))
            && column.as_u64().is_some_and(|n| (1..=u16::MAX as u64).contains(&n))
    };
    match parts.as_slice() {
        [_, kind, path] if kind == "type" => path.as_str().is_some_and(|path| {
            path.starts_with('/') && tree.find(if path == "/" { "" } else { path }).is_some()
        }),
        [_, kind, name, file, line, column] if matches!(kind.as_str(), Some("var" | "local" | "parameter")) =>
            text(name) && text(file) && point(line, column),
        [_, kind, owner, name, file, line, column] if kind == "var_effective" =>
            owner.as_str().is_some_and(|path| path.starts_with('/')) && text(name) && text(file) && point(line, column),
        _ => false,
    }
}
#[derive(Default)]
struct SemanticReferenceIndex{
    // None is a bounded negative-cache entry for an oversized file.
    files:VecDeque<(PathBuf,Option<ReferenceShard>)>,
    candidates:usize,
    string_bytes:usize,
    builds:u64,
    hits:u64,
    evictions:u64,
    oversized:u64,
    fallbacks:u64,
    restored:usize,
}
impl SemanticReferenceIndex{
    fn touch(&mut self,key:&Path)->bool{
        if let Some(index)=self.files.iter().position(|(path,_)|path.as_path()==key){
            let entry=self.files.remove(index).expect("reference shard");
            self.files.push_back(entry);
            self.hits+=1;
            true
        }else{false}
    }
    fn insert(&mut self,f:&FileAnnotations,tree:&ObjectTree,access_index:&mut super::call_analysis::VariableAccessIndex){
            self.builds+=1;
            let shard=ReferenceShard::build(f,tree,access_index);
            if shard.is_none(){self.oversized+=1;}
            let candidates=shard.as_ref().map_or(0,|s|s.candidates);
            let bytes=shard.as_ref().map_or(0,|s|s.string_bytes);
            while self.files.len()>=MAX_SHARD_FILES||self.candidates+candidates>MAX_RETAINED_CANDIDATES||
                self.string_bytes+bytes>MAX_RETAINED_STRING_BYTES{
                let Some((_,old))=self.files.pop_front()else{break;};
                if let Some(old)=old{self.candidates-=old.candidates;self.string_bytes-=old.string_bytes;}
                self.evictions+=1;
            }
            self.candidates+=candidates;self.string_bytes+=bytes;
            self.files.push_back((f.key.clone(),shard));
    }
    fn current(&mut self)->Option<&ReferenceShard>{
        let result=self.files.back().and_then(|(_,s)|s.as_ref());
        if result.is_none(){self.fallbacks+=1;}
        result
    }
    fn stats(&self)->Value{
        json!({"files":self.files.iter().filter(|(_,s)|s.is_some()).count(),
            "oversizedFiles":self.files.iter().filter(|(_,s)|s.is_none()).count(),
            "candidates":self.candidates,"stringBytes":self.string_bytes,
            "builds":self.builds,"hits":self.hits,"evictions":self.evictions,
            "restoredFiles":self.restored,
            "oversizedBuilds":self.oversized,"fallbacks":self.fallbacks,
            "maxFiles":MAX_SHARD_FILES,"maxCandidatesPerFile":MAX_SHARD_CANDIDATES,
            "maxCandidates":MAX_RETAINED_CANDIDATES,"maxStringBytesPerFile":MAX_SHARD_STRING_BYTES,
            "maxStringBytes":MAX_RETAINED_STRING_BYTES})
    }
}
fn observed_file(ctx: &dm::Context, requested: &Path) -> Result<PathBuf, String> {
    let mut known=None;
    // Only files seen by this DME have a reliable annotation context.
    ctx.files().for_each(|p|{
        if known.is_none()&&p.file_name()==requested.file_name()&&p.canonicalize().ok().as_deref()==Some(requested){
            known=Some(p.to_owned());
        }
    });
    // Windows file name comparisons can differ in case.
    if known.is_none()&&cfg!(windows){
        ctx.files().for_each(|p|{
            if known.is_none()&&p.file_name().and_then(|n|n.to_str()).zip(requested.file_name().and_then(|n|n.to_str()))
                .is_some_and(|(a,b)|a.eq_ignore_ascii_case(b))&&p.canonicalize().ok().as_deref()==Some(requested){known=Some(p.to_owned());}
        });
    }
    known.ok_or_else(|| "File not observed in active DME; no reliable annotation context".into())
}

fn read_position_source(requested: &Path) -> Result<Vec<u8>, String> {
    let mut bytes=Vec::new();
    std::fs::File::open(requested).map_err(|e|e.to_string())?.take(4*1024*1024+1).read_to_end(&mut bytes).map_err(|e|e.to_string())?;
    if bytes.len()>4*1024*1024{return Err("Position source exceeds 4 MiB".into());}
    Ok(bytes)
}

impl PositionIndex{
    pub(super) fn last_load_metrics(&self)->Value{
        json!({"cacheHit":self.last_cache_hit,"branchMs":self.last_load_ms,"totalLoads":self.annotation_loads})
    }
    pub(super) fn restore_shards(&mut self, ctx: &dm::Context, tree: &ObjectTree, q: &Value) -> Result<Value, String> {
        let files = q["files"].as_array().filter(|files| (1..=MAX_SHARD_FILES).contains(&files.len()))
            .ok_or("Invalid restore file count")?;
        let shards = q["shards"].as_array().filter(|shards| shards.len() == files.len())
            .ok_or("Invalid restore shard count")?;
        if self.cached.is_some() || !self.semantic_references.files.is_empty() {
            return Err("Restore requires a fresh worker".into());
        }
        let mut next = SemanticReferenceIndex::default();
        for (file, saved) in files.iter().zip(shards) {
            let requested = Path::new(file.as_str().ok_or("Invalid restore path")?).canonicalize().map_err(|e| e.to_string())?;
            if next.files.iter().any(|(path, _)| path == &requested) { return Err("Duplicate restored source".into()); }
            let known = observed_file(ctx, &requested)?;
            let shard = ReferenceShard::restore(tree, saved, &known.to_string_lossy(), &read_position_source(&requested)?)?;
            next.candidates += shard.candidates;
            next.string_bytes += shard.string_bytes;
            if next.candidates > MAX_RETAINED_CANDIDATES || next.string_bytes > MAX_RETAINED_STRING_BYTES {
                return Err("Restored shards exceed resident cache capacity".into());
            }
            next.files.push_back((requested, Some(shard)));
        }
        next.restored = next.files.len();
        self.semantic_references = next;
        Ok(json!({"restoredShards":self.semantic_references.restored,"builtShards":0}))
    }

    fn load<'a>(&'a mut self,ctx:&dm::Context,history:&DefineHistory,path:&str)->Result<&'a FileAnnotations,String>{
        let requested=Path::new(path).canonicalize().map_err(|e|e.to_string())?;
        if self.cached.as_ref().is_some_and(|c|c.key==requested){
            self.last_cache_hit=true;
            self.last_load_ms=0.0;
            return Ok(self.cached.as_ref().unwrap());
        }
        let known=observed_file(ctx,&requested)?;
        let file=ctx.files().get_id(&known).ok_or("Unknown source file ID")?;
        let bytes=read_position_source(&requested)?;
        // Clone the diagnostics context so a branch parse cannot change the
        // shared semantic diagnostics. Existing file IDs remain identical.
        let branch_ctx=ctx.clone();
        let before=branch_ctx.errors().len();
        let branch_started=std::time::Instant::now();
        let mut pp=history.branch_at_file(file,&branch_ctx);
        let mut line_starts=vec![0];
        line_starts.extend(bytes.iter().enumerate().filter_map(|(i,b)|(*b==b'\n').then_some(i+1)));
        let id=pp.push_file(known,std::io::Cursor::new(bytes.clone())).map_err(|e|e.to_string())?;
        pp.enable_annotations();
        let mut annotations=AnnotationTree::default();
        dm::Parser::new(&branch_ctx,&mut pp).parse_annotations_only(&mut annotations);
        let preprocessing=pp.take_annotations().unwrap_or_default();
        let branch_includes=preprocessing.iter().any(|(_,annotation)|matches!(annotation,Annotation::Include(_)));
        annotations.merge(preprocessing);
        drop(pp);
        let branch_ms=branch_started.elapsed().as_secs_f64()*1000.0;
        let errors=branch_ctx.errors().len().saturating_sub(before);
        let diagnostic_items=branch_ctx.errors().iter().skip(before).take(20).map(|e|json!({
            "severity":e.severity().to_string(),"code":e.errortype(),"location":loc(&branch_ctx,e.location()),
            "message":bounded(e.description(),1000)
        })).collect();
        self.annotation_loads+=1;
        self.last_cache_hit=false;
        self.last_load_ms=branch_ms;
        self.cached=Some(FileAnnotations{file:id,context:branch_ctx,annotations,key:requested,errors,diagnostic_items,branch_includes,source:bytes,line_starts});
        Ok(self.cached.as_ref().unwrap())
    }
    // ObjectTree retains one type location. Independently inventory
    // standalone absolute headers using active source annotations.
    pub(super) fn type_move_headers(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,
        source:&str,destination:&str,root:&str)->Result<Value,String>{
        const MAX_FILES:usize=64;
        const MAX_BYTES:usize=16*1024*1024;
        const MAX_ROWS:usize=128;
        const MAX_ROW_BYTES:usize=128*1024;
        let root=Path::new(root).canonicalize().map_err(|e|e.to_string())?;
        let mut active=std::collections::BTreeSet::new();
        let mut excluded=0usize;let mut inventory_limited=false;
        ctx.files().for_each(|path|{
            if inventory_limited||!path.extension().and_then(|e|e.to_str()).is_some_and(|e|e.eq_ignore_ascii_case("dm")){return;}
            match path.canonicalize(){
                Ok(p) if p.starts_with(&root)=>{
                    active.insert(p);
                    if active.len()>50_000{inventory_limited=true;}
                }
                _=>excluded+=1,
            }
        });
        if inventory_limited{return Err("Active header scan file inventory capacity exceeded".into());}
        let total_files=active.len();
        // On large projects, the alphabetical first page can miss the
        // moved type itself. Prefer files of original declarations, then
        // files of own member definitions (possible reopenings), then the
        // remaining active files. These are hints, not exhaustive coverage.
        const MAX_PRIORITY_WORK:usize=200_000;
        const MAX_PRIORITY_FILES:usize=4096;
        let mut hints=BTreeMap::<PathBuf,u8>::new();
        let mut priority_work=0usize;let mut priority_limited=false;
        {
            let mut record=|at:dm::Location,rank:u8|{
                if at.is_builtins()||at.file==dm::FileId::UNKNOWN{return;}
                let raw=ctx.file_path(at.file).to_owned();
                if let Some(existing)=hints.get_mut(&raw){*existing=(*existing).min(rank);}
                else if hints.len()<MAX_PRIORITY_FILES{hints.insert(raw,rank);}
                else{priority_limited=true;}
            };
            'types: for ty in tree.iter_types(){
                if priority_work>=MAX_PRIORITY_WORK{break 'types;}
                priority_work+=1;
                if !super::within_move_path(&ty.path,source){continue;}
                record(ty.location,0);
                for field in ty.vars.values(){
                    if priority_work>=MAX_PRIORITY_WORK{break 'types;}
                    priority_work+=1;
                    if let Some(decl)=field.declaration.as_ref(){record(decl.location,1);}
                    record(field.value.location,1);
                }
                for group in ty.procs.values(){
                    if priority_work>=MAX_PRIORITY_WORK{break 'types;}
                    priority_work+=1;
                    if let Some(decl)=group.declaration.as_ref(){record(decl.location,1);}
                    for proc in &group.value{
                        if priority_work>=MAX_PRIORITY_WORK{break 'types;}
                        priority_work+=1;
                        record(proc.location,1);
                    }
                }
            }
        }
        priority_limited|=priority_work>=MAX_PRIORITY_WORK;
        let mut priority=BTreeMap::<PathBuf,u8>::new();
        for (raw,rank) in hints{
            if let Ok(key)=raw.canonicalize(){
                if active.contains(&key){
                    priority.entry(key).and_modify(|r|*r=(*r).min(rank)).or_insert(rank);
                }
            }
        }
        let mut order:Vec<_>=active.iter().collect();
        order.sort_by(|a,b|priority.get(*a).unwrap_or(&2).cmp(priority.get(*b).unwrap_or(&2)).then_with(||a.cmp(b)));
        let mut priority_scanned=0usize;
        let mut scanned=0usize;let mut failed=0usize;let mut bytes=0usize;let mut row_bytes=0usize;
        let mut rows=Vec::new();let mut total=0usize;let mut verified=0usize;let mut reopened=0usize;
        let mut diagnostics=0usize;let mut limited=false;
        let mut member_rows=Vec::new();let mut member_total=0usize;let mut member_verified=0usize;
        let mut relative_rows=Vec::new();let mut relative_total=0usize;let mut relative_verified=0usize;
        let (source_parent,source_leaf)=source.rsplit_once('/').ok_or("Missing source parent")?;
        let (destination_parent,destination_leaf)=destination.rsplit_once('/').ok_or("Missing destination parent")?;
        let same_parent=!source_parent.is_empty()&&source_parent==destination_parent;
        for path in order.into_iter().take(MAX_FILES){
            let data=match read_position_source(path){Ok(data)=>data,Err(_)=>{failed+=1;continue;}};
            if data.len()>MAX_BYTES.saturating_sub(bytes){limited=true;break;}
            bytes+=data.len();scanned+=1;
            if priority.contains_key(path){priority_scanned+=1;}
            let mut candidates=Vec::new();
            let mut members=Vec::new();
            let mut relatives=Vec::new();
            // The nearest enclosing physical statement must itself be
            // an exact header. Non-header statements break this chain.
            let mut nesting:Vec<(&str,Option<(String,u32,u32)>)>=Vec::new();
            for (index,line) in data.split(|b|*b==b'\n').enumerate(){
                if line.len()>2048||!line.is_ascii(){nesting.clear();continue;}
                let text=std::str::from_utf8(line).expect("ASCII");
                let header=text.trim();
                if header.is_empty(){continue;}
                let indent=text.len()-text.trim_start().len();
                let Some(line_number)=u32::try_from(index+1).ok()else{limited=true;break;};
                let prefix=&text[..indent];
                let uniform=prefix.bytes().all(|b|b==b' ')||prefix.bytes().all(|b|b==b'\t');
                // Compare exact prefix bytes, never visual tab widths.
                // Incompatible indentation breaks the covered chain.
                let mut incompatible=false;
                while let Some((parent,_))=nesting.last(){
                    if parent.len()<indent{
                        if prefix.starts_with(*parent){break;}
                        incompatible=true;
                    }else if !parent.starts_with(prefix){incompatible=true;}
                    nesting.pop();
                }
                let mut scope=None;
                if indent==0&&(super::within_move_path(header,source)||(same_parent&&header==source_parent))&&
                    super::valid_move_path(header)&&tree.find(header).is_some(){
                    scope=Some((header.to_owned(),line_number,line_number));
                }else if indent>0&&uniform&&!incompatible&&
                    !header.starts_with('/')&&super::valid_move_path(&format!("/{header}"))&&
                    !header.split('/').any(|p|matches!(p,"var"|"proc"|"verb")){
                    if let Some((_,Some((parent,anchor,parent_line))))=nesting.last(){
                        let full=format!("{parent}/{header}");
                        if super::within_move_path(&full,source)&&tree.find(&full).is_some(){
                            if relatives.len()+candidates.len()+members.len()>=MAX_ROWS{limited=true;break;}
                            let column=indent+header.rsplit_once('/').map_or(0,|(p,_)|p.len()+1)+1;
                            relatives.push((line_number,column as u16,indent+1,header.to_owned(),full.clone(),*anchor,*parent_line));
                            scope=Some((full,*anchor,line_number));
                        }
                    }
                }
                if nesting.len()>=64{limited=true;break;}
                nesting.push((prefix,scope));
                // Explicit absolute member syntax only, at column one.
                // The owner prefix, not the member or its typed suffix,
                // is the range to migrate.
                if text.starts_with('/')&&header.starts_with(source)&&
                    header.as_bytes().get(source.len())==Some(&b'/'){
                    let owner_marker=["/proc/","/verb/","/var/"].iter()
                        .filter_map(|m|header.find(*m).map(|i|(i,*m))).min_by_key(|(i,_)|*i);
                    if let Some((at,marker))=owner_marker{
                        let own=&header[..at];
                        if super::within_move_path(own,source)&&super::valid_move_path(own){
                            let rest=&header[at+marker.len()..];
                            let end=rest.find(|c:char|!(c.is_ascii_alphanumeric()||c=='_'||c=='/')).unwrap_or(rest.len());
                            let member_path=&rest[..end];
                            let name=member_path.rsplit('/').next().unwrap_or("");
                            let after=rest[end..].trim_start();
                            let is_proc=marker!="/var/";
                            let grammar=!name.is_empty()&&super::valid_move_path(&format!("/{}",member_path))&&
                                if is_proc{!member_path.contains('/')&&after.starts_with('(')}
                                else{after.is_empty()||after.starts_with('=')};
                            let Some(line)=u32::try_from(index+1).ok()else{limited=true;break;};
                            if members.len()+candidates.len()>=MAX_ROWS{limited=true;break;}
                            let column=at+marker.len()+member_path.len().saturating_sub(name.len())+1;
                            members.push((line,column as u16,own.to_owned(),name.to_owned(),is_proc,grammar));
                            continue;
                        }
                    }
                }
                if !(super::within_move_path(header,source)||(same_parent&&header==source_parent))||
                    !super::valid_move_path(header){continue;}
                let start=text.find(header).expect("trimmed substring");
                let point=start+header.rfind('/').expect("absolute path")+2;
                let Some(line)=u32::try_from(index+1).ok()else{limited=true;break;};
                if candidates.len()+members.len()+relatives.len()>=MAX_ROWS{limited=true;break;}
                candidates.push((line,point as u16,start+1,header.to_owned()));
            }
            if candidates.is_empty()&&members.is_empty()&&relatives.is_empty(){continue;}
            let f=match self.load(ctx,history,&path.to_string_lossy()){Ok(f)=>f,Err(_)=>{failed+=1;continue;}};
            if f.source!=data{failed+=1;continue;}
            diagnostics=diagnostics.saturating_add(f.errors);
            let source_hash=format!("{:x}",Sha256::digest(&data));
            for (line,column,own,name,is_proc,grammar) in members{
                let location=dm::Location{file:f.file,line,column};
                let owner_point=dm::Location{column:(own.rfind('/').unwrap_or(0)+2) as u16,..location};
                let macro_origin=[location,owner_point].iter().any(|point|
                    f.annotations.get_location(*point).any(|(_,a)|matches!(a,Annotation::MacroUse{..}|Annotation::MacroDefinition(_)|Annotation::ProcBody(..))));
                let (value,_)=resolve_point(f,tree,location,false);
                let identity=value.as_ref().and_then(symbol_id);
                let confirmed=grammar&&f.errors==0&&!macro_origin&&identity.is_some()&&
                    value.as_ref().is_some_and(|v|v["owner"].as_str()==Some(own.as_str())&&v["name"].as_str()==Some(name.as_str())&&
                        v["location"]["line"].as_u64()==Some(line as u64)&&
                        v["location"]["file"]==loc(&f.context,location)["file"]&&
                        if is_proc{v["kind"]=="proc"&&v["resolution"]=="procedure_declaration"}
                        else{v["kind"]=="var"&&v["resolution"]=="field_declaration"});
                member_total+=1;if confirmed{member_verified+=1;}
                let row=json!({"owner":own,"projectedOwner":format!("{}{}",destination,&own[source.len()..]),
                    "name":name,"kind":if is_proc{"procedure"}else{"field"},"memberSymbolId":identity,
                    "symbolId":type_id(&own),"location":loc(&f.context,dm::Location{column:1,..location}),
                    "sha256":source_hash,"status":if confirmed{"active_absolute_member"}else{"review_only"}});
                let size=row.to_string().len();
                if rows.len()+member_rows.len()+relative_rows.len()<MAX_ROWS&&size<=MAX_ROW_BYTES.saturating_sub(row_bytes){
                    member_rows.push(row);row_bytes+=size;
                }else{limited=true;}
            }
            let mut confirmed_headers=BTreeMap::<u32,String>::new();
            for (line,column,start,header) in candidates{
                let location=dm::Location{file:f.file,line,column};
                let mut tree_path=false;let mut type_path=false;let mut excluded_context=false;
                for (span,a) in f.annotations.get_location(location){
                    if span.start.file!=f.file||span.start>location||span.end<location{continue;}
                    match a{
                        Annotation::TreePath(true,parts) if span.start.line==line&&parts_path(parts)==header=>tree_path=true,
                        Annotation::TypePath(parts) if span.start.line==line&&parts.iter().all(|(op,_)|*op==PathOp::Slash)
                            &&format!("/{}",parts.iter().map(|(_,n)|n.as_str()).collect::<Vec<_>>().join("/"))==header=>type_path=true,
                        Annotation::ProcBody(..)|Annotation::ProcHeader(..)|Annotation::MacroUse{..}|Annotation::MacroDefinition(_)=>excluded_context=true,
                        _=>{}
                    }
                }
                let ty=tree.find(&header);
                let primary=ty.is_some_and(|t|!t.location.is_builtins()&&t.location.file==f.file&&t.location.line==line);
                let confirmed=ty.is_some()&&!excluded_context&&f.errors==0&&(tree_path||(primary&&type_path));
                if confirmed{confirmed_headers.insert(line,header.clone());}
                // The unchanged lexical parent is context only, never
                // a projected type row or an editable ancestor.
                if !super::within_move_path(&header,source){continue;}
                total+=1;
                if confirmed{verified+=1;if !primary{reopened+=1;}}
                let row=json!({"path":header,"projectedPath":format!("{}{}",destination,&header[source.len()..]),
                    "symbolId":type_id(&header),"location":loc(&f.context,dm::Location{column:start as u16,..location}),
                    "sha256":source_hash,"primaryDeclaration":primary,"status":if confirmed{"active_absolute_header"}else{"review_only"},
                    "treePathAnnotation":tree_path,"typePathAnnotation":type_path,"requiresReview":true});
                let size=row.to_string().len();
                if rows.len()+member_rows.len()+relative_rows.len()<MAX_ROWS&&size<=MAX_ROW_BYTES.saturating_sub(row_bytes){rows.push(row);row_bytes+=size;}
                else{limited=true;}
            }
            for (line,column,start,spelling,full,anchor,parent_line) in relatives{
                let location=dm::Location{file:f.file,line,column};
                let mut annotated=false;let mut excluded_context=false;
                for (span,a) in f.annotations.get_location(location){
                    if span.start.file!=f.file||span.start>location||span.end<location{continue;}
                    match a{
                        Annotation::TreePath(false,parts) if span.start.line==line&&parts_path(parts)==format!("/{spelling}")=>annotated=true,
                        Annotation::ProcBody(..)|Annotation::ProcHeader(..)|Annotation::MacroUse{..}|Annotation::MacroDefinition(_)=>excluded_context=true,
                        _=>{}
                    }
                }
                let anchored=confirmed_headers.get(&anchor).cloned();
                let parent=confirmed_headers.get(&parent_line);
                let status=if annotated&&!excluded_context&&f.errors==0&&
                    parent.is_some_and(|p|full==format!("{p}/{spelling}")){
                    match anchored.as_deref(){
                        Some(p) if super::within_move_path(p,source)=>"covered_by_absolute_ancestor",
                        Some(p) if same_parent&&p==source_parent&&full==source&&
                            parent_line==anchor&&spelling==source_leaf=>"active_relative_header",
                        Some(p) if same_parent&&p==source_parent&&full!=source&&
                            parent.is_some_and(|p|super::within_move_path(p,source))=>"covered_by_relative_ancestor",
                        _=>"review_only",
                    }
                }else{"review_only"};
                let primary=tree.find(&full).is_some_and(|t|!t.location.is_builtins()&&t.location.file==f.file&&t.location.line==line);
                relative_total+=1;
                if status!="review_only"{relative_verified+=1;confirmed_headers.insert(line,full.clone());}
                let row=json!({"path":full,"projectedPath":format!("{}{}",destination,&full[source.len()..]),
                    "symbolId":type_id(&full),"spelling":spelling,"replacementSpelling":if status=="active_relative_header"{Some(destination_leaf)}else{None},
                    "location":loc(&f.context,dm::Location{column:start as u16,..location}),
                    "sha256":source_hash,"primaryDeclaration":primary,"anchorLine":anchor,"anchorPath":anchored,
                    "parentLine":parent_line,"status":status});
                let size=row.to_string().len();
                if rows.len()+member_rows.len()+relative_rows.len()<MAX_ROWS&&size<=MAX_ROW_BYTES.saturating_sub(row_bytes){
                    relative_rows.push(row);row_bytes+=size;
                }else{limited=true;}
            }
        }
        let retained=rows.len();
        let member_retained=member_rows.len();
        Ok(json!({"status":"bounded_header_evidence","items":rows,"totalObserved":total,"retained":retained,
            "memberItems":member_rows,"memberTotalObserved":member_total,"memberVerified":member_verified,
            "memberOmittedRows":member_total-member_retained,
            "relativeOmittedRows":relative_total-relative_rows.len(),"relativeTotalObserved":relative_total,"relativeVerified":relative_verified,
            "relativeItems":relative_rows,
            "omittedRows":total-retained,"activeFiles":total_files,"scannedFiles":scanned,"failedFiles":failed,
            "excludedFiles":excluded,"bytesRead":bytes,"annotationDiagnostics":diagnostics,
            "priorityFiles":priority.len(),"priorityFilesScanned":priority_scanned,
            "priorityWork":priority_work,"priorityLimited":priority_limited,
            "activeAbsoluteHeaders":verified,"additionalActiveHeaders":reopened,
            "scanLimited":limited||scanned!=total_files||failed>0||excluded>0||diagnostics>0,
            "complete":false,"writesPerformed":false,"safeToApply":false,
            "coverage":"Exact standalone absolute type headers in up to 64 observed DM files, 16 MiB source and 128 retained rows. Reconciles active same-line tree-path annotations or original type location plus type-path annotation. Inactive, macro, complex or ambiguous text is review-only. Also observes explicit absolute members and simple uniformly space- or tab-indented relative headers under confirmed absolute ancestor headers. Also verifies direct relative roots under an unchanged absolute lexical parent when destination has the same parent; descendants may follow that relative root. Cross-parent relative relocation, repeated include contexts, macro provenance and all declaration reopenings are not covered. No edits."}))
    }

    pub(super) fn export_shard(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,q:&Value,
        offset:usize,limit:usize)->Result<Value,String>{
        let path=q["path"].as_str().ok_or("Missing source file")?;
        let input:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
        let counts_offset=input["countsOffset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let key=Path::new(path).canonicalize().map_err(|e|e.to_string())?;
        let hit=self.semantic_references.touch(&key);
        if !hit{
            self.load(ctx,history,path)?;
            let f=self.cached.as_ref().expect("loaded annotations");
            self.semantic_references.insert(f,tree,&mut self.access_index);
        }
        // Never export partial contents of an oversized negative-cache entry.
        // Do not count this as a targeted lookup fallback: no scan is run.
        let mut result=match self.semantic_references.files.back().and_then(|(_,s)|s.as_ref()){
            Some(shard)=>{
                let mut result=shard.export(offset,counts_offset,limit);
                if q["includeEditMetadata"].as_bool()==Some(true)&&offset==0&&counts_offset==0{
                    result["branchIncludes"]=json!(shard.branch_includes);
                }
                if q["includeDependencies"].as_bool()==Some(true)&&offset==0&&counts_offset==0{
                    result["dependencies"]=super::semantic_dependencies::references(ctx,tree,&key,shard.by_id.keys());
                }
                result
            },
            None=>json!({"format":"dm-mcp-reference-shard","formatVersion":1,"symbolIdVersion":1,
                "status":"oversized","complete":false,"semanticReuseAllowed":false,
                "uses":export_page(std::iter::empty::<Value>(),0,offset,limit),
                "candidateCounts":export_page(std::iter::empty::<Value>(),0,counts_offset,limit)}),
        };
        result["file"]=json!(path);
        result["cacheHit"]=json!(hit);
        result["semanticReferenceIndex"]=self.semantic_references.stats();
        result["coverage"]=json!("Read-only export of bounded resolved variable/local/parameter and absolute type-expression uses and candidate counts from the current worker. No procedure/macro reference export, complete reference guarantee, source fingerprint attestation, file writes or cache import. Use both page cursors and the response revision.");
        Ok(result)
    }
    pub(super) fn variable_type_references(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,q:&Value,
        target:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let kind=target["kind"].as_str().ok_or("Missing symbol kind")?;
        let name=target["name"].as_str().ok_or("Missing symbol name")?;
        let source=q["path"].as_str().ok_or("Missing source file")?;
        let input:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
        // Offset/limit are outside this payload. Keep the resolved identity
        // and full file selection in the key; never reuse across symbols.
        let key=json!({"source":source,"input":input,"symbol":target});
        if let Some(batch)=self.reference_batch.as_ref(){
            if batch.key==key{return Ok(batch.page(offset,limit,true));}
        }
        self.reference_batch=None;
        let mut files=vec![source.to_owned()];
        let mut project_page=Value::Null;
        if let Some(file_offset)=input["projectFileOffset"].as_u64(){
            if !matches!(kind,"var"|"type"){return Err("Project file batches are supported only for fields and types".into());}
            if input["referenceFiles"].as_array().is_some_and(|a|!a.is_empty()){
                return Err("Project file batches and explicit reference files are mutually exclusive".into());
            }
            let root=Path::new(input["projectRoot"].as_str().ok_or("Missing project root")?)
                .canonicalize().map_err(|e|e.to_string())?;
            let file_limit=input["projectFileLimit"].as_u64().unwrap_or(16).clamp(1,16) as usize;
            let mut active=std::collections::BTreeSet::new();
            let mut excluded=0usize;
            ctx.files().for_each(|path|{
                if !path.extension().and_then(|e|e.to_str()).is_some_and(|e|e.eq_ignore_ascii_case("dm")){return;}
                match path.canonicalize(){
                    Ok(p) if p.starts_with(&root)=>{active.insert(p);},
                    _=>{excluded+=1;}
                }
            });
            if active.len()>50_000{return Err("Active project file capacity exceeded".into());}
            let total=active.len();
            let start=(file_offset.min(total as u64)) as usize;
            files=active.into_iter().skip(start).take(file_limit).map(|p|p.to_string_lossy().into_owned()).collect();
            let next=start+files.len();
            project_page=json!({"total":total,"offset":start,"returned":files.len(),
                "nextOffset":if next<total{Some(next)}else{None},"excluded":excluded,"files":files});
        }
        if let Some(extra)=input["referenceFiles"].as_array(){
            if extra.len()>15{return Err("At most 15 additional reference files".into());}
            if matches!(kind,"local"|"parameter")&&!extra.is_empty(){
                return Err("Local and parameter references are scoped to their source file".into());
            }
            for file in extra{files.push(file.as_str().ok_or("Invalid reference file")?.to_owned());}
        }
        let mut visited=std::collections::BTreeSet::new();
        let mut matches=Vec::new();
        let mut skipped=Vec::new();
        let mut diagnostics=0usize;
        let mut examined=0usize;
        let mut unresolved=0usize;
        let mut access_truncated=false;
        let mut indexed_files=0usize;
        let mut fallback_files=0usize;
        let identity=symbol_id(target);
        let selector=match kind{"type"=>REF_TYPE,"var"=>REF_FIELD,_=>REF_LEXICAL};
        let loads_before=self.annotation_loads;
        let mut annotation_free_files=0usize;
        for path in files{
            let canonical=match Path::new(&path).canonicalize(){
                Ok(p)=>p,
                Err(error)=>{skipped.push(json!({"file":path,"error":error.to_string()}));continue;}
            };
            if !visited.insert(canonical.clone()){continue;}
            let hit=self.semantic_references.touch(&canonical);
            if !hit{
                if let Err(error)=self.load(ctx,history,&path){
                    visited.remove(&canonical);
                    skipped.push(json!({"file":path,"error":error}));continue;
                }
                let f=self.cached.as_ref().expect("loaded annotations");
                self.semantic_references.insert(f,tree,&mut self.access_index);
            }
            if let Some(shard)=self.semantic_references.current(){
                indexed_files+=1;
                if hit{annotation_free_files+=1;}
                diagnostics=diagnostics.saturating_add(shard.annotation_errors);
                let counts=shard.counts.get(&(name.to_owned(),selector)).copied().unwrap_or_default();
                examined+=counts.examined;
                unresolved+=counts.unresolved;
                if examined>20_000{return Err("Reference candidate capacity exceeded; narrow the file batch".into());}
                if kind!="type"&&counts.examined>0{access_truncated|=shard.access_truncated;}
                if let Some(uses)=identity.as_ref().and_then(|id|shard.by_id.get(id)){
                    for site in uses.iter().filter(|site|site.selectors&selector!=0){
                        let point=|(line,column)|json!({"file":shard.source_file,"line":line,"column":column});
                        matches.push(json!({"location":point(site.start),
                            "range":{"start":point(site.start),"endInclusive":point(site.end)},
                            "kind":if kind=="type"{"type_use"}else{"variable_use"},
                            "access":if kind=="type"{"unknown"}else{site.access},
                            "resolution":site.resolution}));
                    }
                }
                continue;
            }
            // Oversized files use the previous targeted scan. Never serve
            // a partially constructed shard as if it were exhaustive.
            fallback_files+=1;
            if let Err(error)=self.load(ctx,history,&path){
                visited.remove(&canonical);
                skipped.push(json!({"file":path,"error":error}));continue;
            }
            let f=self.cached.as_ref().expect("loaded annotations");
            diagnostics=diagnostics.saturating_add(f.errors);
            let start=dm::Location{file:f.file,line:1,column:1};
            let end=dm::Location{file:f.file,line:u32::MAX,column:u16::MAX};
            let mut candidates=std::collections::BTreeSet::new();
            for (span,a) in f.annotations.get_range(start..end){
                if span.start.file!=f.file||span.end.file!=f.file{continue;}
                let relevant=match a{
                    Annotation::UnscopedVar(n) if kind!="type"=>n.as_str()==name,
                    Annotation::ScopedVar(_,n) if kind=="var"=>n.as_str()==name,
                    Annotation::TypePathVar(_,n) if kind=="var"=>n.as_str()==name,
                    Annotation::TypePath(parts) if kind=="type"=>parts.iter().all(|(op,_)|*op==PathOp::Slash)
                        &&parts.nameof()==Some(name),
                    _=>false,
                };
                if relevant{
                    candidates.insert((span.start,span.end));
                    if candidates.len()>20_000{return Err("Reference candidate capacity exceeded; narrow the file batch".into());}
                }
            }
            examined+=candidates.len();
            if examined>20_000{return Err("Reference candidate capacity exceeded; narrow the file batch".into());}
            let empty=super::call_analysis::AccessSites::new();
            let (accesses,truncated)=if kind=="type"||candidates.is_empty(){(&empty,false)}
                else{self.access_index.query(tree,f.file,name)};
            access_truncated|=truncated;
            for (start,end) in candidates{
                let (resolved,_)=resolve_point(f,tree,start,false);
                if let Some(other)=resolved{
                    if same_symbol(target,&other){
                        matches.push(json!({"location":loc(&f.context,start),
                            "range":{"start":loc(&f.context,start),"endInclusive":loc(&f.context,end)},
                            "kind":if kind=="type"{"type_use"}else{"variable_use"},
                            "access":if kind=="type"{"unknown"}else{classify_access(f,start,name,accesses)},
                            "resolution":other["resolution"]}));
                    }
                }else{unresolved+=1;}
            }
        }
        matches.sort_by(|a,b|a["location"]["file"].as_str().cmp(&b["location"]["file"].as_str())
            .then_with(||a["location"]["line"].as_u64().cmp(&b["location"]["line"].as_u64()))
            .then_with(||a["location"]["column"].as_u64().cmp(&b["location"]["column"].as_u64())));
        matches.dedup_by(|a,b|a["location"]==b["location"]);
        let mut counts=[0usize;4];
        let mut serialized_bytes=0usize;
        for row in &matches{
            counts[match row["access"].as_str(){Some("read")=>0,Some("write")=>1,Some("read_write")=>2,_=>3}]+=1;
            serialized_bytes=serialized_bytes.saturating_add(row.to_string().len());
        }
        let mut result=json!({"status":"scoped_symbol_uses",
            "accessCounts":{"read":counts[0],"write":counts[1],"read_write":counts[2],"unknown":counts[3]},
            "accessCoverage":"AST expression roles for resolved source tokens: reads, direct assignments, compound assignments and increments. Unmatched, dynamic or ambiguous tokens remain unknown; no alias or container mutation analysis.",
            "accessScanTruncated":access_truncated,"accessIndex":self.access_index.stats(),
            "semanticReferenceIndex":self.semantic_references.stats(),
            "indexedFiles":indexed_files,"fallbackFiles":fallback_files,
            "annotationFreeFiles":annotation_free_files,"referenceScanAnnotationLoads":self.annotation_loads-loads_before,
            "annotationLoads":self.annotation_loads});
        result["symbol"]=target.clone();
        result["scope"]=json!(if !project_page.is_null(){"project_file_batch"}else if matches!(kind,"local"|"parameter"){"source_file_lexical"}else{"explicit_files"});
        if !project_page.is_null(){result["projectFiles"]=project_page;}
        result["scannedFiles"]=json!(visited.len());
        result["skippedFiles"]=json!(skipped);
        result["examinedCandidates"]=json!(examined);
        result["unresolvedCandidates"]=json!(unresolved);
        result["annotationDiagnostics"]=json!(diagnostics);
        result["complete"]=json!(false);
        result["coverage"]=json!("Resolved use-site annotations in the source file, explicit files or one bounded active project file batch. Declaration identities distinguish shadowing and inherited values. Local scope starts are approximate declaration locations. Bounded revision-local semantic file shards; oversized files fall back to targeted resolution. No exhaustive whole-project index, complete access classification, dynamic access or safe rename guarantee. Type uses cover absolute type expressions only.");
        serialized_bytes=serialized_bytes.saturating_add(key.to_string().len()).saturating_add(result.to_string().len());
        let batch=ReferenceBatch{key,rows:matches,metadata:result,bytes:serialized_bytes};
        let answer=batch.page(offset,limit,false);
        if serialized_bytes<=4*1024*1024{self.reference_batch=Some(batch);}
        Ok(answer)
    }
    // Parse only a bounded physical same-line invocation following an
    // observed macro name. This is syntax evidence, not an expansion trace:
    // object-like macros followed by parentheses may also match.
    fn macro_argument_ranges(line:&str,start:usize,name:&str)->Option<(usize,Vec<(usize,usize)>)>{
        if !line.is_ascii()||line.len()>2048||name.is_empty(){return None;}
        let b=line.as_bytes();
        let ident=|v:u8|v.is_ascii_alphanumeric()||v==b'_';
        if start>0&&ident(*b.get(start-1)?){return None;}
        let tail=line.get(start..)?.strip_prefix(name)?;
        if tail.as_bytes().first().is_some_and(|v|ident(*v)){return None;}
        let mut i=start+name.len();
        while b.get(i).is_some_and(|v|matches!(*v,b' '|b'\t')){i+=1;}
        if b.get(i)!=Some(&b'('){return None;}
        let mut stack=vec![b')'];
        i+=1;
        let mut arg_start=i;
        let mut args=Vec::new();
        let trim=|mut a:usize,mut z:usize|{
            while a<z&&matches!(b[a],b' '|b'\t'){a+=1;}
            while z>a&&matches!(b[z-1],b' '|b'\t'){z-=1;}
            (a,z)
        };
        while i<b.len(){
            let ch=b[i];
            if matches!(ch,b'"'|b'\''|b'\\'|b'#'|b'{'|b'}')||
                (ch==b'/'&&matches!(b.get(i+1),Some(b'/')|Some(b'*'))){return None;}
            match ch{
                b'('=>stack.push(b')'),
                b')'=>{
                    if stack.pop()!=Some(ch){return None;}
                    if stack.is_empty(){
                        if args.len()>=32{return None;}
                        args.push(trim(arg_start,i));
                        return Some((i+1,args));
                    }
                }
                b',' if stack.len()==1=>{
                    if args.len()>=31{return None;}
                    args.push(trim(arg_start,i));
                    arg_start=i+1;
                }
                _=>{}
            }
            if stack.len()>16{return None;}
            i+=1;
        }
        None
    }

    // Evidence only: the branch preprocessor annotates observed macro
    // use/definition spans but does not expose a complete expansion trace.
    fn source_origin(f:&FileAnnotations,point:&Value,sha256:&str,pp:&super::preprocessor_index::PreprocessorIndex)->Result<Value,String>{
        let line=point["line"].as_u64().filter(|n|*n>0&&*n<=u32::MAX as u64).ok_or("Invalid line")? as u32;
        let start=point["startColumn"].as_u64().filter(|n|*n>0&&*n<=u16::MAX as u64).ok_or("Invalid startColumn")? as u16;
        let end=point["endColumnExclusive"].as_u64().filter(|n|*n>start as u64&&*n<=u16::MAX as u64).ok_or("Invalid endColumnExclusive")? as u16;
        if end-start>2048{return Err("Origin range exceeds 2048 bytes".into());}
        let index=(line-1) as usize;
        let begin=*f.line_starts.get(index).ok_or("Invalid source line")?;
        let limit=f.line_starts.get(index+1).copied().unwrap_or(f.source.len());
        let physical=std::str::from_utf8(&f.source[begin..limit]).map_err(|_|"Invalid UTF-8 source line")?.trim_end_matches(['\r','\n']);
        if !physical.is_ascii()||end as usize-1>physical.len(){return Err("Expected ASCII source range inside one physical line".into());}
        let left=dm::Location{file:f.file,line,column:start};
        let right=dm::Location{file:f.file,line,column:end-1};
        let mut overlaps=Vec::new();let mut inspected=0usize;let mut limited=false;let mut bytes=0usize;
        // Query each byte so containing annotations as well as annotations
        // beginning inside the requested interval are considered. Bound
        // work even for deeply nested generated annotations.
        for column in start..end{
            for (span,a) in f.annotations.get_location(dm::Location{column,..left}){
                if inspected>=16384{limited=true;break;}
                inspected+=1;
                if span.start.file!=f.file||span.end.file!=f.file||span.end<left||span.start>right{continue;}
                let (kind,name,definition)=match a{
                    Annotation::MacroUse{name,definition_location,..}=>("macro_use",name.to_string(),source_location(&f.context,*definition_location)),
                    Annotation::MacroDefinition(name)=>("macro_definition",name.to_string(),loc(&f.context,span.start)),
                    _=>continue
                };
                let row=json!({"kind":kind,"name":name,"definition":definition,
                    "range":{"start":loc(&f.context,span.start),"endInclusive":loc(&f.context,span.end)}});
                if overlaps.contains(&row){continue;}
                let size=row.to_string().len();
                if overlaps.len()>=64||bytes+size>32768{limited=true;break;}
                bytes+=size;overlaps.push(row);
            }
            if limited{break;}
        }
        // Inspect same-line macro name annotations even when the requested
        // physical token lies beyond the annotation's own span.
        let mut argument_overlaps=Vec::new();
        let mut invocation_limited=physical.len()>2048;
        let mut invocation_inspected=0usize;
        let mut invocation_bytes=0usize;
        if !invocation_limited{
            let line_start=dm::Location{column:1,..left};
            let line_end=dm::Location{column:(physical.len()+1) as u16,..left};
            for (span,a) in f.annotations.get_range(line_start..line_end){
                if invocation_inspected>=16384{invocation_limited=true;break;}
                invocation_inspected+=1;
                let Annotation::MacroUse{name,definition_location,..}=a else{continue;};
                if span.start.file!=f.file||span.start.line!=line||span.start.column==0{continue;}
                let name_start=span.start.column as usize-1;
                let Some((call_end,args))=Self::macro_argument_ranges(physical,name_start,name.as_str()) else{continue;};
                let argument_count=args.len();
                // The pinned preprocessor splits on commas at parenthesis
                // depth zero only; bracket-containing invocations use the
                // same physical slots as the preprocessor token stream.
                for (argument_index,(a,z)) in args.into_iter().enumerate(){
                    if a>=z||a>=end as usize-1||z<=start as usize-1{continue;}
                    let row=json!({"name":name,"definition":source_location(&f.context,*definition_location),
                        "kind":"physical_macro_argument_candidate","argumentIndex":argument_index,
                        "invocationStartColumn":name_start+1,"invocationEndColumnExclusive":call_end+1,
                        "argumentStartColumn":a+1,"argumentEndColumnExclusive":z+1,
                        "argumentText":&physical[a..z],"expansionVerified":false,
                        "parameterEvidence":pp.argument_parameter_evidence(name.as_str(),*definition_location,
                            argument_index,argument_count)});
                    if argument_overlaps.contains(&row){continue;}
                    let size=row.to_string().len();
                    if argument_overlaps.len()>=16||invocation_bytes+size>16384{invocation_limited=true;break;}
                    invocation_bytes+=size;argument_overlaps.push(row);
                }
                if invocation_limited{break;}
            }
        }
        let status=if limited||invocation_limited||f.errors>0{"incomplete"}else if !overlaps.is_empty(){"macro_overlap_observed"}
            else if !argument_overlaps.is_empty(){"macro_argument_overlap_observed"}else{"no_macro_overlap_observed"};
        Ok(json!({"status":status,"line":line,"startColumn":start,"endColumnExclusive":end,
            "sourceText":&physical[start as usize-1..end as usize-1],"sha256":sha256,
            "macroOverlaps":overlaps,"annotationsInspected":inspected,"scanLimited":limited,
            "macroArgumentOverlaps":argument_overlaps,"invocationScanLimited":invocation_limited,
            "invocationAnnotationsInspected":invocation_inspected,
            "annotationDiagnostics":f.errors,"branchIncludes":f.branch_includes,
            "complete":false,"preprocessorOriginVerified":false,"safeToApply":false,
            "coverage":"Bounded active macro annotation overlaps and physical same-line argument candidates. Historical definition/parameter candidates are reported when exact location and supported slot grammar match. No expansion token mapping, inactive branch coverage, or proof of direct physical token origin."}))
    }

    pub(super) fn query(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,q:&Value,offset:usize,limit:usize,pp:&super::preprocessor_index::PreprocessorIndex)->Result<Value,String>{
        let path=q["path"].as_str().ok_or("Missing source file")?;
        let f=self.load(ctx,history,path)?;
        let ctx=&f.context;
        if q["method"]=="native_document"{
            let options:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
            let include_locals=options["includeLocals"].as_bool().unwrap_or(false);
            let declared_only=options["declaredOnly"].as_bool().unwrap_or(false);
            let compact=options["compact"].as_bool().unwrap_or(false);
            let kinds=options["kinds"].as_array();
            let start=dm::Location{file:f.file,line:1,column:1};
            let end=dm::Location{file:f.file,line:u32::MAX,column:u16::MAX};
            let mut rows=Vec::new();
            for (span,a) in f.annotations.get_range(start..end){
                if span.start.file!=f.file||span.end.file!=f.file{continue;}
                let (kind,name,path)=match a{
                    Annotation::TreeBlock(p) if !p.is_empty()=>("type",p.last().unwrap().to_string(),Some(parts_path(p))),
                    Annotation::Variable(p) if !p.is_empty()=>("var",p.last().unwrap().to_string(),Some(parts_path(p))),
                    Annotation::ProcHeader(p,_) if !p.is_empty()=>("proc",p.last().unwrap().to_string(),Some(parts_path(p))),
                    Annotation::LocalVarScope(_,name)=>("local",name.to_string(),None),
                    Annotation::MacroDefinition(name)=>("macro",name.to_string(),None),
                    _=>continue
                };
                if kind=="local"&&!include_locals{continue;}
                if kinds.is_some_and(|ks|!ks.iter().any(|k|k.as_str()==Some(kind))){continue;}
                let symbol_id=document_symbol_id(ctx,tree,f,span.start,span.end,a);
                let owner_path=match a{
                    Annotation::Variable(p)=>document_var_owner(tree,f,span.start,span.end,p).map(|t|owner(t).to_owned()),
                    Annotation::ProcHeader(p,_)=>proc_owner(tree,p).map(|(t,_)|owner(t).to_owned()),
                    _=>None,
                };
                if declared_only&&matches!(kind,"var"|"proc")&&symbol_id.is_none(){continue;}
                let path=if kind=="var"||kind=="proc"{owner_path.clone()}else{path};
                rows.push((span.start,span.end,kind,name,path,symbol_id,owner_path));
            }
            rows.sort();rows.dedup();
            let total=rows.len();let start=offset.min(total);let mut bytes=0;
            let items:Vec<_>=rows.into_iter().skip(start).take(limit).map(|(a,b,kind,name,path,symbol_id,owner_path)|{
                let mut row=json!({"kind":kind,"name":name,"path":path,"owner":owner_path,"symbolId":symbol_id,"location":loc(ctx,a)});
                if compact{row["endLine"]=json!(b.line);}
                else{row["range"]=json!({"start":loc(ctx,a),"endInclusive":loc(ctx,b)});}
                row
            }).take_while(|v|{bytes+=v.to_string().len();bytes<=80_000}).collect();
            let next=start+items.len();
            return Ok(json!({"file":path,"total":total,"offset":start,"returned":items.len(),
                "nextOffset":if next<total&&next>start{Some(next)}else{None},"oversizedItem":next==start&&start<total,
                "items":items,"annotationCount":f.annotations.len(),"annotationDiagnostics":f.errors,
                "annotationDiagnosticItems":if options["includeDiagnostics"].as_bool().unwrap_or(false){Some(&f.diagnostic_items)}else{None},
                "annotationDiagnosticsTruncated":f.errors>f.diagnostic_items.len(),
                "coverage":"Active-branch source annotations; locals opt-in. Member paths are verified object-tree owners where available, not declaration syntax. declaredOnly excludes unresolved member annotations; reopened type blocks may still appear. Branch diagnostics are distinct from full project parse errors."}));
        }
        let point:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
        if q["method"]=="native_source_origin"{
            let sha256=format!("{:x}",Sha256::digest(&f.source));
            if let Some(ranges)=point.get("ranges"){
                let ranges=ranges.as_array().filter(|v|!v.is_empty()&&v.len()<=8)
                    .ok_or("Expected 1..8 source ranges")?;
                let mut items=Vec::with_capacity(ranges.len());
                let mut bytes=0usize;
                for range in ranges{
                    let row=Self::source_origin(f,range,&sha256,pp)?;
                    bytes+=row.to_string().len();
                    if bytes>256*1024{return Err("Source origin batch exceeds response budget".into());}
                    items.push(row);
                }
                return Ok(json!({"file":path,"sha256":sha256,"items":items,
                    "returned":items.len(),"annotationDiagnostics":f.errors,"complete":false,"preprocessorOriginVerified":false,"safeToApply":false}));
            }
            let mut result=Self::source_origin(f,&point,&sha256,pp)?;
            result["file"]=json!(path);
            return Ok(result);
        }
        let line=point["line"].as_u64().filter(|n|*n>0&&*n<=u32::MAX as u64).ok_or("Invalid line")? as u32;
        let column=point["column"].as_u64().filter(|n|*n>0&&*n<=u16::MAX as u64).ok_or("Invalid column")? as u16;
        let location=dm::Location{file:f.file,line,column};
        let (mut target,recognized)=resolve_point(f,tree,location,q["method"]=="native_hover");
        let identity=target.as_ref().and_then(symbol_id);
        if let Some(expected)=point["expectedSymbolId"].as_str(){
            if identity.as_deref()!=Some(expected){return Err("Symbol identity changed or could not be verified; resolve the symbol again".into());}
        }
        if let Some(v)=target.as_mut(){
            v["symbolId"]=json!(identity);
            if let Some(id)=identity.as_ref(){
                v["symbolHandle"]=json!(json!({"version":1,"symbolId":id,"file":path,"line":line,"column":column}).to_string());
            }else{v["symbolHandle"]=Value::Null;}
        }
        let lexical_conflicts=if q["method"]=="native_rename_conflicts"{
            target.as_ref().and_then(|v|{
                let new_name=point["newName"].as_str().unwrap_or("");
                let mut scope=match v["kind"].as_str(){
                    Some("parameter")=>parameter_rename_conflicts(f,tree,location,v,new_name),
                    Some("local")=>local_rename_conflicts(f,tree,location,v,new_name),
                    _=>return None,
                };
                scope["captureEvidence"]=rename_capture_evidence(f,tree,location,v,&scope,new_name);
                Some(scope)
            })
        }else{None};
        let status=if target.is_some(){"resolved_candidate"}else if recognized{"unresolved"}else{"unsupported_position"};
        Ok(json!({"file":path,"line":line,"column":column,"status":status,"total":target.is_some() as usize,
            "items":target.into_iter().collect::<Vec<_>>(),"lexicalConflicts":lexical_conflicts,"annotationDiagnostics":f.errors,
            "coverage":"Active-branch parser annotations. Static candidates are not runtime dispatch targets. Checked same-line dot chains use declared field types; dynamic colon, complex receivers, relative paths and unsupported positions may be unresolved; no textual name guessing."}))
    }
}
