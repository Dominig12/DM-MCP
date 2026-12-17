// SPDX-License-Identifier: GPL-3.0-or-later
//! Reverse projection of the retained DreamChecker call tree. No AST traversal.
//! Store source/ordinal handles, not a second copy of the call facts.
use super::diagnostics::{call_value,procedure_identity,compact_call};
use dreammaker as dm;
use dm::objtree::{ObjectTree,ProcRef,TypeRef};
use dreamchecker::dm_mcp_export::{CallFact,Facts};
use serde_json::{Value,json};
use std::collections::{HashMap,HashSet,VecDeque};

const MAX_SITES:usize=2_000_000;
const MAX_PROCS:usize=500_000;
const MAX_SCAN:usize=100_000;
const MAX_BYTES:usize=100_000;
const MAX_ANCESTORS:usize=128;

#[derive(Clone,Copy)]
struct Site<'a>{source:ProcRef<'a>,ordinal:usize}

#[derive(Default)]
pub(super) struct CheckerReverse<'a>{
    incoming:HashMap<ProcRef<'a>,Vec<Site<'a>>>,
    builds:u64,hits:u64,scanned:usize,sites:usize,exact:usize,elapsed:u64,
}

impl<'a> CheckerReverse<'a>{
    pub(super) fn ensure(&mut self,tree:&'a ObjectTree,facts:&Facts<'a>)->Result<(),String>{
        if self.builds!=0{self.hits+=1;return Ok(());}
        let start=std::time::Instant::now();
        let mut next=Self::default();
        for ty in tree.iter_types(){for source in ty.iter_self_procs(){
            next.scanned+=1;
            if next.scanned>MAX_PROCS{return Err("DreamChecker reverse procedure capacity exceeded".into());}
            for (ordinal,edge) in facts.calls(source).enumerate(){
                next.sites+=1;
                if next.sites>MAX_SITES{return Err("DreamChecker reverse call capacity exceeded".into());}
                if edge.is_exact{next.exact+=1;}
                next.incoming.entry(edge.target).or_default().push(Site{source,ordinal});
            }
        }}
        // Hash maps are lookup only. Stable order for pages and shortest
        // witnesses, independent of upstream map iteration order.
        for sites in next.incoming.values_mut(){
            sites.sort_unstable_by(|a,b|a.source.ty().path.cmp(&b.source.ty().path)
                .then_with(||a.source.name().cmp(b.source.name()))
                .then_with(||a.source.index().cmp(&b.source.index()))
                .then_with(||a.ordinal.cmp(&b.ordinal)));
        }
        next.elapsed=start.elapsed().as_millis().min(u64::MAX as u128) as u64;
        next.builds=1;
        *self=next;
        Ok(())
    }
    fn stats(&self)->Value{
        json!({"source":"dreamchecker","ready":self.builds!=0,"builds":self.builds,"hits":self.hits,
            "scannedProcedures":self.scanned,"callSites":self.sites,"resolvedTargets":self.incoming.len(),
            "exactSites":self.exact,"staticCandidateSites":self.sites-self.exact,
            "maxSites":MAX_SITES,"maxProcedures":MAX_PROCS,"buildElapsedMs":self.elapsed})
    }
    fn direct(&self,target:ProcRef<'a>)->&[Site<'a>]{
        self.incoming.get(&target).map(Vec::as_slice).unwrap_or(&[])
    }

