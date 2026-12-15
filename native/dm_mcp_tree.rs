// SPDX-License-Identifier: GPL-3.0-or-later
// Built as an example inside the pinned SpacemanDMM workspace.
mod call_analysis;
mod preprocessor_index;
mod diagnostics;
mod constant_values;
mod resource_index;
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
fn member(ctx: &dm::Context, ty: TypeRef<'_>, name: &str, proc_kind: bool) -> Option<Value> {
    if proc_kind {
        let p = ty.procs.get(name)?;
        let value = p.value.last()?;
        Some(json!({"name":name,"kind":"proc","owner":ty.path,"isDeclaration":p.declaration.is_some(),
            "definitionsOnType":p.value.len(),"location":loc(ctx,value.location)}))
    } else {
        let v = ty.vars.get(name)?;
        Some(json!({"name":name,"kind":"var","owner":ty.path,"isDeclaration":v.declaration.is_some(),
            "location":loc(ctx,v.value.location)}))
    }
}
fn query(ctx: &dm::Context, tree: &ObjectTree, q: &Value, errors: usize, reverse: &mut call_analysis::ReverseIndex, pp: &preprocessor_index::PreprocessorIndex, diagnostics: &mut diagnostics::Diagnostics, fatal: bool, resources: &mut resource_index::ResourceIndex) -> Result<Value,String> {
    let method=q["method"].as_str().ok_or("Missing method")?;
    if method=="diagnostics" {
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        return diagnostics.query(ctx,tree,q,offset,limit);
    }
    if method=="const_eval" {
        return constant_values::evaluate(q["name"].as_str().unwrap_or(""));
    }
    if fatal {return Err("Fatal parse: inspect dm_get_diagnostics before semantic queries".into());}
    if matches!(method,"resource_refs"|"resource_names"|"resource_types"){
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=if method!="resource_types"{resources.query(ctx,tree,q,offset,limit)?}else{resource_index::types(tree,q)?};
        result["parseErrors"]=json!(errors);
        result["partial"]=json!(errors>0||result["index"]["partial"].as_bool().unwrap_or(false));
        return Ok(result);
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
        "var_context" | "var_list" => constant_values::query(ctx,tree,q,offset,limit)?,
        "callees" | "callers" | "callgraph" | "impact" | "dispatch_targets" | "virtual_callers" => call_analysis::query(ctx,tree,q,offset,limit,reverse)?,
        "context" => {
            let ancestors=chain(ty)?;
            let ancestry:Vec<_>=ancestors.iter().map(|t|json!({
                "path":t.path,"parentType":t.parent_type_without_root().map(|p|p.path.clone()),
                "parentPath":t.parent_path().filter(|p|!p.is_root()).map(|p|p.path.clone()),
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
            json!({"path":path,"ancestry":ancestry,"members":page(effective.into_values().collect(),offset,limit)})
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
                    "location":loc(ctx,param.location)
                })).collect();
                implementations.push(json!({
                    "owner":owner.path,"definitionIndex":p.index(),
                    "location":loc(ctx,v.location),
                    "bodyRange":v.body_range.as_ref().map(|r|json!({"start":loc(ctx,r.start),"end":loc(ctx,r.end)})),
                    "parameters":parameters,"isBuiltin":p.is_builtin(),"isVarargs":p.is_varargs(),
                    "externallyVisible":p.is_externally_visible(),
                    "parentTarget":parent.map(|parent|json!({"owner":parent.ty().path,"definitionIndex":parent.index(),"location":loc(ctx,parent.get().location)}))
                }));
                current=parent;
            }
            json!({"path":path,"name":name,"effectiveOwner":effective.ty().path,
                "declaration":declaration,"implementations":page(implementations,offset,limit)})
        },
        "subtypes" | "overrides" => {
            let direct=q["direct"].as_bool().unwrap_or(false);
            let name=q["name"].as_str().unwrap_or("");
            if method=="overrides" && ty.get_proc(name).is_none() {
                return Err(format!("No inherited or declared proc {name} on {path}"));
            }
            let mut matches=BTreeMap::new();
            for t in tree.iter_types() {
                if t.is_root() || t.path==path { continue; }
                let inherits=if direct {
                    t.parent_type().is_some_and(|p|p.path==path)
                } else {
                    chain(t)?.iter().skip(1).any(|p|p.path==path)
                };
                if !inherits {continue;}
                let item=if method=="overrides" {
                    let Some(v)=member(ctx,t,name,true) else {continue;}; v
                } else {json!({"path":t.path,"parentType":t.parent_type_without_root().map(|p|p.path.clone()),"location":loc(ctx,t.location)})};
                matches.insert(t.path.clone(),item);
            }
            json!({"path":path,"name":if method=="overrides"{Some(name)}else{None},"matches":page(matches.into_values().collect(),offset,limit)})
        },
        _=>return Err("Unknown graph method".into()),
    };
    result["parseErrors"]=json!(errors);
    result["partial"]=json!(errors>0);
    Ok(result)
}
fn main() -> Result<(),Box<dyn std::error::Error>> {
    let arg=std::env::args().nth(1).ok_or("DME required")?;
    let mut ctx=dm::Context::default();
    let dme=ctx.configure_from_dme(Path::new(&arg));
    let (fatal,tree,preprocessor)=match dm::Preprocessor::new(&ctx,dme) {
        Ok(mut pp)=>{
            pp.enable_annotations();
            let (fatal,tree)={
                let mut parser=dm::Parser::new(&ctx,&mut pp);
                parser.enable_procs();
                parser.parse_object_tree_2()
            };
            let index=if fatal{preprocessor_index::PreprocessorIndex::default()}else{
                let annotations=pp.take_annotations().unwrap_or_default();
                let history=pp.finalize();
                preprocessor_index::PreprocessorIndex::build(&ctx,history,annotations)
            };
            (fatal,tree,index)
        }
        Err(e)=>{
            ctx.errors_mut().push(e);
            (true,ObjectTree::default(),preprocessor_index::PreprocessorIndex::default())
        }
    };
    let errors=ctx.errors().iter().filter(|e|e.severity()==dm::Severity::Error).count();
    let mut diagnostics=diagnostics::Diagnostics::new(&ctx,fatal);
    let stdout=io::stdout();
    let mut out=stdout.lock();
    writeln!(out,"{}",json!({"ready":true,"fatalParse":fatal,"parseErrors":errors}))?;
    out.flush()?;
    let mut reverse = call_analysis::ReverseIndex::default();
    let mut resources = resource_index::ResourceIndex::default();
    for line in io::stdin().lock().lines() {
        let line=line?;
        let answer=match serde_json::from_str::<Value>(&line) {
            Ok(q)=>match query(&ctx,&tree,&q,errors,&mut reverse,&preprocessor,&mut diagnostics,fatal,&mut resources) {Ok(v)=>json!({"result":v}),Err(e)=>json!({"error":e})},
            Err(e)=>json!({"error":e.to_string()}),
        };
        writeln!(out,"{answer}")?;
        out.flush()?;
    }
    Ok(())
}
