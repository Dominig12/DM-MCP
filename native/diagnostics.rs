// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc,checker_reverse::CheckerReverse};
use dreammaker as dm;
use dm::objtree::{ObjectTree,ProcRef};
use dreamchecker::dm_mcp_export::{CallFact,Facts};
use serde_json::{Value,json};
use std::collections::{BTreeMap,HashMap,HashSet,VecDeque};
use std::path::Path;

pub(super) struct Diagnostics<'a> {
    parser_count: usize,
    fatal: bool,
    checker_elapsed: Option<u64>,
    checker_runs: u32,
    facts: Option<Facts<'a>>,
    reverse: CheckerReverse<'a>,
}
fn normalized(path:&Path)->String {
    let path=if path.is_absolute(){path.to_path_buf()}else{std::env::current_dir().unwrap_or_default().join(path)};
    let path=path.canonicalize().unwrap_or(path);
    let s=path.to_string_lossy().replace('\\',"/");
    if cfg!(windows){s.trim_start_matches("//?/").to_ascii_lowercase()}else{s}
}
fn bounded(s:&str,limit:usize)->String {s.chars().take(limit).collect()}
fn render(ctx:&dm::Context,e:&dm::DMError,stage:&str)->Value{
    let message=bounded(e.description(),4000);
    let notes:Vec<_>=e.notes().iter().take(20).map(|note|json!({
        "location":loc(ctx,note.location()),"message":bounded(note.description(),1000),
        "messageTruncated":note.description().chars().count()>1000
    })).collect();
    json!({"severity":e.severity().to_string(),"code":e.errortype(),"component":e.component().name(),
        "stage":stage,"location":loc(ctx,e.location()),"message":message,
        "messageTruncated":e.description().chars().count()>4000,"notes":notes,
        "notesTotal":e.notes().len(),"notesTruncated":e.notes().len()>20})
}
impl<'a> Diagnostics<'a>{
    pub(super) fn new(ctx:&'a dm::Context,fatal:bool)->Self{
        Self{parser_count:ctx.errors().len(),fatal,checker_elapsed:None,checker_runs:0,facts:None,reverse:CheckerReverse::default()}
    }
    pub(super) fn query(&mut self,ctx:&'a dm::Context,tree:&'a ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let mode=q["name"].as_str().unwrap_or("parse");
        if !matches!(mode,"parse"|"check"){return Err("Mode must be parse or check".into());}
        let severity=q["severity"].as_str().unwrap_or("all");
        if !matches!(severity,"all"|"error"|"warning"|"info"|"hint"){return Err("Unknown diagnostic severity".into());}
        let code=q["code"].as_str().unwrap_or("");
        let file=q["path"].as_str().unwrap_or("");
        let file_key=if file.is_empty(){None}else{Some(normalized(Path::new(file)))};
        if mode=="check" && !self.fatal{self.ensure_checker(ctx,tree);}
        let errors=ctx.errors();
        let count=if mode=="parse"{self.parser_count.min(errors.len())}else{errors.len()};
        let mut totals=BTreeMap::from([("error",0usize),("warning",0),("info",0),("hint",0)]);
        let mut keys=HashMap::new();
        let mut matches=Vec::new();
        for (i,e) in errors[..count].iter().enumerate(){
            let sev=match e.severity(){dm::Severity::Error=>"error",dm::Severity::Warning=>"warning",dm::Severity::Info=>"info",dm::Severity::Hint=>"hint"};
            *totals.get_mut(sev).unwrap()+=1;
            if severity!="all" && severity!=sev{continue;}
            if !code.is_empty() && e.errortype()!=Some(code){continue;}
            if let Some(key)=&file_key{
                let id=e.location().file;
                if id==dm::FileId::UNKNOWN || id==dm::FileId::BUILTINS{continue;}
                let actual=keys.entry(id).or_insert_with(||normalized(&ctx.file_path(id)));
                if actual!=key{continue;}
            }
            matches.push((i,e));
        }
        matches.sort_by_key(|(i,e)|(e.location(),e.severity(),*i));
        let total=matches.len();
        let start=offset.min(total);
        let mut bytes=0;
        let items:Vec<_>=matches.into_iter().skip(start).take(limit).map(|(i,e)|render(ctx,e,if i<self.parser_count{"parser"}else{"dreamchecker"}))
            .take_while(|v|{bytes+=v.to_string().len();bytes<=100_000}).collect();
        let end=start+items.len();
        Ok(json!({"mode":mode,"fatalParse":self.fatal,"checkerRan":self.checker_elapsed.is_some(),
            "checkerSkipped":mode=="check" && self.fatal,"checkerRuns":self.checker_runs,
            "checkerElapsedMs":self.checker_elapsed,"summary":totals,"totalDiagnostics":count,
            "file":file,"severity":severity,"code":code,
            "diagnostics":{"total":total,"offset":start,"nextOffset":if end<total && end>start{Some(end)}else{None},
                "oversizedItem":end==start && start<total,"items":items}}))
    }

