// SPDX-License-Identifier: GPL-3.0-or-later
// Shared statement-level graph structures for existing CFG consumers.
// Procedure dependency solvers were retired; no separate expression IR.
use dreammaker as dm;
use dm::objtree::ProcRef;
use serde_json::{Value,json};
use std::collections::BTreeSet;

#[derive(Clone,Copy)]
pub(super) struct LabelSite{pub(super) block:usize,pub(super) ordinal:usize}
#[derive(Clone,Copy)]
pub(super) struct GotoResolution{pub(super) target:usize,pub(super) direction:&'static str}
pub(super) struct LexicalBlock{
    pub(super) parent:Option<usize>,
    pub(super) region:Option<&'static str>,
    pub(super) declarations:Vec<usize>,
}
pub(super) struct Edge{pub(super) target:usize,pub(super) kind:&'static str}
#[derive(Clone,Copy,Default,PartialEq,Eq)]
pub(super) struct Effect{pub(super) reads:bool,pub(super) writes:bool}

pub(super) struct Node{
    pub(super) kind:&'static str,
    pub(super) location:Option<dm::Location>,
    pub(super) edges:Vec<Edge>,
    pub(super) effect:Effect,
    pub(super) declared_name:Option<String>,
    pub(super) label_name:Option<String>,
    pub(super) label_site:Option<LabelSite>,
    pub(super) goto_resolution:Option<GotoResolution>,
    pub(super) visible:bool,
    pub(super) scope_id:Option<usize>,
}

pub(super) struct ProcedureIdentity{
    pub(super) owner:String,
    pub(super) name:String,
    pub(super) definition_index:usize,
    pub(super) symbol_id:String,
}
impl ProcedureIdentity{
    pub(super) fn value(&self)->Value{
        json!({"owner":if self.owner.is_empty(){"/"}else{&self.owner},"name":self.name,
            "definitionIndex":self.definition_index,"symbolId":self.symbol_id})
    }
}
pub(super) struct ExecutionDomain{
    pub(super) id:usize,
    pub(super) parent_id:Option<usize>,
    pub(super) kind:&'static str,
    pub(super) entry:usize,
    pub(super) exit:usize,
    pub(super) unknown:usize,
    pub(super) launch_node:Option<usize>,
}
impl ExecutionDomain{
    pub(super) fn value(&self)->Value{
        json!({"id":self.id,"parentId":self.parent_id,"kind":self.kind,
            "entry":self.entry,"exit":self.exit,"unknown":self.unknown,"launchNode":self.launch_node})
    }
}
pub(super) struct ProcedureIr<'a>{
    pub(super) procedure:ProcedureIdentity,
    pub(super) domains:Vec<ExecutionDomain>,
    pub(super) nodes:&'a [Node],
    pub(super) lexical_blocks:&'a [LexicalBlock],
    pub(super) unsupported:&'a BTreeSet<&'static str>,
    pub(super) analysis_issues:&'a BTreeSet<&'static str>,
    pub(super) entry:usize,
    pub(super) exit:usize,
    pub(super) unknown:usize,
}
impl<'a> ProcedureIr<'a>{
    pub(super) fn new(
        p:ProcRef<'a>,
        nodes:&'a [Node],
        lexical_blocks:&'a [LexicalBlock],
        unsupported:&'a BTreeSet<&'static str>,
        analysis_issues:&'a BTreeSet<&'static str>,
        entry:usize,exit:usize,unknown:usize,
    )->Self{
        let owner=if p.ty().is_root(){"/".to_owned()}else{p.ty().path.clone()};
        let symbol_id=super::position_index::proc_id(&p.ty().path,p.name(),p.index());
        Self{
            procedure:ProcedureIdentity{owner:owner.clone(),name:p.name().to_owned(),definition_index:p.index(),symbol_id},
            domains:vec![ExecutionDomain{id:0,parent_id:None,kind:"synchronous_root",entry,exit,unknown,launch_node:None}],
            nodes,lexical_blocks,unsupported,analysis_issues,entry,exit,unknown,
        }
    }
    pub(super) fn domains_value(&self)->Value{
        json!(self.domains.iter().map(ExecutionDomain::value).collect::<Vec<_>>())
    }
}