    // Ancestor selected targets only. Do not materialize the cross-product of
    // every virtual edge with all descendants. A hierarchy cap is explicit.
    fn ancestors(target:ProcRef<'a>)->(Vec<ProcRef<'a>>,bool){
        if target.ty().is_root()||!target.is_externally_visible(){return (Vec::new(),false);}
        let mut out=Vec::new();
        let mut visited=Vec::new();
        let mut parent=target.ty().parent_type();
        while let Some(ty)=parent{
            if ty.is_root(){return (out,false);}
            if visited.len()>=MAX_ANCESTORS||visited.contains(&ty){return (out,true);}
            visited.push(ty);
            if let Some(proc)=ty.get_proc(target.name()){
                if !proc.ty().is_root()&&proc!=target&&!out.contains(&proc){out.push(proc);}
            }
            parent=ty.parent_type();
        }
        (out,false)
    }
    fn within(mut ty:TypeRef<'a>,receiver:TypeRef<'a>)->(bool,bool){
        for _ in 0..MAX_ANCESTORS{
            if ty==receiver{return (true,false);}
            let Some(parent)=ty.parent_type()else{return (false,false);};
            ty=parent;
        }
        (false,true)
    }
    fn virtual_candidate(site:Site<'a>,edge:CallFact<'a>,target:ProcRef<'a>)->(bool,bool){
        if edge.is_exact{return (false,false);}
        // An inherited receiver is at least bounded by the source's
        // declaring type; do not assume any runtime receiver provenance.
        let receiver=if edge.inherit_receiver{site.source.ty()}else{edge.receiver};
        Self::within(target.ty(),receiver)
    }
    fn edge(facts:&Facts<'a>,site:Site<'a>)->Result<CallFact<'a>,String>{
        facts.call_at(site.source,site.ordinal).ok_or_else(||"DreamChecker reverse handle invalid".into())
    }
    fn row(ctx:&dm::Context,site:Site<'a>,edge:CallFact<'a>,target:ProcRef<'a>)->Value{
        let mut row=call_value(ctx,edge);
        row["source"]=procedure_identity(site.source);
        row["name"]=json!(target.name());
        row["resolution"]=json!(if edge.target!=target{"virtual_candidate"}else if edge.is_exact{"exact"}else{"static_candidate"});
        if edge.target!=target{
            row["staticTarget"]=row["target"].clone();
            row["target"]=procedure_identity(target);
        }
        row
    }
    fn page(&self,ctx:&dm::Context,facts:&Facts<'a>,target:ProcRef<'a>,virtual_only:bool,offset:usize,limit:usize,compact:bool)->Result<Value,String>{
        if !virtual_only{
            let sites=self.direct(target);
            let total=sites.len();
            let start=offset.min(total);
            let mut items=Vec::new();
            let mut bytes=0usize;
            for &site in sites.iter().skip(start).take(limit){
                let row=Self::row(ctx,site,Self::edge(facts,site)?,target);
                let row=if compact{compact_call(&row,true)}else{row};
                let cost=row.to_string().len();
                if bytes+cost>MAX_BYTES{break;}
                bytes+=cost;items.push(row);
            }
            let end=start+items.len();
            return Ok(json!({"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":items}));
        }
        let (ancestors,mut limited)=Self::ancestors(target);
        let mut items=Vec::new();
        let mut total=0usize;
        let mut examined=0usize;
        let mut bytes=0usize;
        let mut output_capped=false;
        'groups: for selected in ancestors{
            for &site in self.direct(selected){
                if examined>=MAX_SCAN{limited=true;break 'groups;}
                examined+=1;
                let edge=Self::edge(facts,site)?;
                let (matches,capped)=Self::virtual_candidate(site,edge,target);
                limited|=capped;
                if !matches{continue;}
                let index=total;total+=1;
                if index<offset||items.len()>=limit||output_capped{continue;}
                let row=Self::row(ctx,site,edge,target);
                let cost=row.to_string().len();
                if bytes+cost>MAX_BYTES{output_capped=true;continue;}
                bytes+=cost;items.push(row);
            }
        }
        let start=offset.min(total);
        let end=start+items.len();
        Ok(json!({"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
            "totalIsLowerBound":limited,"scanTruncated":limited,"examinedSites":examined,
            "oversizedItem":end==start&&start<total,"items":items}))
    }
    fn impact(&self,ctx:&dm::Context,facts:&Facts<'a>,root:ProcRef<'a>,q:&Value)->Result<Value,String>{
        let depth=q["depth"].as_u64().unwrap_or(2).clamp(1,5) as usize;
        let max_nodes=q["limit"].as_u64().unwrap_or(30).clamp(1,50) as usize;
        let include_static=q["direct"].as_bool().unwrap_or(false);
        let include_virtual=include_static&&q["includeVirtual"].as_bool().unwrap_or(false);
        let mut pending=VecDeque::from([(root,0usize,"exact")]);
        let mut seen=HashSet::from([root]);
        let mut affected=Vec::new();
        let mut examined=0usize;
        let mut bytes=0usize;
        let mut truncated=false;
        let mut depth_boundary=false;
        'walk: while let Some((target,distance,path_resolution))=pending.pop_front(){
            let (ancestors,capped)=if include_virtual{Self::ancestors(target)}else{(Vec::new(),false)};
            truncated|=capped;
            for selected in std::iter::once(target).chain(ancestors){
                for &site in self.direct(selected){
                    if examined>=MAX_SCAN{truncated=true;break 'walk;}
                    examined+=1;
                    let edge=Self::edge(facts,site)?;
                    if !include_static&&!edge.is_exact{continue;}
                    let is_virtual=selected!=target;
                    if is_virtual{
                        let (matches,capped)=Self::virtual_candidate(site,edge,target);
                        truncated|=capped;
                        if !matches{continue;}
                    }
                    if seen.contains(&site.source){continue;}
                    if distance>=depth{depth_boundary=true;continue;}
                    if affected.len()>=max_nodes{truncated=true;break 'walk;}
                    let resolution=if is_virtual||path_resolution=="virtual_candidate"{"virtual_candidate"}
                        else if edge.is_exact&&path_resolution=="exact"{"exact"}else{"static_candidate"};
                    let row=json!({"procedure":procedure_identity(site.source),"distance":distance+1,
                        "witnessResolution":resolution,"via":Self::row(ctx,site,edge,target)});
                    let cost=row.to_string().len();
                    if bytes+cost>MAX_BYTES{truncated=true;break 'walk;}
                    bytes+=cost;affected.push(row);seen.insert(site.source);
                    pending.push_back((site.source,distance+1,resolution));
                }
            }
        }
        Ok(json!({"affected":affected,"directObservedSites":self.direct(root).len(),
            "depth":depth,"maxAffected":max_nodes,"includesStaticCandidates":include_static,"includesVirtualCandidates":include_virtual,
            "examinedEdges":examined,"maxExaminedEdges":MAX_SCAN,"maxAffectedItemBytes":MAX_BYTES,"truncated":truncated,
            "depthBoundary":depth_boundary,"unknownTargetsPossible":true,
            "interpretation":"One shortest observed/candidate witness per procedure, not a complete impact proof. Virtual edges use static hierarchy bounds. Unresolved calls are not traversed or counted by DreamChecker."}))
    }
    pub(super) fn query(&self,ctx:&dm::Context,facts:&Facts<'a>,target:ProcRef<'a>,q:&Value)->Result<Value,String>{
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let mut result=json!({"procedure":procedure_identity(target),"source":"dreamchecker","analysisVersion":1,
            "index":self.stats(),"complete":false,"unknownTargetsPossible":true,
            "coverage":"Reverse projection of retained DreamChecker selected call targets, without another AST traversal. Non-exact edges and optional hierarchy expansion are candidates, not complete runtime dispatch. Unresolved/dynamic calls may be absent; use syntaxCalls or source reference tools for source evidence."});
        match q["method"].as_str(){
            Some("callers")=>{
                result["calls"]=self.page(ctx,facts,target,false,offset,limit,q["compact"].as_bool().unwrap_or(false))?;
                if q["includeVirtual"].as_bool().unwrap_or(false){result["virtualCalls"]=self.page(ctx,facts,target,true,offset,limit,false)?;}
            },
            Some("impact")=>result["impact"]=self.impact(ctx,facts,target,q)?,
            _=>return Err("Unknown DreamChecker reverse query".into())
        }
        Ok(result)
    }
}