    fn ensure_checker(&mut self,ctx:&'a dm::Context,tree:&'a ObjectTree){
        if self.facts.is_none(){
            let start=std::time::Instant::now();
            self.facts=Some(dreamchecker::dm_mcp_export::analyze(ctx,tree));
            self.checker_elapsed=Some(start.elapsed().as_millis().min(u64::MAX as u128) as u64);
            self.checker_runs+=1;
        }
    }

    pub(super) fn procedure_summary(&mut self,ctx:&'a dm::Context,tree:&'a ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        if self.fatal{return Err("Fatal parse: inspect dm_get_diagnostics before semantic queries".into());}
        let proc=select_procedure(tree,q)?;
        self.ensure_checker(ctx,tree);
        let facts=self.facts.as_ref().ok_or("DreamChecker facts unavailable")?;
        let total=facts.call_count(proc);
        let start=offset.min(total);
        let mut bytes=0usize;
        let compact=q["compact"].as_bool().unwrap_or(false);
        let items:Vec<_>=facts.calls(proc).skip(start).take(limit).map(|edge|{
            let row=call_value(ctx,edge);
            if compact{compact_call(&row,false)}else{row}
        }).take_while(|row|{bytes+=row.to_string().len();bytes<=100_000}).collect();
        let end=start+items.len();
        let type_evidence=facts.return_type(proc).map(|(kind,path)|json!({"kind":kind,"path":path}));
        let mut result=json!({
            "procedure":procedure_identity(proc),
            "source":"dreamchecker",
            "analysisVersion":1,
            "checkerRuns":self.checker_runs,
            "checkerElapsedMs":self.checker_elapsed,
            "hasBody":proc.get().code.is_some(),"compact":compact,
            "definition":definition_value(ctx,proc),
            "complete":false,
            "returnTypeEvidence":type_evidence,
            "calls":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":items},
            "directSleepEvidence":effect_evidence(ctx,facts.sleep_evidence(proc)),
            "directImpurityEvidence":effect_evidence(ctx,facts.impurity_evidence(proc)),
            "waitforDisabledObserved":facts.waitfor_disabled(proc),
            "unknownEffectsPossible":true,
            "coverage":"DreamChecker observed static call edges, annotated return-type entries and recorded sleep/impurity violations, with Object Tree definition metadata. Partial evidence only; no complete call inventory, parameter dependency masks, exception flow, purity, scheduling, termination or runtime dispatch proof. Empty evidence is not absence. Use source/reference/CFG tools for further inspection."
        });
        if q["direct"].as_bool().unwrap_or(false){
            self.reverse.ensure(tree,facts)?;
            let mut incoming=q.clone();
            incoming["method"]=json!("callers");
            incoming["offset"]=json!(0);
            incoming["includeVirtual"]=json!(false);
            let page=self.reverse.query(ctx,facts,proc,&incoming)?;
            result["callers"]=page["calls"].clone();
            result["callerIndex"]=page["index"].clone();
        }
        Ok(result)
    }
    pub(super) fn reverse_query(&mut self,ctx:&'a dm::Context,tree:&'a ObjectTree,q:&Value)->Result<Value,String>{
        let proc=select_procedure(tree,q)?;
        self.ensure_checker(ctx,tree);
        let facts=self.facts.as_ref().ok_or("DreamChecker facts unavailable")?;
        self.reverse.ensure(tree,facts)?;
        let mut result=self.reverse.query(ctx,facts,proc,q)?;
        result["checkerRuns"]=json!(self.checker_runs);
        result["checkerElapsedMs"]=json!(self.checker_elapsed);
        Ok(result)
    }

