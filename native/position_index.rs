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

struct FileAnnotations {
    file:dm::FileId,
    context:dm::Context,
    annotations:AnnotationTree,
    key:PathBuf,
    errors:usize,
}
#[derive(Default)]
pub(super) struct PositionIndex {cached:Option<FileAnnotations>}
fn source_location(ctx:&dm::Context,l:dm::Location)->Value{
    if l.is_builtins()||l.file==dm::FileId::UNKNOWN{Value::Null}else{loc(ctx,l)}
}
fn owner(t:TypeRef)->&str{if t.is_root(){"/"}else{t.get().path.as_str()}}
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
fn resolve_var<'a>(mut ty:TypeRef<'a>,name:&str)->Option<(TypeRef<'a>,dm::Location)>{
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
fn resolve_point(f:&FileAnnotations,tree:&ObjectTree,location:dm::Location,hover:bool)->(Option<Value>,bool){
    let ctx=&f.context;
        let mut at:Vec<_>=f.annotations.get_location(location).filter(|(s,_)|s.start.file==f.file&&s.end.file==f.file&&s.start<=location&&location<=s.end).collect();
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
        let active_proc=current.as_ref().and_then(|(ty,name)|ty.iter_self_procs().filter(|p|p.name()==name.as_str())
            .find(|p|p.get().body_range.as_ref().is_some_and(|range|range.start.file==f.file&&range.start<=location&&location<=range.end)));
        let mut target=None;
        let mut recognized=false;
        for (_,a) in &at{
            match a{
                Annotation::MacroUse{name,definition_location,docs}=>{
                    target=Some(json!({"kind":"macro","name":name,"location":source_location(ctx,*definition_location),"resolution":"preprocessor_definition"}));
                    if hover {if let (Some(v),Some(d))=(target.as_mut(),docs.as_ref()){v["documentation"]=json!(bounded(&d.text(),8000));}}
                    recognized=true;break;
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
                    // Explicit src/global and declared receiver types. Do not
                    // guess dynamic receiver types or call-return chains.
                    let receiver=if priors.len()!=1{None}else{match priors[0].as_str(){
                        "src"=>Some(ty),"global"=>Some(tree.root()),"usr"=>tree.find("/mob"),
                        first=>{
                            if let Some((_,Annotation::LocalVarScope(v,_)))=at.iter().find(|(_,a)|matches!(a,Annotation::LocalVarScope(_,n) if n.as_str()==first)){
                                if v.type_path.is_empty(){None}else{tree.type_by_path(v.type_path.iter())}
                            }else if let Some(p)=active_proc.and_then(|p|p.get().parameters.iter().find(|p|p.name.as_str()==first)){
                                if p.var_type.type_path.is_empty(){None}else{tree.type_by_path(p.var_type.type_path.iter())}
                            }else if current.is_none()||active_proc.is_some(){
                                ty.get_var_declaration(first).and_then(|v|{
                                    let v=v.get();
                                    if v.var_type.type_path.is_empty(){None}else{tree.type_by_path(v.var_type.type_path.iter())}
                                })
                            }else{None}
                        }
                    }};
                    target=receiver.and_then(|r|if is_call{r.get_proc(name.as_str()).map(|p|{let mut v=proc_value(ctx,p,"static_candidate");v["receiverType"]=json!(owner(r));v})}
                        else{resolve_var(r,name.as_str()).map(|(t,l)|var_value(ctx,t,name.as_str(),l,"static_candidate"))});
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
                Annotation::TreePath(true,parts)=>{
                    recognized=true;target=type_for(tree,parts).map(|t|type_value(ctx,t));break;
                }
                _=>{}
            }
        }
        if hover {if let Some(v)=target.as_mut(){enrich_hover(tree,v);}}
    (target,recognized)
}
// Compare semantic identity, not text alone. For inherited field values,
// prefer the declaration identity and keep effective value location separate.
fn same_symbol(a:&Value,b:&Value)->bool{
    if a["kind"]!=b["kind"]||a["name"]!=b["name"]{return false;}
    match a["kind"].as_str().unwrap_or(""){
        "type"=>a["owner"]==b["owner"],
        "var"=>{
            let da=&a["declarationLocation"];let db=&b["declarationLocation"];
            if !da.is_null()&&!db.is_null(){da==db}
            else{!a["location"].is_null()&&a["location"]==b["location"]&&a["owner"]==b["owner"]}
        }
        "local"|"parameter"=>!a["location"].is_null()&&a["location"]==b["location"],
        _=>false
    }
}
impl PositionIndex{
    fn load<'a>(&'a mut self,ctx:&dm::Context,history:&DefineHistory,path:&str)->Result<&'a FileAnnotations,String>{
        let requested=Path::new(path).canonicalize().map_err(|e|e.to_string())?;
        if self.cached.as_ref().is_some_and(|c|c.key==requested){return Ok(self.cached.as_ref().unwrap());}
        let mut known=None;
        // Only files seen by this DME are annotated; never invent macro context
        // for inactive/unincluded sources.
        ctx.files().for_each(|p|{
            if known.is_none()&&p.file_name()==requested.file_name()&&p.canonicalize().ok().as_ref()==Some(&requested){
                known=Some(p.to_owned());
            }
        });
        // Windows file name comparisons can differ in case.
        if known.is_none()&&cfg!(windows){
            ctx.files().for_each(|p|{
                if known.is_none()&&p.file_name().and_then(|n|n.to_str()).zip(requested.file_name().and_then(|n|n.to_str()))
                    .is_some_and(|(a,b)|a.eq_ignore_ascii_case(b))&&p.canonicalize().ok().as_ref()==Some(&requested){known=Some(p.to_owned());}
            });
        }
        let known=known.ok_or("File not observed in active DME; no reliable annotation context")?;
        let file=ctx.files().get_id(&known).ok_or("Unknown source file ID")?;
        let mut bytes=Vec::new();
        std::fs::File::open(&requested).map_err(|e|e.to_string())?.take(4*1024*1024+1).read_to_end(&mut bytes).map_err(|e|e.to_string())?;
        if bytes.len()>4*1024*1024{return Err("Position source exceeds 4 MiB".into());}
        // Clone the diagnostics context so a branch parse cannot change the
        // shared semantic diagnostics. Existing file IDs remain identical.
        let branch_ctx=ctx.clone();
        let before=branch_ctx.errors().len();
        let mut pp=history.branch_at_file(file,&branch_ctx);
        let id=pp.push_file(known,std::io::Cursor::new(bytes)).map_err(|e|e.to_string())?;
        pp.enable_annotations();
        let mut annotations=AnnotationTree::default();
        dm::Parser::new(&branch_ctx,&mut pp).parse_annotations_only(&mut annotations);
        annotations.merge(pp.take_annotations().unwrap_or_default());
        drop(pp);
        let errors=branch_ctx.errors().len().saturating_sub(before);
        self.cached=Some(FileAnnotations{file:id,context:branch_ctx,annotations,key:requested,errors});
        Ok(self.cached.as_ref().unwrap())
    }
    pub(super) fn variable_type_references(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,q:&Value,
        target:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let kind=target["kind"].as_str().ok_or("Missing symbol kind")?;
        let name=target["name"].as_str().ok_or("Missing symbol name")?;
        let source=q["path"].as_str().ok_or("Missing source file")?;
        let input:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
        let mut files=vec![source.to_owned()];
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
        for path in files{
            let f=match self.load(ctx,history,&path){
                Ok(f)=>f,
                Err(error)=>{skipped.push(json!({"file":path,"error":error}));continue;}
            };
            if !visited.insert(f.key.clone()){continue;}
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
            for (start,end) in candidates{
                let (resolved,_)=resolve_point(f,tree,start,false);
                if let Some(other)=resolved{
                    if same_symbol(target,&other){
                        matches.push(json!({"location":loc(&f.context,start),
                            "range":{"start":loc(&f.context,start),"endInclusive":loc(&f.context,end)},
                            "kind":if kind=="type"{"type_use"}else{"variable_use"},
                            "access":"unknown","resolution":other["resolution"]}));
                    }
                }else{unresolved+=1;}
            }
        }
        matches.sort_by(|a,b|a["location"]["file"].as_str().cmp(&b["location"]["file"].as_str())
            .then_with(||a["location"]["line"].as_u64().cmp(&b["location"]["line"].as_u64()))
            .then_with(||a["location"]["column"].as_u64().cmp(&b["location"]["column"].as_u64())));
        matches.dedup_by(|a,b|a["location"]==b["location"]);
        let mut result=super::page(matches,offset,limit);
        result["status"]=json!("scoped_symbol_uses");
        result["symbol"]=target.clone();
        result["scope"]=json!(if matches!(kind,"local"|"parameter"){"source_file_lexical"}else{"explicit_files"});
        result["scannedFiles"]=json!(visited.len());
        result["skippedFiles"]=json!(skipped);
        result["examinedCandidates"]=json!(examined);
        result["unresolvedCandidates"]=json!(unresolved);
        result["annotationDiagnostics"]=json!(diagnostics);
        result["complete"]=json!(false);
        result["coverage"]=json!("Resolved use-site annotations in the source file and explicitly selected active DME files only. Declaration identities distinguish shadowing and inherited values. Local scope starts are approximate declaration locations. No whole-project variable/type index, read/write classification, dynamic access or safe rename guarantee. Type uses cover absolute type expressions only.");
        Ok(result)
    }
    pub(super) fn query(&mut self,ctx:&dm::Context,tree:&ObjectTree,history:&DefineHistory,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let path=q["path"].as_str().ok_or("Missing source file")?;
        let f=self.load(ctx,history,path)?;
        let ctx=&f.context;
        if q["method"]=="native_document"{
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
                rows.push((span.start,span.end,kind,name,path));
            }
            rows.sort();rows.dedup();
            let total=rows.len();let start=offset.min(total);let mut bytes=0;
            let items:Vec<_>=rows.into_iter().skip(start).take(limit).map(|(a,b,kind,name,path)|json!({
                "kind":kind,"name":name,"path":path,"location":loc(ctx,a),"range":{"start":loc(ctx,a),"endInclusive":loc(ctx,b)}
            })).take_while(|v|{bytes+=v.to_string().len();bytes<=80_000}).collect();
            let next=start+items.len();
            return Ok(json!({"file":path,"total":total,"offset":start,"returned":items.len(),
                "nextOffset":if next<total&&next>start{Some(next)}else{None},"oversizedItem":next==start&&start<total,
                "items":items,"annotationCount":f.annotations.len(),"annotationDiagnostics":f.errors,
                "coverage":"Flat source annotations for active preprocessor branch; ranges are inclusive. Tree blocks and var paths reflect syntactic annotations."}));
        }
        let point:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
        let line=point["line"].as_u64().filter(|n|*n>0&&*n<=u32::MAX as u64).ok_or("Invalid line")? as u32;
        let column=point["column"].as_u64().filter(|n|*n>0&&*n<=u16::MAX as u64).ok_or("Invalid column")? as u16;
        let location=dm::Location{file:f.file,line,column};
        let (target,recognized)=resolve_point(f,tree,location,q["method"]=="native_hover");
        let status=if target.is_some(){"resolved_candidate"}else if recognized{"unresolved"}else{"unsupported_position"};
        Ok(json!({"file":path,"line":line,"column":column,"status":status,"total":target.is_some() as usize,
            "items":target.into_iter().collect::<Vec<_>>(),"annotationDiagnostics":f.errors,
            "coverage":"Active-branch parser annotations. Static candidates are not runtime dispatch targets. Dynamic/complex receivers, relative paths and unsupported positions may be unresolved; no textual name guessing."}))
    }
}
