// SPDX-License-Identifier: GPL-3.0-or-later
// Built as an example inside the pinned SpacemanDMM workspace.
mod call_analysis;
mod control_flow;
mod semantic_ir;
mod preprocessor_index;
mod diagnostics;
mod checker_reverse;
mod constant_format;
mod constant_values;
mod resource_index;
mod type_constant_paths;
mod navigation;
mod position_index;
mod semantic_dependencies;
mod edit_fingerprints;
use dreammaker as dm;
use dm::objtree::{ObjectTree, TypeRef};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashSet};
use std::io::{self, BufRead, Write};
use std::path::Path;

fn loc(ctx: &dm::Context, l: dm::Location) -> Value {
    let file = if l.file == dm::FileId::UNKNOWN { "(unknown)".to_owned() }
        else { ctx.file_path(l.file).to_string_lossy().into_owned() };
    json!({"file":file,"line":l.line,"column":l.column})
}
fn chain(ty: TypeRef<'_>) -> Result<Vec<TypeRef<'_>>, String> {
    let mut list = Vec::new();
    let mut seen = HashSet::new();
    let mut current = Some(ty);
    while let Some(t) = current {
        if t.is_root() { break; }
        if !seen.insert(t.path.clone()) || list.len() >= 128 {
            return Err("Inheritance cycle or depth limit".into());
        }
        list.push(t);
        current = t.parent_type();
    }
    Ok(list)
}
fn page(mut items: Vec<Value>, offset: usize, limit: usize) -> Value {
    let total = items.len();
    let offset = offset.min(total);
    let mut bytes = 0;
    let items: Vec<_> = items.drain(offset..).take(limit).take_while(|v| {
        bytes += v.to_string().len();
        bytes <= 100_000
    }).collect();
    let next = offset + items.len();
    json!({"total":total,"offset":offset,"nextOffset":if next<total && next>offset {Some(next)}else{None},
           "oversizedItem":next==offset && offset<total,"items":items})
}
// Internal isolated-probe inventory. Fail closed on capacity rather than
// comparing two silently truncated type trees. Includes effective static
// member lookup evidence, not resolved body references or runtime dispatch.
fn type_move_shape(tree:&ObjectTree,q:&Value)->Result<Value,String>{
    use dm::ast::{VarType,ProcReturnType};
    // Project only structured type paths and owner identities, never
    // names, arbitrary strings, or debug representations of expressions.
    let projection=match (q["source"].as_str(),q["destination"].as_str()){
        (None,None)=>None,
        (Some(source),Some(destination))=>{
            let ty=tree.find(source).ok_or("Unknown projection source")?;
            validate_type_move(ty,destination)?;
            Some((source,destination))
        },
        _=>return Err("Incomplete type shape projection".into())
    };
    let project=|path:&str|->String{
        if let Some((source,destination))=projection{
            if within_move_path(path,source){return format!("{}{}",destination,&path[source.len()..]);}
        }
        path.to_owned()
    };
    let var_shape=|v:&VarType|->Value{
        let path=if v.type_path.is_empty(){None}else{
            Some(project(&format!("/{}",v.type_path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"))))
        };
        json!({"typePath":path,"flags":format!("{:?}",v.flags)})
    };
    let return_shape=|r:&ProcReturnType|->Value{
        match r{
            ProcReturnType::TypePath(path)=>json!({"kind":"path","path":if path.is_empty(){None}else{
                Some(project(&format!("/{}",path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"))))}}),
            _=>json!({"kind":"other","value":format!("{:?}",r)})
        }
    };
    const MAX_TYPES:usize=8192;
    const MAX_MEMBERS:usize=100_000;
    const MAX_BYTES:usize=4*1024*1024;
    let mut rows=BTreeMap::new();let mut members=0usize;let mut bytes=0usize;
    // Effective inheritance has its own work cap because many types can
    // share a large ancestor inventory. Never compare a truncated result.
    let mut effective_work=0usize;
    const MAX_EFFECTIVE_WORK:usize=2_000_000;
    let mut binding_budget=1_000_000usize;
    let mut constant_budget=1_000_000usize;
    let mut constant_fields=0usize;let mut literal_constant_fields=0usize;let mut unavailable_constant_fields=0usize;
    for ty in tree.iter_types(){
        if rows.len()>=MAX_TYPES{return Err("Type move shape type capacity exceeded".into());}
        members=members.saturating_add(ty.vars.len()).saturating_add(ty.procs.len());
        if members>MAX_MEMBERS{return Err("Type move shape member capacity exceeded".into());}
        let mut fields:BTreeMap<String,bool>=BTreeMap::new();
        let mut field_types:BTreeMap<String,Value>=BTreeMap::new();
        let mut constant_paths:BTreeMap<String,Value>=BTreeMap::new();
        for (name,field) in &ty.vars{
            fields.insert(name.to_string(),field.declaration.is_some());
            field_types.insert(name.to_string(),field.declaration.as_ref().map(|d|var_shape(&d.var_type)).unwrap_or(Value::Null));
            // parent_type is already represented by the actual parent edge;
            // inserting it deliberately changes the own control field.
            if name.as_str()!="parent_type"&&!field.value.location.is_builtins()&&field.value.location.file!=dm::FileId::UNKNOWN{
                if let Some(value)=&field.value.constant{
                    if let Some(evidence)=type_constant_paths::path_evidence(value,&project,&mut constant_budget)?{
                        constant_fields+=1;
                        if !evidence["literalShape"].is_null(){literal_constant_fields+=1;}
                        constant_paths.insert(name.to_string(),evidence);
                    }
                }else if field.value.expression.is_some(){unavailable_constant_fields+=1;}
            }
        }
        let mut procedures:BTreeMap<String,Value>=BTreeMap::new();
        let mut signatures:BTreeMap<String,Value>=BTreeMap::new();
        let mut parent_targets:BTreeMap<String,BTreeMap<usize,Value>>=BTreeMap::new();
        let mut body_bindings:BTreeMap<String,BTreeMap<usize,Value>>=BTreeMap::new();
        for (name,group) in &ty.procs{
            members=members.saturating_add(group.value.len());
            if members>MAX_MEMBERS{return Err("Type move shape definition capacity exceeded".into());}
            procedures.insert(name.to_string(),json!({"declared":group.declaration.is_some(),"definitions":group.value.len()}));
            let declaration=group.declaration.as_ref().map(|d|json!({
                "kind":d.kind.name(),"flags":format!("{:?}",d.flags),"returnType":return_shape(&d.return_type)
            }));
            let mut definitions=Vec::new();
            for p in &group.value{
                members=members.saturating_add(p.parameters.len());
                if members>MAX_MEMBERS{return Err("Type move shape parameter capacity exceeded".into());}
                definitions.push(json!({"hasBody":p.code.is_some(),"parameters":p.parameters.iter().map(|param|json!({
                    "name":param.name.to_string(),"type":var_shape(&param.var_type),
                    "hasDefault":param.default.is_some(),"hasConstraint":param.in_list.is_some()
                })).collect::<Vec<_>>()}));
            }
            signatures.insert(name.to_string(),json!({"declaration":declaration,"definitions":definitions}));
        }
        for proc in ty.iter_self_procs(){
            if !proc.get().location.is_builtins()&&proc.get().code.is_some(){
                let binding=call_analysis::type_move_body_bindings(tree,proc,&project,&mut binding_budget)?;
                body_bindings.entry(proc.name().to_owned()).or_default().insert(proc.index(),binding);
            }
            let parent=proc.parent_proc().map(|p|{
                let owner=p.ty();
                json!({"owner":project(if owner.is_root(){"/"}else{owner.path.as_str()}),
                    "name":p.name(),"definitionIndex":p.index()})
            });
            parent_targets.entry(proc.name().to_owned()).or_default().insert(proc.index(),
                json!({"parent":parent,"varargs":proc.is_varargs(),"externallyVisible":proc.is_externally_visible()}));
        }
        let path=if ty.is_root(){"/".to_owned()}else{ty.path.clone()};
        let parent=ty.parent_type().map(|p|if p.is_root(){"/".to_owned()}else{p.path.clone()});
        // Match the instance-member scope of var_context: global
        // declarations are not inherited instance fields. Root is
        // inventoried independently. Track value vs declaration owners.
        let ancestry=if ty.is_root(){vec![ty]}else{chain(ty)?};
        let mut effective_fields:BTreeMap<String,Value>=BTreeMap::new();
        let mut effective_declarations:BTreeMap<String,Value>=BTreeMap::new();
        let mut proc_names=std::collections::BTreeSet::new();
        for ancestor in &ancestry{
            effective_work=effective_work.saturating_add(1)
                .saturating_add(ancestor.vars.len()).saturating_add(ancestor.procs.len());
            if effective_work>MAX_EFFECTIVE_WORK{return Err("Type move effective member scan capacity exceeded".into());}
            let owner=project(if ancestor.is_root(){"/"}else{ancestor.path.as_str()});
            for (name,field) in &ancestor.vars{
                effective_fields.entry(name.to_string()).or_insert_with(||json!({"valueOwner":owner}));
                if let Some(decl)=field.declaration.as_ref(){
                    effective_declarations.entry(name.to_string()).or_insert_with(||json!({
                        "owner":owner,"type":var_shape(&decl.var_type)
                    }));
                }
            }
            proc_names.extend(ancestor.procs.keys().map(|name|name.to_string()));
        }
        for (name,value) in &mut effective_fields{
            value["declaration"]=effective_declarations.remove(name).unwrap_or(Value::Null);
        }
        let mut effective_procedures:BTreeMap<String,Value>=BTreeMap::new();
        for name in proc_names{
            effective_work=effective_work.saturating_add(ancestry.len().max(1));
            if effective_work>MAX_EFFECTIVE_WORK{return Err("Type move effective procedure scan capacity exceeded".into());}
            let resolved=ty.get_proc(&name).map(|p|{
                let owner=p.ty();
                json!({"owner":project(if owner.is_root(){"/"}else{owner.path.as_str()}),
                    "definitionIndex":p.index()})
            }).unwrap_or(Value::Null);
            effective_procedures.insert(name,resolved);
        }
        let row=json!({"path":path,"parent":parent,"fields":fields,"procedures":procedures,
            "fieldTypes":field_types,"procedureSignatures":signatures,"procedureParentTargets":parent_targets,
            "effectiveFields":effective_fields,"effectiveProcedures":effective_procedures,"bodyBindings":body_bindings,
            "constantPaths":constant_paths});
        bytes=bytes.saturating_add(row.to_string().len());
        if bytes>MAX_BYTES{return Err("Type move shape export capacity exceeded".into());}
        rows.insert(path,row);
    }
    Ok(json!({"types":rows.into_values().collect::<Vec<_>>(),"membersInspected":members,"effectiveWork":effective_work,
        "constantPathFields":constant_fields,"literalConstantPathFields":literal_constant_fields,
        "unavailableInitializerFields":unavailable_constant_fields,"constantWork":1_000_000usize-constant_budget}))
}
fn valid_move_path(path:&str)->bool{
    path.len()<=1024&&path.starts_with('/')&&path[1..].split('/').count()<=64&&
        path[1..].split('/').all(|part|!part.is_empty()&&part.len()<=128&&
            part.bytes().enumerate().all(|(i,b)|b==b'_'||b.is_ascii_alphabetic()||(i>0&&b.is_ascii_digit())))
}
fn within_move_path(path:&str,base:&str)->bool{
    path==base||path.strip_prefix(base).is_some_and(|s|s.starts_with('/'))
}
fn validate_type_move(ty:TypeRef<'_>,destination:&str)->Result<(),String>{
    if ty.is_root()||ty.location.is_builtins()||ty.location.file==dm::FileId::UNKNOWN{
        return Err("Type move requires a source-backed non-root type".into());
    }
    if !valid_move_path(destination)||!valid_move_path(&ty.path){return Err("Expected bounded absolute identifier paths".into());}
    if within_move_path(destination,&ty.path)||within_move_path(&ty.path,destination){
        return Err("Source and destination must be disjoint type subtrees".into());
    }
    Ok(())
}
// Type paths and semantic inheritance are distinct in DM. This preview
// inventories projected lexical descendants and actual parent edges without
// pretending that a path rewrite preserves inherited behavior.
fn type_move(ctx:&dm::Context,tree:&ObjectTree,ty:TypeRef<'_>,destination:&str,offset:usize,limit:usize)->Result<Value,String>{
    const MAX_TYPES:usize=100_000;
    const MAX_STEPS:usize=2_000_000;
    const MAX_ROWS:usize=4096;
    const MAX_BYTES:usize=2*1024*1024;
    validate_type_move(ty,destination)?;
    let source=ty.path.as_str();
    let within=within_move_path;
    let project=|path:&str|->String{
        if within(path,source){format!("{}{}",destination,&path[source.len()..])}else{path.to_owned()}
    };
    let parent_path=destination.rsplit_once('/').map(|(p,_)|p).unwrap_or("");
    let destination_parent=tree.find(parent_path);
    let parent_exists=parent_path.is_empty()||destination_parent.is_some();
    let mut rows=Vec::new();let mut bytes=0usize;let mut total=0usize;
    let mut moved=0usize;let mut conflicts=0usize;let mut dependent=0usize;
    let mut inherited_parent_changes=0usize;let mut inspected=0usize;let mut steps=0usize;
    let mut limited=false;let mut output_limited=false;
    let mut add=|row:Value|{
        total+=1;
        let size=row.to_string().len();
        if rows.len()<MAX_ROWS&&bytes+size<=MAX_BYTES{bytes+=size;rows.push(row);}
        else{output_limited=true;}
    };
    for t in tree.iter_types(){
        if inspected>=MAX_TYPES{limited=true;break;}
        inspected+=1;
        if t.is_root(){continue;}
        let lexical=within(&t.path,source);
        let mut actual_descendant=false;
        if !lexical{
            let mut cursor=t.parent_type();let mut seen=HashSet::new();
            while let Some(p)=cursor{
                if steps>=MAX_STEPS||seen.len()>=128||!seen.insert(p.path.clone()){limited=true;break;}
                steps+=1;
                if p.is_root(){break;}
                if within(&p.path,source){actual_descendant=true;break;}
                cursor=p.parent_type();
            }
        }
        let actual=t.parent_type().map(|p|if p.is_root(){"/".to_owned()}else{p.path.clone()});
        let lexical_parent=t.parent_path().map(|p|if p.is_root(){"/".to_owned()}else{p.path.clone()});
        if lexical{
            moved+=1;
            let target=project(&t.path);
            let collision=tree.find(&target).is_some();
            if collision{conflicts+=1;}
            let new_lexical_parent=target.rsplit_once('/').map(|(p,_)|if p.is_empty(){"/".to_owned()}else{p.to_owned()});
            let preserved_parent=actual.as_deref().map(project);
            let implicit_candidate=actual==lexical_parent;
            let parent_review=implicit_candidate&&new_lexical_parent!=preserved_parent;
            if parent_review{inherited_parent_changes+=1;}
            // Equality with the lexical parent alone cannot prove that
            // parent_type was implicit: an explicit assignment can agree
            // with the default. Keep the own-value evidence separate.
            let (parent_origin,parent_location)=match t.vars.get("parent_type"){
                None=>("no_own_parent_value_observed",None),
                Some(field) if !field.value.location.is_builtins()&&field.value.location.file!=dm::FileId::UNKNOWN
                    &&field.value.expression.is_some()=>("own_source_expression",Some(loc(ctx,field.value.location))),
                Some(_)=>("own_parent_value_unverified",None),
            };
            let preserve_required=new_lexical_parent!=preserved_parent;
            let assignment=if preserve_required&&implicit_candidate&&parent_origin=="no_own_parent_value_observed"{
                preserved_parent.as_ref().filter(|p|valid_move_path(p)).map(|p|format!("parent_type = {p}"))
            }else{None};
            let preservation_status=if !preserve_required{"lexical_parent_matches"}
                else if parent_origin=="own_source_expression"{"existing_assignment_review"}
                else if assignment.is_some(){"implicit_parent_assignment_candidate"}
                else{"manual_parent_review"};
            add(json!({"kind":"moved_type","path":t.path,"targetPath":target,
                "symbolId":position_index::type_id(&t.path),"location":loc(ctx,t.location),
                "actualParent":actual,"lexicalParent":lexical_parent,
                "projectedPreservedParent":preserved_parent,"newLexicalParent":new_lexical_parent,
                "implicitParentChangeCandidate":parent_review,"destinationExists":collision,
                "parentPreservation":{"required":preserve_required,"status":preservation_status,
                    "origin":parent_origin,"ownExpressionLocation":parent_location,"proposedAssignment":assignment,
                    "automaticEdit":false},
                "blocking":collision,"ownVariables":t.vars.len(),"ownProcedureNames":t.procs.len()}));
        }else if actual_descendant{
            dependent+=1;
            let direct=actual.as_deref().is_some_and(|p|within(p,source));
            add(json!({"kind":"external_inheritance","path":t.path,"symbolId":position_index::type_id(&t.path),"location":loc(ctx,t.location),
                "actualParent":actual,"projectedParent":actual.as_deref().map(project),
                "directParentMoves":direct,"blocking":false,"requiresReview":true}));
        }
    }
    // A collision on the root destination must be reported even if the
    // bounded type walk never reaches the source.
    let destination_exists=tree.find(destination).is_some();
    let blocking=conflicts.max(usize::from(destination_exists));
    let retained=rows.len();let mut items=page(rows,offset,limit);
    items["retained"]=json!(retained);
    items["omittedByInventoryCap"]=json!(total-retained);
    items["totalObserved"]=json!(total);
    Ok(json!({"status":if blocking>0{"conflicts_detected"}else{"review_required"},
        "sourcePath":source,"destinationPath":destination,"sourceSymbolId":position_index::type_id(source),
        "destinationParent":if parent_path.is_empty(){"/"}else{parent_path},"destinationParentExists":parent_exists,
        "destinationExists":destination_exists,"blockingConflicts":blocking,
        "movedTypes":moved,"externalInheritanceTypes":dependent,"implicitParentChangeCandidates":inherited_parent_changes,
        "typesInspected":inspected,"inheritanceSteps":steps,"scanLimited":limited||output_limited,"inventory":items,
        "complete":false,"writesPerformed":false,"safeToApply":false,
        "coverage":"Bounded lexical subtree projection and actual semantic parent chains. Parent equality is only a candidate for implicit inheritance; explicit parent_type syntax is not inferred. Type expressions, typed variables, map instances, macros, dynamic references, declaration ranges and member-binding changes require separate analysis."}))
}
// Separate pagination from subtree inventory: a large type may have many
// more typed declarations than lexical descendants. Only declaration-owned
// metadata is visited, not effective inherited copies or guessed text hits.
fn type_move_dependencies(ctx:&dm::Context,tree:&ObjectTree,ty:TypeRef<'_>,destination:&str,offset:usize,limit:usize)->Result<Value,String>{
    use dm::ast::ProcReturnType;
    const MAX_WORK:usize=1_000_000;
    const MAX_ROWS:usize=8192;
    const MAX_BYTES:usize=2*1024*1024;
    validate_type_move(ty,destination)?;
    let source=ty.path.as_str();
    let project=|p:&str|if within_move_path(p,source){format!("{}{}",destination,&p[source.len()..])}else{p.to_owned()};
    let mut rows=Vec::new();let mut bytes=0usize;let mut total=0usize;
    let mut counts=BTreeMap::<&'static str,usize>::new();
    let mut outside=0usize;let mut unresolved=0usize;let mut unavailable=0usize;
    let mut work=0usize;let mut types=0usize;let mut limited=false;let mut output_limited=false;
    let mut add=|kind:&'static str,owner:&str,name:&str,definition:Option<usize>,parameter:Option<usize>,
        location:dm::Location,target:String,declaration_name:&str,declaration_kind:&str|{
        if !within_move_path(&target,source){return;}
        total+=1;*counts.entry(kind).or_default()+=1;
        let external=!within_move_path(owner,source);
        if external{outside+=1;}
        let resolved=tree.find(&target).is_some();
        if !resolved{unresolved+=1;}
        let physical=!location.is_builtins()&&location.file!=dm::FileId::UNKNOWN;
        if !physical{unavailable+=1;}
        let row=json!({"kind":kind,"owner":owner,"projectedOwner":project(owner),"name":name,
            "definitionIndex":definition,"parameterIndex":parameter,"location":if physical{Some(loc(ctx,location))}else{None},
            "declarationName":declaration_name,
            "declarationSymbolId":if physical&&!declaration_kind.is_empty(){position_index::declaration_id(declaration_kind,declaration_name,&loc(ctx,location))}else{None},
            "referencedPath":target,"projectedPath":project(&target),
            "targetResolved":resolved,"externalOwner":external,"requiresReview":true});
        let size=row.to_string().len();
        if rows.len()<MAX_ROWS&&bytes+size<=MAX_BYTES{bytes+=size;rows.push(row);}
        else{output_limited=true;}
    };
    macro_rules! step {($label:lifetime)=>{{
        if work>=MAX_WORK{limited=true;break $label;}
        work+=1;
    }};}
    'types: for t in tree.iter_types(){
        step!('types);types+=1;
        let owner=if t.is_root(){"/"}else{t.path.as_str()};
        // The semantic parent can differ from the lexical path. An own
        // source expression for parent_type is additional dependency
        // evidence; the physical range layer still requires a literal
        // assignment and an independently resolved type token.
        if let Some(parent)=t.parent_type(){
            if let Some(field)=t.vars.get("parent_type"){
                let at=field.value.location;
                if !parent.is_root()&&field.value.expression.is_some()&&!at.is_builtins()&&at.file!=dm::FileId::UNKNOWN{
                    add("explicit_parent_type",owner,"parent_type",None,None,at,parent.path.clone(),"parent_type","");
                }
            }
        }
        for (name,field) in &t.vars{
            step!('types);
            if let Some(decl)=field.declaration.as_ref(){
                let path=&decl.var_type.type_path;
                if !path.is_empty(){
                    let target=format!("/{}",path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"));
                    add("field_type",owner,name.as_str(),None,None,decl.location,target,name.as_str(),"var");
                }
            }
        }
        for (name,group) in &t.procs{
            step!('types);
            if let Some(decl)=group.declaration.as_ref(){
                if let ProcReturnType::TypePath(path)=&decl.return_type{
                    if !path.is_empty(){
                        let target=format!("/{}",path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"));
                        add("procedure_return_type",owner,name.as_str(),None,None,decl.location,target,name.as_str(),"");
                    }
                }
            }
            for (index,proc) in group.value.iter().enumerate(){
                step!('types);
                for (i,param) in proc.parameters.iter().enumerate(){
                    step!('types);
                    let path=&param.var_type.type_path;
                    if !path.is_empty(){
                        let target=format!("/{}",path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"));
                        add("parameter_type",owner,name.as_str(),Some(index),Some(i),param.location,target,param.name.as_str(),"parameter");
                    }
                }
            }
        }
    }
    rows.sort_by(|a,b|a["owner"].as_str().cmp(&b["owner"].as_str())
        .then_with(||a["kind"].as_str().cmp(&b["kind"].as_str()))
        .then_with(||a["name"].as_str().cmp(&b["name"].as_str()))
        .then_with(||a["definitionIndex"].as_u64().cmp(&b["definitionIndex"].as_u64()))
        .then_with(||a["parameterIndex"].as_u64().cmp(&b["parameterIndex"].as_u64())));
    let retained=rows.len();let mut dependencies=page(rows,offset,limit);
    dependencies["totalObserved"]=json!(total);
    dependencies["omittedByInventoryCap"]=json!(total-retained);
    Ok(json!({"sourcePath":source,"destinationPath":destination,"sourceSymbolId":position_index::type_id(source),
        "status":"review_required","dependencies":dependencies,"kindCounts":counts,"externalOwnerDependencies":outside,
        "unresolvedTargets":unresolved,"unavailableSourceLocations":unavailable,"typesInspected":types,"work":work,
        "scanLimited":limited||output_limited,"complete":false,"writesPerformed":false,"safeToApply":false,
        "coverage":"Bounded declaration-owned field types, procedure parameter types, declared return type paths and source-backed explicit parent_type expressions from the object tree. Includes global scope and members within the moved subtree. Exact lexical path segment matching; source points are declaration metadata, not verified editable ranges. Local variables, type expressions, macros, maps, list element inference and dynamic dependencies are not covered."}))
}
fn member(ctx: &dm::Context, ty: TypeRef<'_>, name: &str, proc_kind: bool) -> Option<Value> {
    if proc_kind {
        let p = ty.procs.get(name)?;
        let index = p.value.len().checked_sub(1)?;
        let value = p.value.get(index)?;
        Some(json!({"name":name,"kind":"proc","owner":ty.path,"isDeclaration":p.declaration.is_some(),
            "definitionsOnType":p.value.len(),"definitionIndex":index,
            "symbolId":position_index::proc_id(&ty.path,name,index),"location":loc(ctx,value.location)}))
    } else {
        let v = ty.vars.get(name)?;
        let symbol_id=ty.get_var_declaration(name).and_then(|d|
            if d.location.is_builtins()||d.location.file==dm::FileId::UNKNOWN{None}
            else{position_index::declaration_id("var",name,&loc(ctx,d.location))});
        Some(json!({"name":name,"kind":"var","owner":ty.path,"isDeclaration":v.declaration.is_some(),
            "symbolId":symbol_id,"location":loc(ctx,v.value.location)}))
    }
}
 // Exact-name member conflicts on actual inheritance edges, not lexical
// path prefixes. This is evidence for review, not a complete rename proof.
fn rename_member_conflicts(ctx:&dm::Context,tree:&ObjectTree,target:&Value,new_name:&str)->Result<Value,String>{
    const MAX_TYPES:usize=100_000;
    const MAX_WORK:usize=2_000_000;
    const MAX_ROWS:usize=100;
    let kind=target["kind"].as_str().unwrap_or("");
    let old_name=target["name"].as_str().unwrap_or("");
    if new_name.is_empty()||new_name.len()>128||!new_name.bytes().all(|b|b.is_ascii_alphanumeric()||b==b'_'){
        return Err("Invalid rename identifier".into());
    }
    let unsupported=|reason:&str|json!({"status":"unsupported","reason":reason,"blockingConflicts":0,
        "total":0,"items":[],"complete":false,"lexicalScopesChecked":false});
    if !matches!(kind,"var"|"proc"){return Ok(unsupported("Only field and procedure members are covered."));}
    let path=target["owner"].as_str().unwrap_or("/");
    let Some(mut declaring)=tree.find(if path=="/"{""}else{path}) else{return Ok(unsupported("Unknown member owner."));};
    if kind=="var"{
        // Position resolution may point at an inherited value assignment.
        // Anchor conflict analysis to the actual original declaration.
        let point=&target["declarationLocation"];
        if point.is_null(){return Ok(unsupported("No source-backed field declaration."));}
        let mut found=false;
        for _ in 0..128{
            if declaring.vars.get(old_name).and_then(|v|v.declaration.as_ref()).is_some_and(|d|loc(ctx,d.location)==*point){
                found=true;break;
            }
            let Some(parent)=declaring.parent_type() else{break;};
            declaring=parent;
        }
        if !found{return Ok(unsupported("Field declaration owner could not be verified."));}
    }
    let declaring_path=declaring.path.as_str();
    let mut ancestors=HashSet::new();
    let mut current=Some(declaring);
    let mut ancestry_limited=false;
    for _ in 0..128{
        let Some(t)=current else{break;};
        if !ancestors.insert(t.path.clone()){ancestry_limited=true;break;}
        current=t.parent_type();
    }
    if current.is_some(){ancestry_limited=true;}
    let proc_kind=kind=="proc";
    let mut rows=Vec::new();let mut total=0usize;let mut blocking=0usize;
    let mut related_old=0usize;let mut inspected=0usize;let mut work=0usize;
    let mut limited=ancestry_limited;
    let mut row_bytes=0usize;
    // Inspect the declaration owner directly even if a large-project scan is
    // capped; this preserves blocking evidence independently of row limits.
    let mut add=|mut row:Value,relation:&str,reason:&str,block:bool|{
        total+=1;if block{blocking+=1;}
        row["relation"]=json!(relation);row["reason"]=json!(reason);row["blocking"]=json!(block);
        let size=row.to_string().len();
        if rows.len()<MAX_ROWS&&row_bytes+size<=40_000{row_bytes+=size;rows.push(row);}
    };
    if let Some(row)=member(ctx,declaring,new_name,proc_kind){
        add(row,"same_owner","existing_member_name",true);
    }
    if proc_kind{
        if let Some(p)=declaring.procs.get(old_name){
            if p.value.len()>1{
                if let Some(row)=member(ctx,declaring,old_name,true){
                    related_old+=1;add(row,"same_owner","multiple_old_procedure_definitions",false);
                }
            }
        }
    }
    for ty in tree.iter_types(){
        inspected+=1;
        if inspected>MAX_TYPES||work>=MAX_WORK{limited=true;break;}
        if ty.path==declaring_path{continue;}
        let has_new=if proc_kind{ty.procs.contains_key(new_name)}else{ty.vars.contains_key(new_name)};
        let has_old=proc_kind&&ty.procs.contains_key(old_name);
        if !has_new&&!has_old{continue;}
        let relation=if ancestors.contains(&ty.path){"ancestor"}else{
            let mut cursor=ty.parent_type();let mut descendant=false;
            for _ in 0..128{
                let Some(t)=cursor else{break;};
                if work>=MAX_WORK{limited=true;break;}
                work+=1;
                if t.path==declaring_path{descendant=true;cursor=None;break;}
                cursor=t.parent_type();
            }
            if cursor.is_some(){limited=true;}
            if !descendant{continue;}
            "descendant"
        };
        if has_new{
            if let Some(row)=member(ctx,ty,new_name,proc_kind){add(row,relation,"existing_member_name",false);}
        }
        if has_old{
            if let Some(row)=member(ctx,ty,old_name,true){
                related_old+=1;add(row,relation,"old_procedure_family",false);
            }
        }
    }
    let omitted=total.saturating_sub(rows.len());
    Ok(json!({"status":if blocking>0{"blocking_conflict"}else if total>0{"review_required"}else if limited{"incomplete"}else{"no_member_conflicts_observed"},
        "owner":if declaring.is_root(){"/"}else{declaring_path},"kind":kind,"oldName":old_name,"newName":new_name,
        "blockingConflicts":blocking,"relatedOldProcedureMembers":related_old,"total":total,"items":rows,"omitted":omitted,
        "typesInspected":inspected.min(MAX_TYPES),"inheritanceSteps":work,"scanLimited":limited,
        "complete":false,"lexicalScopesChecked":false,
        "coverage":"Exact same-kind member names on declaration owner and semantic ancestors/descendants. Same-owner existing member blocks application. Ancestor/descendant names and old procedure family require review. Local/parameter shadowing, macro expansion, dynamic dispatch and changed reference binding are not checked."}))
}

fn query<'a>(ctx: &'a dm::Context, tree: &'a ObjectTree, q: &Value, errors: usize, reverse: &mut call_analysis::ReverseIndex, pp: &preprocessor_index::PreprocessorIndex, diagnostics: &mut diagnostics::Diagnostics<'a>, fatal: bool, resources: &mut resource_index::ResourceIndex, history: Option<&dm::preprocessor::DefineHistory>, positions: &mut position_index::PositionIndex) -> Result<Value,String> {
    let method=q["method"].as_str().ok_or("Missing method")?;
    if method=="diagnostics" {
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        return diagnostics.query(ctx,tree,q,offset,limit);
    }
    if fatal {return Err("Fatal parse: inspect dm_get_diagnostics before semantic queries".into());}
    if method=="callgraph" {return diagnostics.call_graph(ctx,tree,q);}
    if matches!(method,"callers"|"impact"){
        let mut result=diagnostics.reverse_query(ctx,tree,q)?;
        if method=="callers"&&q["direct"].as_bool().unwrap_or(false){
            // Explicit optional syntax inventory, not semantic graph edges.
            let mut syntax=q.clone();
            syntax["method"]=json!("syntax_callers");
            syntax["includeVirtual"]=json!(false);
            let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
            let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
            let evidence=call_analysis::query(ctx,tree,&syntax,offset,limit,reverse)?;
            result["syntaxCalls"]=evidence["calls"].clone();
            result["syntaxIndex"]=evidence["index"].clone();
        }
        return Ok(result);
    }
    if method=="procedure_summary" {
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        return diagnostics.procedure_summary(ctx,tree,q,offset,limit);
    }
    if method=="semantic_dependencies" {
        return semantic_dependencies::project(ctx,tree,q["files"].as_array().ok_or("Missing dependency files")?);
    }
    if method=="semantic_edit_fingerprints" {
        if errors>0{return Err("Fingerprint observation requires a parse without errors".into());}
        return Ok(edit_fingerprints::observe(ctx,tree,history.ok_or("Missing preprocessor history")?,q));
    }
    if method=="native_restore_reference_shards" {
        if errors>0{return Err("Restore requires a parse without errors".into());}
        return positions.restore_shards(ctx,tree,q);
    }
    if method=="native_reference_shard"{
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=positions.export_shard(ctx,tree,history.ok_or("No preprocessor history")?,q,offset,limit)?;
        result["backend"]=json!("native");
        result["locationFormat"]=json!("dm-one-based-point");
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0||result["annotationDiagnostics"].as_u64().unwrap_or(0)>0);
        result["lastAnnotationLoad"]=positions.last_load_metrics();
        return Ok(result);
    }
    if matches!(method,"native_document"|"native_definition"|"native_hover"|"native_implementations"|"native_references"|"native_rename_conflicts"|"native_source_origin"){
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=positions.query(ctx,tree,history.ok_or("No preprocessor history")?,q,offset,limit,pp)?;
        if method=="native_rename_conflicts"{
            let options:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
            let target=result["items"].as_array().and_then(|a|a.first()).cloned().unwrap_or(Value::Null);
            let mut evidence=if result["lexicalConflicts"].is_object(){
                result["lexicalConflicts"].clone()
            }else{
                rename_member_conflicts(ctx,tree,&target,options["newName"].as_str().ok_or("Missing new name")?)?
            };
            if evidence["kind"]=="parameter"&&evidence["parameterListChecked"]==true{
                let calls=reverse.parameter_rename_calls(ctx,tree,&evidence);
                evidence["namedArgumentEvidence"]=calls;
            }
            evidence["symbolId"]=target["symbolId"].clone();
            evidence["annotationDiagnostics"]=result["annotationDiagnostics"].clone();
            result=evidence;
        }
        if matches!(method,"native_implementations"|"native_references"){
            let target=result["items"].as_array().and_then(|a|a.first()).cloned();
            let mut answer=json!({"status":result["status"],"symbol":target,"total":0,"offset":0,"items":[],
                "nextOffset":null,"annotationDiagnostics":result["annotationDiagnostics"],"complete":false});
            if let Some(target)=target{
                let kind=target["kind"].as_str().unwrap_or("");
                let path=target["owner"].as_str().unwrap_or("/");
                let name=target["name"].as_str().unwrap_or("");
                if method=="native_references"&&!matches!(kind,"var"|"type"|"local"|"parameter"){
                    let options:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
                    if options["referenceFiles"].as_array().is_some_and(|a|!a.is_empty())||!options["projectFileOffset"].is_null(){
                        return Err("Explicit referenceFiles and project batches are supported only for field and type uses".into());
                    }
                }
                if method=="native_references"&&matches!(kind,"var"|"local"|"parameter"|"type"){
                    answer=positions.variable_type_references(ctx,tree,history.ok_or("No preprocessor history")?,q,&target,offset,limit)?;
                }else if method=="native_references"&&kind=="proc"{
                    let data=call_analysis::query(ctx,tree,&json!({"method":"syntax_callers","path":path,"name":name,
                        "definitionIndex":target["definitionIndex"],"includeVirtual":true,"direct":false}),offset,limit,reverse)?;
                    answer=data["calls"].clone();
                    answer["status"]=json!("call_sites");
                    answer["symbol"]=target;
                    answer["virtualCalls"]=data["virtualCalls"].clone();
                    answer["index"]=data["index"].clone();
                    answer["complete"]=json!(false);
                    answer["coverage"]=json!("Calls to the selected procedure definition, with additional possible virtual callers in a separate page. Not all symbol references; dynamic calls, callbacks and path-valued references are excluded.");
                }else if method=="native_references"&&kind=="macro"{
                    answer=pp.references_to_macro(ctx,&target,offset,limit);
                    answer["status"]=json!("macro_uses");answer["symbol"]=target;
                    answer["complete"]=json!(false);
                    answer["coverage"]=json!("Active preprocessor use sites for the same historical macro definition. Inactive branches and nested macro expansions are excluded.");
                }else if method=="native_implementations"&&kind=="proc"{
                    if target["resolution"]=="parent_definition"{
                        let items=if offset==0{vec![target.clone()]}else{Vec::new()};
                        answer=json!({"status":"explicit_parent","symbol":target,"total":1,"offset":offset.min(1),
                            "items":items,"nextOffset":null,"complete":false,
                            "coverage":"Explicit parent call target only."});
                    }else{
                        let receiver=target["receiverType"].as_str().unwrap_or(path);
                        let data=call_analysis::query(ctx,tree,&json!({"method":"dispatch_targets","path":receiver,"name":name}),offset,limit,reverse)?;
                        answer=data["targets"].clone();answer["symbol"]=target;
                        answer["status"]=json!("dispatch_candidates");answer["complete"]=json!(false);
                        answer["coverage"]=data["coverage"].clone();
                    }
                }else if method=="native_implementations"&&kind=="type"{
                    let mut matches=BTreeMap::new();
                    for t in tree.iter_types(){
                        if t.is_root()||t.path==path{continue;}
                        if chain(t)?.iter().skip(1).any(|p|p.path==path){
                            matches.insert(t.path.clone(),json!({"path":t.path,"location":loc(ctx,t.location)}));
                        }
                    }
                    answer=page(matches.into_values().collect(),offset,limit);
                    answer["symbol"]=target;answer["status"]=json!("descendant_types");answer["complete"]=json!(false);
                    answer["coverage"]=json!("Actual semantic inheritance descendants, not lexical path prefix.");
                }else{
                    answer["status"]=json!("unsupported_symbol_kind");
                    answer["coverage"]=json!("Native project-wide references cover procedure calls and macro uses; variable/type uses are limited to explicit files. Implementation lookup supports procedures and types. Unsupported categories are not indexed.");
                }
            }
            if answer["annotationDiagnostics"].is_null(){answer["annotationDiagnostics"]=result["annotationDiagnostics"].clone();}
            result=answer;
        }
        result["backend"]=json!("native");
        result["locationFormat"]=json!("dm-one-based-point");
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0||result["annotationDiagnostics"].as_u64().unwrap_or(0)>0);
        result["lastAnnotationLoad"]=positions.last_load_metrics();
        return Ok(result);
    }
    if matches!(method,"native_symbols"|"native_type"){
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=if method=="native_type"{navigation::type_view(ctx,tree,q,limit)?}
            else{navigation::search(ctx,tree,pp,q,offset,limit)?};
        result["backend"]=json!("native");
        result["locationFormat"]=json!("dm-one-based-point");
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0);
        return Ok(result);
    }
    if matches!(method,"resource_refs"|"resource_names"|"resource_types"){
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=if method!="resource_types"{resources.query(ctx,tree,q,offset,limit)?}else{resource_index::types(tree,q)?};
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0||result["index"]["partial"].as_bool().unwrap_or(false));
        return Ok(result);
    }
    if matches!(method,"procedure_inventory"|"profile_coverage"){
        let scope=q["path"].as_str().unwrap_or("/");
        if !scope.starts_with('/')||(scope!="/"&&scope.ends_with('/'))||scope.len()>1024{
            return Err("Expected absolute lexical type scope".into());
        }
        let payload=q["name"].as_str().unwrap_or("{}");
        if payload.len()>8*1024*1024{return Err("Procedure query exceeds 8 MiB".into());}
        let input:Value=serde_json::from_str(payload).map_err(|e|e.to_string())?;
        let filter=input["query"].as_str().unwrap_or("");
        let state=input["status"].as_str().unwrap_or("all");
        if !matches!(state,"all"|"observed"|"zero_calls"|"not_observed"){
            return Err("Invalid observation filter".into());
        }
        let coverage=method=="profile_coverage";
        let descendants=q["direct"].as_bool().unwrap_or(true);
        // No guessed bare names or propagation of an observation to an inherited
        // implementation. The canonical key is (declaring owner, proc name).
        let canonical=|raw:&str|->Option<(String,String)>{
            if !raw.starts_with('/')||raw.len()>1024{return None;}
            let mut parts:Vec<&str>=raw[1..].split('/').collect();
            let name=parts.pop()?;
            if matches!(parts.last().copied(),Some("proc"|"verb")){parts.pop();}
            let ident=|v:&str|v.as_bytes().first().is_some_and(|c|c.is_ascii_alphabetic()||*c==b'_');
            let valid=|v:&str|ident(v)&&v.bytes().all(|c|c.is_ascii_alphanumeric()||c==b'_');
            if !valid(name)||parts.iter().any(|v|!valid(v)){return None;}
            let owner=if parts.is_empty(){"/".to_owned()}else{format!("/{}",parts.join("/"))};
            Some((owner,name.to_owned()))
        };
        let mut observed=BTreeMap::<(String,String),(u64,usize)>::new();
        let mut unrecognized=0usize;
        if coverage{
            let entries=input["entries"].as_array().ok_or("Missing profile entries")?;
            if entries.len()>250_000{return Err("Profile entry capacity exceeded".into());}
            for entry in entries{
                let raw=entry["name"].as_str().ok_or("Missing profile name")?;
                let calls=entry["calls"].as_u64().ok_or("Invalid profile calls")?;
                let Some(key)=canonical(raw)else{unrecognized+=1;continue;};
                let item=observed.entry(key).or_default();
                item.0=item.0.checked_add(calls).ok_or("Call count overflow")?;
                item.1+=1;
            }
        }
        let mut groups=BTreeMap::<(String,String),(usize,Vec<(usize,dm::Location)>)>::new();
        for ty in tree.iter_types(){
            let owner=if ty.is_root(){"/"}else{ty.path.as_str()};
            let in_scope=owner==scope||(descendants&&(scope=="/"||owner.strip_prefix(scope).is_some_and(|s|s.starts_with('/'))));
            if !in_scope{continue;}
            for p in ty.iter_self_procs(){
                if p.is_builtin()||p.get().code.is_none()||!p.name().contains(filter){continue;}
                let key=(owner.to_owned(),p.name().to_owned());
                let (count,locations)=groups.entry(key).or_default();
                *count+=1;
                if locations.len()<8{locations.push((p.index(),p.get().location));}
            }
        }
        let total=groups.len();
        let mut positive=0usize;let mut zero=0usize;let mut absent=0usize;
        let mut ambiguous=0usize;let mut definitions=0usize;let mut matched_names=0usize;
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut filtered=0usize;let mut bytes=0usize;let mut items=Vec::new();let mut capped=false;
        for ((owner,name),(count,locations)) in groups{
            definitions+=count;
            let key=(owner.clone(),name.clone());
            let evidence=observed.get(&key);
            let status=if !coverage{"not_checked"}else{match evidence{
                Some((calls,names))=>{matched_names+=*names;if *calls>0{positive+=1;"observed"}else{zero+=1;"zero_calls"}},
                None=>{absent+=1;"not_observed"}
            }};
            let ambiguous_identity=count>1||evidence.is_some_and(|(_,names)|*names>1);
            if ambiguous_identity{ambiguous+=1;}
            if state!="all"&&state!=status{continue;}
            let index=filtered;filtered+=1;
            if index<offset||items.len()>=limit||capped{continue;}
            let v=json!({"owner":owner,"name":name,"status":status,"calls":evidence.map(|(calls,_)|*calls),
                "profileNameCount":evidence.map_or(0,|(_,n)|*n),"definitionCount":count,
                "ambiguousIdentity":ambiguous_identity,
                "symbolId":if count==1{locations.first().map(|(index,_)|position_index::proc_id(&owner,&name,*index))}else{None},
                "symbolIds":locations.iter().take(8).map(|(index,_)|position_index::proc_id(&owner,&name,*index)).collect::<Vec<_>>(),
                "locations":locations.iter().take(8).map(|(_,l)|loc(ctx,*l)).collect::<Vec<_>>(),
                "locationsTruncated":count>locations.len()});
            bytes+=v.to_string().len();if bytes>100_000{capped=true;continue;}items.push(v);
        }
        let start=offset.min(filtered);let end=start+items.len();
        let summary=if coverage{json!({"groups":total,"definitions":definitions,"observed":positive,"zeroCalls":zero,"notObserved":absent,
            "ambiguousGroups":ambiguous,"matchedProfileNames":matched_names,
            "unrecognizedProfileNames":unrecognized,"profileNamesOutsideScopeOrUnmatched":observed.values().map(|(_,n)|*n).sum::<usize>()-matched_names,
            "observedFraction":if total>0{Some(positive as f64/total as f64)}else{None}})}
            else{json!({"groups":total,"definitions":definitions,"ambiguousGroups":ambiguous})};
        return Ok(json!({"scope":scope,"lexicalDescendants":descendants,"query":filter,"statusFilter":state,"summary":summary,
            "procedures":{"total":filtered,"offset":start,"returned":items.len(),"nextOffset":if end<filtered&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<filtered,"items":items},
            "parseErrors":errors,"partial":errors>0,
            "coverage":"Source-defined procedure groups with parsed bodies, excluding builtins. Lexical owner scope; /proc/ and /verb/ markers normalized. No inherited attribution, override-index inference, statement coverage or proof of artifact identity. Missing profile names are not evidence of non-execution."}));
    }
    if method=="runtime_procs"{
        let raw=q["name"].as_str().ok_or("Missing procedure list")?;
        let inputs:Vec<String>=serde_json::from_str(raw).map_err(|e|e.to_string())?;
        if inputs.len()>16{return Err("At most 16 procedure paths".into());}
        let mut results=Vec::new();
        for input in inputs{
            if input.len()>1024||!input.starts_with('/') {
                results.push(json!({"input":input,"status":"unqualified_or_invalid","candidates":[]}));continue;
            }
            let mut parts:Vec<&str>=input[1..].split('/').collect();
            let name=parts.pop().unwrap_or("");
            if matches!(parts.last().copied(),Some("proc"|"verb")){parts.pop();}
            if name.is_empty()||parts.iter().any(|p|p.is_empty()){
                results.push(json!({"input":input,"status":"unqualified_or_invalid","candidates":[]}));continue;
            }
            let owner=if parts.is_empty(){String::new()}else{format!("/{}",parts.join("/"))};
            let Some(ty)=tree.find(&owner)else{
                results.push(json!({"input":input,"status":"unknown_type","candidates":[]}));continue;
            };
            let Some(p)=ty.get_proc(name)else{
                results.push(json!({"input":input,"status":"unknown_proc","candidates":[]}));continue;
            };
            let target=p.ty();
            let target_owner=if target.is_root(){"/"}else{target.path.as_str()};
            let mut candidates=Vec::new();
            if let Some(definitions)=target.get().procs.get(name){
                for (i,v) in definitions.value.iter().enumerate().take(8){
                    candidates.push(json!({"owner":target_owner,"name":name,"definitionIndex":i,
                        "symbolId":position_index::proc_id(&target.path,name,i),
                        "location":loc(ctx,v.location),"bodyRange":v.body_range.as_ref().map(|r|json!({"start":loc(ctx,r.start),"end":loc(ctx,r.end)}))}));
                }
            }
            let total=target.get().procs.get(name).map_or(0,|p|p.value.len());
            results.push(json!({"input":input,"status":if target.path==ty.path{"owner_match"}else{"inherited_candidate"},
                "candidateCount":total,"truncated":total>8,"candidates":candidates}));
        }
        return Ok(json!({"procedures":results,"parseErrors":errors,"partial":errors>0,
            "coverage":"Absolute procedure path lookup in the current semantic tree. No bare-name guessing, runtime override-index inference or source-to-DMB identity proof."}));
    }
    if method=="semantic_environment"{
        // Observed source inputs, not an assertion that all parser inputs
        // or external configuration are represented by this inventory.
        let mut files=std::collections::BTreeSet::new();
        let mut missing=0usize;
        let mut directories=0usize;
        let mut directory_paths=std::collections::BTreeSet::new();
        let mut bytes=0usize;
        let mut overflow=false;
        ctx.files().for_each(|path|{
            if overflow{return;}
            match path.canonicalize(){
                Ok(p)=>{
                    let key=preprocessor_index::path_key(&p);
                    if p.is_dir(){
                        directories+=1;
                        if directory_paths.insert(key.clone()){bytes=bytes.saturating_add(key.len());}
                        if directories>50_000||bytes>4*1024*1024{overflow=true;}
                        return;
                    }
                    if !files.contains(&key){
                        bytes=bytes.saturating_add(key.len());
                        if files.len()>=50_000||bytes>4*1024*1024{overflow=true;return;}
                        files.insert(key);
                    }
                }
                Err(_)=>missing+=1,
            }
        });
        if overflow{return Err("Semantic environment input inventory capacity exceeded".into());}
        let mut result=pp.query(ctx,&json!({"method":"pp_snapshot_edges","compact":q["compact"],"replacementCandidates":q["replacementCandidates"]}),0,100)?;
        result["observedFiles"]=json!(files);
        result["unresolvedObservedFiles"]=json!(missing);
        result["observedDirectoryEntries"]=json!(directories);
        result["observedDirectories"]=json!(directory_paths);
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0);
        if result.to_string().len()>12*1024*1024{return Err("Semantic environment export capacity exceeded".into());}
        return Ok(result);
    }
    if method=="type_move_shape"{
        let mut result=type_move_shape(tree,q)?;
        result["parseErrors"]=json!(errors);
        return Ok(result);
    }
    if method.starts_with("pp_") {
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=pp.query(ctx,q,offset,limit)?;
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0);
        return Ok(result);
    }
    let path=q["path"].as_str().ok_or("Missing path")?;
    if path.is_empty() || !path.starts_with('/') { return Err("Expected absolute DM type path".into()); }
    let ty=tree.find(if path=="/"{""}else{path}).ok_or_else(||format!("Unknown type {path}"))?;
    let method=q["method"].as_str().ok_or("Missing method")?;
    let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
    let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
    let mut result = match method {
        "type_move" => type_move(ctx,tree,ty,q["name"].as_str().ok_or("Missing destination type path")?,offset,limit)?,
        "type_move_headers" => {
            let options:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
            let destination=options["destination"].as_str().ok_or("Missing destination type path")?;
            validate_type_move(ty,destination)?;
            positions.type_move_headers(ctx,tree,history.ok_or("Missing preprocessor history")?,&ty.path,destination,
                options["root"].as_str().ok_or("Missing workspace root")?)?
        },
        "type_move_dependencies" => type_move_dependencies(ctx,tree,ty,q["name"].as_str().ok_or("Missing destination type path")?,offset,limit)?,
        "type_move_constants" => {
            let destination=q["name"].as_str().ok_or("Missing destination type path")?;
            validate_type_move(ty,destination)?;
            resource_index::type_move_constants(ctx,tree,&ty.path,destination,offset,limit)
        },
        "type_move_expressions" => {
            let destination=q["name"].as_str().ok_or("Missing destination type path")?;
            validate_type_move(ty,destination)?;
            call_analysis::type_move_expressions(ctx,tree,&ty.path,destination,offset,limit)
        },
        "var_context" | "var_list" => constant_values::query(ctx,tree,q,offset,limit)?,
        "callees" | "dispatch_targets" | "control_flow" | "signature_change" => call_analysis::query(ctx,tree,q,offset,limit,reverse)?,
        "context" => {
            let options:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
            let declared_only=options["declaredOnly"].as_bool().unwrap_or(false);
            let include_builtins=options["includeBuiltins"].as_bool().unwrap_or(false);
            let name_filter=options["nameFilter"].as_str().unwrap_or("").to_lowercase();
            let sort=options["sort"].as_str().unwrap_or("ownFirst");
            if name_filter.len()>512||!matches!(sort,"ownFirst"|"name"){return Err("Invalid member filter or sort".into());}
            let ancestors=chain(ty)?;
            let ancestry:Vec<_>=ancestors.iter().map(|t|json!({
                "path":t.path,"parentType":t.parent_type_without_root().map(|p|p.path.clone()),
                "parentPath":t.parent_path().filter(|p|!p.is_root()).map(|p|p.path.clone()),
                "symbolId":position_index::type_id(&t.path),
                "location":loc(ctx,t.location)})).collect();
            let mut effective=BTreeMap::new();
            for t in ancestors {
                for name in t.vars.keys() {
                    let key=("var",name.to_string());
                    if !effective.contains_key(&key) { if let Some(v)=member(ctx,t,name.as_ref(),false) {effective.insert(key,v);} }
                }
                for name in t.procs.keys() {
                    let key=("proc",name.to_string());
                    if !effective.contains_key(&key) { if let Some(v)=member(ctx,t,name.as_ref(),true) {effective.insert(key,v);} }
                }
            }
            let mut rows:Vec<_>=effective.into_values().filter(|v|{
                (!declared_only||v["owner"].as_str()==Some(ty.path.as_str()))&&
                (include_builtins||v["location"]["file"].as_str()!=Some("(builtins)"))&&
                v["name"].as_str().is_some_and(|n|n.to_lowercase().contains(&name_filter))
            }).collect();
            rows.sort_by(|a,b|{
                let own=|v:&Value|v["owner"].as_str()==Some(ty.path.as_str());
                let priority=if sort=="ownFirst"{own(b).cmp(&own(a))}else{std::cmp::Ordering::Equal};
                priority.then_with(||a["name"].as_str().cmp(&b["name"].as_str())).then_with(||a["kind"].as_str().cmp(&b["kind"].as_str()))
            });
            json!({"path":path,"symbolId":position_index::type_id(&ty.path),"ancestryLocationKind":"retained_tree_anchor",
                "ancestry":ancestry,"declaredOnly":declared_only,"includeBuiltins":include_builtins,"sort":sort,"members":page(rows,offset,limit)})
        },
        "proc" => {
            let name=q["name"].as_str().ok_or("Missing procedure name")?;
            let effective=ty.get_proc(name).ok_or_else(||format!("Unknown procedure {name} on {path}"))?;
            let declaration=effective.get_declaration().map(|d|json!({
                "kind":d.kind.name(),"location":loc(ctx,d.location),"flags":format!("{:?}",d.flags),
                "returnType":format!("{:?}",d.return_type)
            }));
            let mut implementations=Vec::new();
            let mut current=Some(effective);
            let mut seen=HashSet::new();
            while let Some(p)=current {
                let owner=p.ty();
                if !seen.insert((owner.path.clone(),p.index())) || implementations.len()>=1024 {
                    return Err("Procedure override cycle or depth limit".into());
                }
                let v=p.get();
                let parent=p.parent_proc();
                let parameters:Vec<_>=v.parameters.iter().map(|param|json!({
                    "name":param.name.to_string(),"signature":param.to_string(),
                    "typePath":param.var_type.type_path.iter().map(|part|part.to_string()).collect::<Vec<_>>(),
                    "hasDefault":param.default.is_some(),"hasInList":param.in_list.is_some(),
                    "symbolId":if param.location.is_builtins()||param.location.file==dm::FileId::UNKNOWN{None}
                        else{position_index::declaration_id("parameter",param.name.as_str(),&loc(ctx,param.location))},
                    "location":loc(ctx,param.location)
                })).collect();
                implementations.push(json!({
                    "owner":owner.path,"definitionIndex":p.index(),
                    "symbolId":position_index::proc_id(&owner.path,name,p.index()),
                    "location":loc(ctx,v.location),
                    "bodyRange":v.body_range.as_ref().map(|r|json!({"start":loc(ctx,r.start),"end":loc(ctx,r.end)})),
                    "parameters":parameters,"isBuiltin":p.is_builtin(),"isVarargs":p.is_varargs(),
                    "externallyVisible":p.is_externally_visible(),
                    "parentTarget":parent.map(|parent|json!({"owner":parent.ty().path,
                        "definitionIndex":parent.index(),
                        "symbolId":position_index::proc_id(&parent.ty().path,parent.name(),parent.index()),
                        "location":loc(ctx,parent.get().location)}))
                }));
                current=parent;
            }
            json!({"path":path,"name":name,"symbolId":position_index::proc_id(&effective.ty().path,name,effective.index()),
                "effectiveOwner":effective.ty().path,
                "declaration":declaration,"implementations":page(implementations,offset,limit)})
        },
        "subtypes" | "overrides" => {
            let direct=q["direct"].as_bool().unwrap_or(false);
            let name=q["name"].as_str().unwrap_or("");
            if method=="overrides" && ty.get_proc(name).is_none() {
                return Err(format!("No inherited or declared proc {name} on {path}"));
            }
            let fields:Vec<&str>=match q.get("fields"){
                None|Some(Value::Null)=>Vec::new(),
                Some(Value::Array(values))=>{
                    if values.len()>8{return Err("At most 8 projection fields".into());}
                    let mut unique=HashSet::new();
                    let mut fields=Vec::new();
                    for value in values{
                        let field=value.as_str().ok_or("Expected variable name string")?;
                        if field.trim().is_empty()||field.len()>512||!unique.insert(field){return Err("Invalid or duplicate projection field".into());}
                        fields.push(field);
                    }
                    fields
                },
                _=>return Err("Expected projection field array".into()),
            };
            let scope=q["fieldScope"].as_str().unwrap_or("effective");
            if !matches!(scope,"effective"|"local"|"declared"){return Err("Invalid fieldScope".into());}
            let filters=constant_values::predicates(q)?;
            let sort_field=q["sortField"].as_str();
            if sort_field.is_some_and(|s|s.trim().is_empty()||s.len()>512){return Err("Invalid sortField".into());}
            let descending=q["descending"].as_bool().unwrap_or(false);
            let mode=q["subtypeMode"].as_str().unwrap_or("rows");
            let group_field=q["groupField"].as_str();
            let aggregate_field=q["aggregateField"].as_str();
            if !matches!(mode,"rows"|"count")||[group_field,aggregate_field].into_iter().flatten().any(|s|s.trim().is_empty()||s.len()>512)
                ||(mode=="rows"&&(group_field.is_some()||aggregate_field.is_some()))
                ||(mode=="count"&&(method!="subtypes"||!fields.is_empty()||sort_field.is_some()||descending)){
                return Err("Invalid subtype count mode or fields".into());
            }
            let mut counts=constant_values::SubtypeCounts::default();
            let mut unknown=vec![0;filters.len()];
            let mut list_budget=constant_values::LIST_QUERY_BUDGET;
            let mut descendants=0usize;
            let mut matches=BTreeMap::new();
            for t in tree.iter_types() {
                if t.is_root() || t.path==path { continue; }
                let inherits=if direct {
                    t.parent_type().is_some_and(|p|p.path==path)
                } else {
                    chain(t)?.iter().skip(1).any(|p|p.path==path)
                };
                if !inherits {continue;}
                descendants+=1;
                let (selected,key)=constant_values::select(t,&filters,sort_field,scope,&mut unknown,&mut list_budget)?;
                if !selected{continue;}
                if mode=="count"{
                    counts.add(t,scope,group_field,aggregate_field)?;
                    continue;
                }
                let item=if method=="overrides" {
                    let Some(v)=member(ctx,t,name,true) else {continue;}; v
                } else {json!({"path":t.path,"symbolId":position_index::type_id(&t.path),
                    "parentType":t.parent_type_without_root().map(|p|p.path.clone()),"location":loc(ctx,t.location)})};
                matches.insert(t.path.clone(),(item,key));
            }
            if mode=="count"{
                let mut result=counts.result(group_field,aggregate_field,offset,limit);
                result["path"]=json!(path);
                result["symbolId"]=json!(position_index::type_id(&ty.path));
                result["mode"]=json!(mode);
                result["fieldScope"]=json!(scope);
                result["descendantsScanned"]=json!(descendants);
                result["filterUnknownCounts"]=json!(unknown);
                result["listEntriesExamined"]=json!(constant_values::LIST_QUERY_BUDGET-list_budget);
                result["listBudgetExhausted"]=json!(list_budget==0);
                result["coverage"]=json!("Counts cover matching descendants of the retained Object Tree. Numeric statistics include only finite numeric initial values; other values are excluded. Group keys are strict scalars or state buckets; strings over 4096 UTF-8 bytes and non-scalars use explicit buckets. No runtime values.");
                result
            }else if method=="subtypes"&&(!fields.is_empty()||!filters.is_empty()||sort_field.is_some()){
                let total=matches.len();
                let start=offset.min(total);
                let mut items=Vec::new();
                let mut bytes=0;
                let mut ordered:Vec<_>=matches.into_iter().collect();
                if sort_field.is_some(){
                    ordered.sort_by(|(ap,(_,a)),(bp,(_,b))|constant_values::sort_compare(*a,*b,descending).then_with(||ap.cmp(bp)));
                }
                // Compare native scalar constants before paging; serialize only the selected page.
                for (type_path,(mut item,_)) in ordered.into_iter().skip(start).take(limit){
                    if !fields.is_empty(){
                        let subtype=tree.find(&type_path).ok_or("Subtype disappeared from retained tree")?;
                        item["fields"]=constant_values::project_fields(ctx,subtype,&fields,scope)?;
                    }
                    let cost=item.to_string().len();
                    if bytes+cost>100_000{break;}
                    bytes+=cost;
                    items.push(item);
                }
                let end=start+items.len();
                json!({"path":path,"symbolId":position_index::type_id(&ty.path),"fields":fields,"fieldScope":scope,
                    "descendantsScanned":descendants,"filterUnknownCounts":unknown,"sortField":sort_field,"descending":descending,
                    "listEntriesExamined":constant_values::LIST_QUERY_BUDGET-list_budget,"listBudgetExhausted":list_budget==0,
                    "coverage":"Static initial values from retained Object Tree, not runtime state. AND filters compare scalar constants or inspect bounded top-level list entries; unknown comparisons do not match. State filters are explicit. Unknown sort keys last, path ties ascending. Compound projected values may be symbolic or truncated.",
                    "matches":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                        "oversizedItem":end==start&&start<total,"items":items}})
            }else{
                json!({"path":path,"symbolId":position_index::type_id(&ty.path),
                    "name":if method=="overrides"{Some(name)}else{None},"matches":page(matches.into_values().map(|(item,_)|item).collect(),offset,limit)})
            }
        },
        _=>return Err("Unknown graph method".into()),
    };
    result["parseErrors"]=json!(errors);
    result["partial"]=json!(errors>0);
    Ok(result)
}
#[cfg(not(target_os="linux"))]
fn contain_to_parent(){}
// Linux has no parent-death containment inherited through stdio. Ask the
// kernel to kill this worker even if it is stopped when the host dies.
#[cfg(target_os="linux")]
fn contain_to_parent(){
    unsafe extern "C"{fn prctl(option:i32,...)->i32;fn getppid()->i32;}
    const PR_SET_PDEATHSIG:i32=1;
    const SIGKILL:i32=9;
    let expected=std::env::var("DM_MCP_PARENT_PID").ok().and_then(|v|v.parse::<i32>().ok());
    unsafe{
        let _=prctl(PR_SET_PDEATHSIG,SIGKILL);
        if let Some(parent)=expected{
            if getppid()!=parent{std::process::exit(0);}
        }
    }
}
fn main() -> Result<(),Box<dyn std::error::Error>> {
    contain_to_parent();
    let arg=std::env::args().nth(1).ok_or("DME required")?;
    let mut ctx=dm::Context::default();
    let argument=Path::new(&arg);
    let absolute=if argument.is_absolute(){argument.to_path_buf()}else{std::env::current_dir()?.join(argument)};
    let dme=ctx.configure_from_dme(&absolute);
    let input_base=dme.parent().unwrap_or_else(||Path::new(".")).to_path_buf();
    // Track the optional config even when absent so later creation invalidates
    // the retained parse. The registry below includes observed external files.
    let config_input=dme.parent().unwrap_or_else(||Path::new(".")).join("SpacemanDMM.toml");
    let (fatal,tree,preprocessor,history)=match dm::Preprocessor::new(&ctx,dme) {
        Ok(mut pp)=>{
            pp.enable_annotations();
            let (fatal,tree)={
                let mut parser=dm::Parser::new(&ctx,&mut pp);
                parser.enable_procs();
                parser.parse_object_tree_2()
            };
            let (index,history)=if fatal{(preprocessor_index::PreprocessorIndex::default(),None)}else{
                let annotations=pp.take_annotations().unwrap_or_default();
                let history=pp.finalize();
                (preprocessor_index::PreprocessorIndex::build(&ctx,&history,annotations),Some(history))
            };
            (fatal,tree,index,history)
        }
        Err(e)=>{
            ctx.errors_mut().push(e);
            (true,ObjectTree::default(),preprocessor_index::PreprocessorIndex::default(),None)
        }
    };
    let errors=ctx.errors().iter().filter(|e|e.severity()==dm::Severity::Error).count();
    let mut diagnostics=diagnostics::Diagnostics::new(&ctx,fatal);
    let stdout=io::stdout();
    let mut out=stdout.lock();
    let mut input_files=std::collections::BTreeSet::new();
    let mut input_bytes=0usize;
    let mut input_complete=true;
    let mut add_input=|path:&Path|{
        // The upstream include registry strips the selected DME directory.
        let full=if path.is_absolute(){path.to_path_buf()}else{input_base.join(path)};
        if full.is_dir(){return;} // The upstream registry also holds discovery directories.
        let text=full.to_string_lossy().into_owned();
        if input_files.contains(&text){return;}
        if input_files.len()>=50_000||text.len()>32768||input_bytes+text.len()>2_000_000{
            input_complete=false;return;
        }
        input_bytes+=text.len();input_files.insert(text);
    };
    ctx.files().for_each(&mut add_input);
    add_input(&config_input);
    writeln!(out,"{}",json!({"ready":true,"fatalParse":fatal,"parseErrors":errors,
        "inputManifestVersion":1,"inputFiles":input_files,"inputFilesComplete":input_complete}))?;
    out.flush()?;
    let mut reverse = call_analysis::ReverseIndex::default();
    let mut resources = resource_index::ResourceIndex::default();
    let mut positions = position_index::PositionIndex::default();
    for line in io::stdin().lock().lines() {
        let line=line?;
        let answer=match serde_json::from_str::<Value>(&line) {
            Ok(q)=>match query(&ctx,&tree,&q,errors,&mut reverse,&preprocessor,&mut diagnostics,fatal,&mut resources,history.as_ref(),&mut positions) {Ok(v)=>json!({"result":v}),Err(e)=>json!({"error":e})},
            Err(e)=>json!({"error":e.to_string()}),
        };
        writeln!(out,"{answer}")?;
        out.flush()?;
    }
    Ok(())
}