    // Public outgoing graph reuses the already analyzed upstream edges.
    // The local syntactic visitor is deliberately not consulted here.
    pub(super) fn call_graph(&mut self,ctx:&'a dm::Context,tree:&'a ObjectTree,q:&Value)->Result<Value,String>{
        let root=select_procedure(tree,q)?;
        let depth=q["depth"].as_u64().unwrap_or(2).clamp(1,5) as usize;
        let max_nodes=q["limit"].as_u64().unwrap_or(30).clamp(1,50) as usize;
        const MAX_EDGES:usize=200;
        const MAX_BYTES:usize=100_000;
        self.ensure_checker(ctx,tree);
        let facts=self.facts.as_ref().ok_or("DreamChecker facts unavailable")?;
        let mut seen=HashSet::from([root]);
        let mut pending=VecDeque::from([(root,0usize)]);
        let mut nodes=vec![procedure_identity(root)];
        let mut edges=Vec::new();
        let mut bytes=nodes[0].to_string().len();
        if bytes>MAX_BYTES{return Err("Call graph root exceeds byte budget".into());}
        let mut truncated=false;
        let mut depth_boundary=false;
        'walk: while let Some((source,distance))=pending.pop_front(){
            if distance>=depth{
                depth_boundary|=facts.call_count(source)>0;
                continue;
            }
            for fact in facts.calls(source){
                if edges.len()>=MAX_EDGES{truncated=true;break 'walk;}
                let target=fact.target;
                let admit=!target.is_builtin()&&!seen.contains(&target)&&nodes.len()<max_nodes;
                let included=seen.contains(&target)||admit;
                let mut row=call_value(ctx,fact);
                row["source"]=procedure_identity(source);
                row["targetIncluded"]=json!(included);
                let node=admit.then(||procedure_identity(target));
                let cost=row.to_string().len()+node.as_ref().map_or(0,|v|v.to_string().len());
                if bytes+cost>MAX_BYTES{truncated=true;break 'walk;}
                bytes+=cost;
                if let Some(node)=node{
                    seen.insert(target);
                    nodes.push(node);
                    pending.push_back((target,distance+1));
                }else if !included&&!target.is_builtin(){truncated=true;}
                edges.push(row);
            }
        }
        Ok(json!({"procedure":procedure_identity(root),"source":"dreamchecker","analysisVersion":1,
            "checkerRuns":self.checker_runs,"checkerElapsedMs":self.checker_elapsed,
            "complete":false,"depth":depth,"maxNodes":max_nodes,"maxEdges":MAX_EDGES,"maxGraphItemBytes":MAX_BYTES,
            "nodes":nodes,"edges":edges,"truncated":truncated,"depthBoundary":depth_boundary,
            "unknownTargetsPossible":true,
            "coverage":"Bounded outgoing graph of DreamChecker observed selected targets. Non-exact edges are virtual candidates, not an exhaustive dispatch set. Unresolved/dynamic calls may be absent; use syntactic callees for their inventory. Builtin edges are reported but builtin targets are not expanded. No runtime execution proof."}))
    }
}

fn select_procedure<'a>(tree:&'a ObjectTree,q:&Value)->Result<ProcRef<'a>,String>{
    let path=q["path"].as_str().ok_or("Missing path")?;
    let name=q["name"].as_str().ok_or("Missing procedure name")?;
    let ty=tree.find(if path=="/"{""}else{path}).ok_or("Unknown type")?;
    let proc=if let Some(index)=q["definitionIndex"].as_u64(){
        ty.iter_self_procs().find(|p|p.name()==name && p.index() as u64==index)
    }else{ty.get_proc(name)}.ok_or("Unknown procedure or definition index")?;
    Ok(proc)
}
pub(super) fn call_value(ctx:&dm::Context,edge:CallFact<'_>)->Value{
    json!({"target":procedure_identity(edge.target),"location":loc(ctx,edge.location),
        "receiverType":if edge.receiver.is_root(){"/"}else{edge.receiver.path.as_str()},
        "dispatch":if edge.is_exact{"exact_static"}else{"virtual_candidate"},
        "newContext":edge.new_context,"inheritsReceiver":edge.inherit_receiver,
        "builtin":edge.target.is_builtin()})
}
// The enclosing summary identifies the other endpoint. Preserve counterpart
// identity by owner/name/definitionIndex, and call-site evidence, not nested IDs.
pub(super) fn compact_call(row:&Value,incoming:bool)->Value{
    let counterpart=&row[if incoming{"source"}else{"target"}];
    let point=&row["location"];
    let mut compact=json!({"name":counterpart["name"],"owner":counterpart["owner"],"definitionIndex":counterpart["definitionIndex"],
        "file":point["file"],"line":point["line"],"column":point["column"],"dispatch":row["dispatch"],
        "newContext":row["newContext"],"inheritsReceiver":row["inheritsReceiver"],"builtin":row["builtin"]});
    if incoming{compact["resolution"]=row["resolution"].clone();}
    if !row["receiverType"].is_null()&&row["receiverType"]!=row["target"]["owner"]{
        compact["receiverType"]=row["receiverType"].clone();
    }
    compact
}
pub(super) fn procedure_identity(proc:ProcRef<'_>)->Value{
    let owner=&proc.ty().get().path;
    json!({"owner":if owner.is_empty(){"/"}else{owner.as_str()},"name":proc.name(),"definitionIndex":proc.index(),
        "symbolId":if proc.is_builtin(){None}else{Some(super::position_index::proc_id(owner,proc.name(),proc.index()))}})
}
// Compact source-oriented projection; full chain in dm_get_proc_context.
fn definition_value(ctx:&dm::Context,proc:ProcRef<'_>)->Value{
    let v=proc.get();
    let mut parameters=Vec::new();
    let mut bytes=0usize;
    for param in v.parameters.iter().take(32){
        let row=json!({"name":param.name.to_string(),
            "typePath":param.var_type.type_path.iter().map(|part|part.to_string()).collect::<Vec<_>>(),
            "hasDefault":param.default.is_some(),"hasInList":param.in_list.is_some(),
            "location":loc(ctx,param.location)});
        let cost=row.to_string().len();
        if bytes+cost>16_000{break;}
        bytes+=cost;parameters.push(row);
    }
    json!({"location":loc(ctx,v.location),
        "bodyRange":v.body_range.as_ref().map(|r|json!({"start":loc(ctx,r.start),"end":loc(ctx,r.end)})),
        "parameterCount":v.parameters.len(),"parametersTruncated":parameters.len()<v.parameters.len(),
        "parameters":parameters,"isBuiltin":proc.is_builtin(),"isVarargs":proc.is_varargs(),
        "parentTarget":proc.parent_proc().map(procedure_identity)})
}
fn effect_evidence(ctx:&dm::Context,rows:&[(String,dm::Location)])->Value{
    let items:Vec<_>=rows.iter().take(32).map(|(name,location)|json!({
        "operation":bounded(name,256),"location":loc(ctx,*location)
    })).collect();
    json!({"total":rows.len(),"truncated":rows.len()>items.len(),"items":items})
}
