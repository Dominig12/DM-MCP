// SPDX-License-Identifier: GPL-3.0-or-later
// Statement-level CFG. No claim of expression-level or exception completeness.
use super::{loc,page};
use super::semantic_ir::{
    Edge,GotoResolution,LabelSite,LexicalBlock,Node,ProcedureIr,
};
use dreammaker as dm;
use dm::ast::{Block,Statement};
use dm::objtree::ProcRef;
use serde_json::{Value,json};
use petgraph::algo::dominators::simple_fast;
use petgraph::graph::{DiGraph,NodeIndex};
use petgraph::visit::{Dfs,DfsPostOrder};
use std::collections::{BTreeMap,BTreeSet};

const MAX_NODES:usize=4096;
const MAX_EDGES:usize=16_384;
const MAX_DEPTH:usize=128;
const MAX_LABEL_CANDIDATES:usize=8;
const ENTRY:usize=0;
const EXIT:usize=1;
const UNKNOWN:usize=2;
#[derive(Clone,Copy)]
struct LoopTargets{break_to:usize,continue_to:usize}
#[derive(Clone,Copy)]
struct ThrowScope{catch_entry:usize}
struct LabelScope{name:String,break_to:usize,continue_to:Option<usize>}
struct Builder{
    nodes:Vec<Node>,unsupported:BTreeSet<&'static str>,
    throw_scopes:Vec<ThrowScope>,label_scopes:Vec<LabelScope>,
    lexical_blocks:Vec<LexicalBlock>,current_site:Option<LabelSite>
}
impl Builder{
    fn new()->Self{
        Self{nodes:vec![
            Node{kind:"entry",location:None,edges:vec![],declared_name:None,label_name:None,label_site:None,goto_resolution:None,scope_id:None},
            Node{kind:"exit",location:None,edges:vec![],declared_name:None,label_name:None,label_site:None,goto_resolution:None,scope_id:None},
            Node{kind:"unknown",location:None,edges:vec![],declared_name:None,label_name:None,label_site:None,goto_resolution:None,scope_id:None},
        ],unsupported:BTreeSet::new(),throw_scopes:Vec::new(),label_scopes:Vec::new(),
            lexical_blocks:Vec::new(),current_site:None}
    }
    fn push_scope(&mut self)->Result<usize,String>{
        if self.lexical_blocks.len()>=MAX_NODES{return Err("Control-flow lexical block capacity exceeded".into());}
        let parent=self.current_site.map(|site|site.block);
        let id=self.lexical_blocks.len();
        self.lexical_blocks.push(LexicalBlock{parent,region:None,declarations:Vec::new()});
        Ok(id)
    }
    fn node(&mut self,kind:&'static str,at:dm::Location)->Result<usize,String>{
        if self.nodes.len()>=MAX_NODES{return Err("Control-flow node capacity exceeded".into());}
        let id=self.nodes.len();
        let scope_id=self.current_site.map(|site|site.block);
        self.nodes.push(Node{kind,location:Some(at),edges:vec![],declared_name:None,label_name:None,label_site:None,goto_resolution:None,scope_id});
        Ok(id)
    }
    fn edge(&mut self,from:usize,to:usize,kind:&'static str){
        self.nodes[from].edges.push(Edge{target:to,kind});
    }
    fn simple(&mut self,kind:&'static str,at:dm::Location,next:usize)->Result<usize,String>{
        let id=self.node(kind,at)?;self.edge(id,next,"next");Ok(id)
    }
    fn opaque(&mut self,kind:&'static str,at:dm::Location,next:usize,fallthrough:bool)->Result<usize,String>{
        self.unsupported.insert(kind);
        let id=self.node(kind,at)?;
        self.edge(id,UNKNOWN,"unmodeled");
        if fallthrough{self.edge(id,next,"possible_next");}
        Ok(id)
    }
    fn block(&mut self,b:&Block,next:usize,loop_targets:Option<LoopTargets>,depth:usize)->Result<usize,String>{
        self.block_with_label(b,next,loop_targets,depth,None,None)
    }
    fn block_with_label(&mut self,b:&Block,mut next:usize,loop_targets:Option<LoopTargets>,depth:usize,loop_label:Option<usize>,region:Option<&'static str>)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        let previous_site=self.current_site;
        let block_id=self.lexical_blocks.len();
        // Empty blocks can have no CFG nodes, so bound the separate inventory.
        if block_id>=MAX_NODES{return Err("Control-flow lexical block capacity exceeded".into());}
        let declarations=b.iter().enumerate().filter_map(|(i,s)|
            matches!(&s.elem,Statement::Var(_)|Statement::Vars(_)).then_some(i)).collect();
        self.lexical_blocks.push(LexicalBlock{parent:previous_site.map(|s|s.block),region,declarations});
        for (ordinal,s) in b.iter().enumerate().rev(){
            self.current_site=Some(LabelSite{block:block_id,ordinal});
            next=self.statement(&s.elem,s.location,next,loop_targets,depth+1,loop_label)?;
        }
        self.current_site=previous_site;
        Ok(next)
    }
    fn set_label_continue(&mut self,label:Option<usize>,target:usize){
        if let Some(label)=label{self.label_scopes[label].continue_to=Some(target);}
    }
    fn labeled_jump(&mut self,name:&str,at:dm::Location,next:usize,is_break:bool)->Result<usize,String>{
        let kind=if is_break{"labeled_break"}else{"labeled_continue"};
        // BYOND permits nested labels with the same spelling. The
        // nearest enclosing one wins, independently of inner loops.
        let target=match self.label_scopes.iter().rev().find(|scope|scope.name==name){
            Some(scope)=>if is_break{Some(scope.break_to)}else{scope.continue_to},
            None=>{self.unsupported.insert("unresolved_label");None},
        };
        let id=if let Some(target)=target{
            let id=self.node(kind,at)?;
            self.edge(id,target,if is_break{"break"}else{"continue"});
            id
        }else{
            if !is_break{self.unsupported.insert("labeled_continue_target");}
            self.opaque(kind,at,next,false)?
        };
        self.nodes[id].label_name=Some(name.to_owned());
        self.nodes[id].label_site=self.current_site;
        Ok(id)
    }
    fn statement(&mut self,s:&Statement,at:dm::Location,next:usize,loop_targets:Option<LoopTargets>,depth:usize,loop_label:Option<usize>)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        match s{
            Statement::Expr(_)=>self.simple("expression",at,next),
            Statement::Var(v)=>{
                let id=self.simple("declaration",at,next)?;
                self.nodes[id].declared_name=Some(v.name.to_string());
                Ok(id)
            }
            Statement::Vars(_)=>self.simple("declaration",at,next),
            Statement::Setting{..}=>self.simple("setting",at,next),
            Statement::Del(_)=>self.simple("del",at,next),
            Statement::Return(_)=>{
                let id=self.node("return",at)?;
                self.edge(id,EXIT,"return");Ok(id)
            }
            Statement::Throw(_)=>{
                let id=self.node("throw",at)?;
                // DM catch clauses have no type filter: the nearest
                // enclosing catch receives any explicit throw. A throw
                // executed inside a catch block propagates to the next
                // enclosing try/catch or leaves the procedure.
                if let Some(scope)=self.throw_scopes.last(){
                    self.edge(id,scope.catch_entry,"throw");
                }else{
                    self.edge(id,EXIT,"throw");
                }
                Ok(id)
            }
            Statement::Crash(_)=>{
                let id=self.node("crash",at)?;
                // CRASH is not a catchable DM exception.
                self.edge(id,EXIT,"crash");Ok(id)
            }
            Statement::If{arms,else_arm}=>{
                let mut otherwise=if let Some(b)=else_arm{self.block(b,next,loop_targets,depth)?}else{next};
                for (condition,body) in arms.iter().rev(){
                    let id=self.node("if_condition",condition.location)?;
                    let yes=self.block(body,next,loop_targets,depth)?;
                    self.edge(id,yes,"true");self.edge(id,otherwise,"false");otherwise=id;
                }
                Ok(otherwise)
            }
            Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{
                let id=self.node("loop_condition",condition.location)?;
                self.set_label_continue(loop_label,id);
                let body=self.block(block,id,Some(LoopTargets{break_to:next,continue_to:id}),depth)?;
                self.edge(id,body,"true");self.edge(id,next,"false");
                Ok(if matches!(s,Statement::DoWhile{..}){body}else{id})
            }
            Statement::ForInfinite{block}=>{
                let id=self.node("loop_header",at)?;
                self.set_label_continue(loop_label,id);
                let body=self.block(block,id,Some(LoopTargets{break_to:next,continue_to:id}),depth)?;
                self.edge(id,body,"iterate");Ok(id)
            }
            Statement::ForLoop{init,test,inc,block}=>{
                let outer_site=self.current_site;
                let loop_scope=self.push_scope()?;
                self.current_site=Some(LabelSite{block:loop_scope,ordinal:outer_site.map_or(0,|site|site.ordinal)});
                let condition=self.node("for_condition",at)?;
                // These AST substatements have no independent statement
                // span. Their locations are explicitly the header point.
                let increment=if let Some(s)=inc{
                    self.statement(s,at,condition,Some(LoopTargets{break_to:next,continue_to:condition}),depth+1,None)?
                }else{condition};
                self.set_label_continue(loop_label,increment);
                let body=self.block(block,increment,Some(LoopTargets{break_to:next,continue_to:increment}),depth)?;
                self.edge(condition,body,if test.is_some(){"true"}else{"iterate"});
                if test.is_some(){self.edge(condition,next,"false");}
                let result=if let Some(s)=init{
                    self.statement(s,at,condition,loop_targets,depth+1,None)?
                }else{condition};
                self.current_site=outer_site;
                Ok(result)
            }
            Statement::ForList(s)=>self.iterator(at,next,&s.block,&[(s.name.as_str(),s.var_type.is_some())],depth,loop_label),
            Statement::ForKeyValue(s)=>self.iterator(at,next,&s.block,&[(s.key.as_str(),s.var_type.is_some()),(s.value.as_str(),s.var_type.is_some())],depth,loop_label),
            Statement::ForRange(s)=>self.iterator(at,next,&s.block,&[(s.name.as_str(),s.var_type.is_some())],depth,loop_label),
            Statement::Break(None)|Statement::Continue(None)=>{
                let is_break=matches!(s,Statement::Break(_));
                let kind=if is_break{"break"}else{"continue"};
                if let Some(targets)=loop_targets{
                    let id=self.node(kind,at)?;
                    self.edge(id,if is_break{targets.break_to}else{targets.continue_to},kind);
                    Ok(id)
                }else{self.opaque(kind,at,next,false)}
            }
            Statement::Break(Some(name))=>self.labeled_jump(name.as_str(),at,next,true),
            Statement::Continue(Some(name))=>self.labeled_jump(name.as_str(),at,next,false),
            Statement::Goto(name)=>{
                let id=self.node("goto",at)?;
                self.nodes[id].label_name=Some(name.to_string());
                self.nodes[id].label_site=self.current_site;
                Ok(id)
            }
            Statement::Label{name,block}=>{
                let id=self.node("label",at)?;
                self.nodes[id].label_name=Some(name.to_string());
                self.nodes[id].label_site=self.current_site;
                let label=self.label_scopes.len();
                self.label_scopes.push(LabelScope{name:name.to_string(),break_to:next,continue_to:None});
                // Only a single directly contained loop has an unambiguous
                // continue target in this subset. Never attach a label to
                // an incidental loop nested under an if, switch or label.
                let direct_loop=(block.len()==1&&matches!(&block[0].elem,
                    Statement::While{..}|Statement::DoWhile{..}|Statement::ForInfinite{..}|
                    Statement::ForLoop{..}|Statement::ForList(_)|Statement::ForKeyValue(_)|Statement::ForRange(_)))
                    .then_some(label);
                let result=self.block_with_label(block,next,loop_targets,depth,direct_loop,None);
                self.label_scopes.pop();
                let first=result?;
                self.edge(id,first,"next");
                Ok(id)
            }
            Statement::Spawn{..}=>self.opaque("spawn",at,next,true),
            Statement::Switch{cases,default,..}=>{
                let input_id=self.node("switch_input",at)?;
                let mut otherwise=if let Some(b)=default{self.block(b,next,loop_targets,depth)?}else{next};
                // DM switch is an ordered if/else-if chain. Case arms do
                // not fall through, and unlabeled break/continue still
                // target the nearest enclosing loop rather than the switch.
                for (conditions,body) in cases.iter().rev(){
                    let id=self.node("switch_case",conditions.location)?;
                    let matched=self.block(body,next,loop_targets,depth)?;
                    self.edge(id,matched,"match");
                    self.edge(id,otherwise,"no_match");
                    otherwise=id;
                }
                self.edge(input_id,otherwise,"dispatch");
                Ok(input_id)
            }
            Statement::TryCatch{try_block,catch_params,catch_block}=>{
                let outer_site=self.current_site;
                let catch_names=match catch_bindings(catch_params){
                    Ok(names)=>names,
                    Err(reason)=>{
                        self.unsupported.insert(reason);
                        Vec::new()
                    }
                };
                let try_entry=self.node("try_entry",at)?;
                let catch_entry=self.node("catch_entry",at)?;
                let catch_scope=self.push_scope()?;
                let catch_site=Some(LabelSite{block:catch_scope,ordinal:outer_site.map_or(0,|site|site.ordinal)});
                self.current_site=catch_site;
                let mut binding_ids=Vec::with_capacity(catch_names.len());
                for name in &catch_names{
                    let id=self.node("catch_binding",at)?;
                    self.nodes[id].declared_name=Some(name.clone());
                    binding_ids.push(id);
                }
                // Exceptions thrown in catch propagate to enclosing scopes,
                // not to the catch clause they are already executing in.
                let catch_result=self.block_with_label(catch_block,next,loop_targets,depth,None,Some("catch"));
                self.current_site=outer_site;
                let catch_first=catch_result?;
                let mut target=catch_first;
                for &id in binding_ids.iter().rev(){
                    self.edge(id,target,"next");
                    target=id;
                }
                self.edge(catch_entry,target,"catch");
                self.throw_scopes.push(ThrowScope{catch_entry});
                let try_result=self.block_with_label(try_block,next,loop_targets,depth,None,Some("try"));
                self.throw_scopes.pop();
                self.current_site=outer_site;
                let try_first=try_result?;
                self.edge(try_entry,try_first,"try");
                Ok(try_entry)
            }
        }
    }
    fn iterator(&mut self,at:dm::Location,next:usize,b:&Block,
        bindings:&[(&str,bool)],depth:usize,loop_label:Option<usize>)->Result<usize,String>{
        let outer_site=self.current_site;
        let loop_scope=self.push_scope()?;
        let loop_site=Some(LabelSite{block:loop_scope,ordinal:outer_site.map_or(0,|site|site.ordinal)});
        let input=self.node("iterator_input",at)?;
        self.current_site=loop_site;
        // Evaluate inputs once, then test availability before *every*
        // binding, including iterations reached through continue.
        let header=self.node("iterator_next",at)?;
        let mut binding_ids=Vec::with_capacity(bindings.len());
        for (name,var_type) in bindings{
            let id=self.node("iterator_binding",at)?;
            if *var_type{self.nodes[id].declared_name=Some((*name).to_owned());}
            binding_ids.push(id);
        }
        let Some(&first)=binding_ids.first()else{return Err("Iterator loop has no bindings".into());};
        self.set_label_continue(loop_label,header);
        let body=self.block(b,header,Some(LoopTargets{break_to:next,continue_to:header}),depth)?;
        for (i,&id) in binding_ids.iter().enumerate(){
            let target=binding_ids.get(i+1).copied().unwrap_or(body);
            self.edge(id,target,"next");
        }
        self.edge(input,header,"next");
        self.edge(header,first,"next_item");
        self.edge(header,next,"exhausted");
        self.current_site=outer_site;
        Ok(input)
    }
    fn build_body(&mut self,code:&Block)->Result<(),String>{
        let first=self.block(code,EXIT,None,0)?;
        self.edge(ENTRY,first,"enter");
        self.resolve_gotos();
        Ok(())
    }
    fn ancestors(&self,mut block:usize)->Vec<usize>{
        let mut result=vec![block];
        while let Some(parent)=self.lexical_blocks[block].parent{
            result.push(parent);block=parent;
        }
        result
    }
    fn label_inventory(&self)->BTreeMap<String,Vec<usize>>{
        let mut labels:BTreeMap<String,Vec<usize>>=BTreeMap::new();
        for (id,node) in self.nodes.iter().enumerate(){
            if node.kind=="label"{
                if let Some(name)=node.label_name.as_deref(){labels.entry(name.to_owned()).or_default().push(id);}
            }
        }
        labels
    }
    fn exception_regions(&self,block:usize)->Vec<usize>{
        let mut regions:Vec<_>=self.ancestors(block).into_iter()
            .filter(|&id|self.lexical_blocks[id].region.is_some()).collect();
        regions.reverse();
        regions
    }
    fn direct_declarations_between(&self,block:usize,a:LabelSite,b:LabelSite)->usize{
        let lo=a.ordinal.min(b.ordinal);
        let hi=a.ordinal.max(b.ordinal);
        self.lexical_blocks[block].declarations.iter().filter(|&&i|i>lo&&i<hi).count()
    }
    fn classify_goto(&self,source:LabelSite,name:&str,labels:&BTreeMap<String,Vec<usize>>,opaque_spawn:bool)->(&'static str,Option<GotoResolution>){
        if opaque_spawn{return ("opaque_spawn_present",None);}
        let ids=labels.get(name).map(Vec::as_slice).unwrap_or(&[]);
        if ids.is_empty(){return ("missing_same_name_label",None);}
        if ids.len()!=1{return ("ambiguous_same_name_label",None);}
        let target=ids[0];
        let Some(target_site)=self.nodes[target].label_site else{return ("label_site_unavailable",None);};
        if target_site.block!=source.block{return ("not_same_lexical_block",None);}
        if target_site.ordinal==source.ordinal{return ("same_statement_site",None);}
        if self.exception_regions(source.block)!=self.exception_regions(target_site.block){return ("different_exception_region",None);}
        if self.direct_declarations_between(source.block,source,target_site)!=0{return ("direct_declaration_between",None);}
        let direction=if target_site.ordinal>source.ordinal{"forward"}else{"backward"};
        ("unique_same_block_without_crossed_declaration_or_opaque_spawn",Some(GotoResolution{target,direction}))
    }
    fn resolve_gotos(&mut self){
        let labels=self.label_inventory();
        let opaque_spawn=self.unsupported.contains("spawn");
        let goto_ids:Vec<_>=self.nodes.iter().enumerate()
            .filter_map(|(id,n)|(n.kind=="goto").then_some(id)).collect();
        for id in goto_ids{
            let resolution=match (self.nodes[id].label_site,self.nodes[id].label_name.clone()){
                (Some(source),Some(name))=>self.classify_goto(source,&name,&labels,opaque_spawn).1,
                _=>None,
            };
            if let Some(resolved)=resolution{
                self.nodes[id].goto_resolution=Some(resolved);
                self.edge(id,resolved.target,"goto");
            }else{
                self.unsupported.insert("goto");
                self.edge(id,UNKNOWN,"unmodeled");
            }
        }
    }
    fn goto_evidence(&self,id:usize,source:LabelSite,name:&str,labels:&BTreeMap<String,Vec<usize>>)->Value{
        let ids=labels.get(name).map(Vec::as_slice).unwrap_or(&[]);
        let source_ancestors=self.ancestors(source.block);
        let source_regions=self.exception_regions(source.block);
        let candidates:Vec<_>=ids.iter().take(MAX_LABEL_CANDIDATES).filter_map(|&id|{
            let target=self.nodes[id].label_site?;
            let target_ancestors=self.ancestors(target.block);
            let target_regions=self.exception_regions(target.block);
            let relation=if source.block==target.block{"same_block"}
                else if source_ancestors.contains(&target.block){"ancestor_block"}
                else if target_ancestors.contains(&source.block){"descendant_block"}
                else{"other_block"};
            let crossed=if source.block==target.block{
                Some(self.direct_declarations_between(source.block,source,target))
            }else{None};
            Some(json!({"nodeId":id,"blockId":target.block,"statementOrdinal":target.ordinal,
                "relation":relation,"sameExceptionRegion":source_regions==target_regions,
                "directDeclarationsBetween":crossed}))
        }).collect();
        let resolution=self.nodes[id].goto_resolution;
        let reason=self.classify_goto(source,name,labels,self.unsupported.contains("spawn")).0;
        json!({"status":if resolution.is_some(){"resolved_same_block"}else{"review_only"},
            "resolvedNodeId":resolution.map(|r|r.target),"direction":resolution.map(|r|r.direction),
            "reason":reason,
            "sourceBlockId":source.block,"sourceStatementOrdinal":source.ordinal,
            "candidateCount":ids.len(),"candidates":candidates,"candidatesTruncated":ids.len()>MAX_LABEL_CANDIDATES,
            "opaqueSpawnPresent":self.unsupported.contains("spawn"),"complete":false})
    }
    fn reachable(&self)->Result<BTreeSet<usize>,String>{
        let graph=bounded_graph(&self.nodes)?;
        let mut dfs=Dfs::new(&graph,NodeIndex::new(ENTRY));
        let mut seen=BTreeSet::new();
        while let Some(node)=dfs.next(&graph){seen.insert(node.index());}
        Ok(seen)
    }
    pub(super) fn ir<'a>(&'a self,p:ProcRef<'a>)->ProcedureIr<'a>{
        ProcedureIr::new(
            p,
            &self.nodes,&self.lexical_blocks,&self.unsupported,
            ENTRY,EXIT,UNKNOWN,
        )
    }
}

pub(super) fn query(ctx:&dm::Context,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let mut b=Builder::new();
    let has_body=p.get().code.is_some();
    if let Some(code)=&p.get().code{
        b.build_body(code)?;
    }
    let ir=b.ir(p);
    let reachable=b.reachable()?;
    let edge_count:usize=ir.nodes.iter().map(|n|n.edges.len()).sum();
    let labels=b.label_inventory();
    let rows=ir.nodes.iter().enumerate().map(|(id,n)|json!({
        "id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
        "declaredName":n.declared_name,"labelName":n.label_name,
        "labelSite":n.label_site.map(|s|json!({"blockId":s.block,"statementOrdinal":s.ordinal})),
        "lexicalScopeId":n.scope_id,"domainId":0,
        "gotoEvidence":if n.kind=="goto"{n.label_site.zip(n.label_name.as_deref()).map(|(s,name)|b.goto_evidence(id,s,name,&labels))}else{None},
        "reachableInGraph":reachable.contains(&id),
        "asyncBoundary":n.kind=="spawn",
        "successors":n.edges.iter().map(|e|json!({"target":e.target,"kind":e.kind})).collect::<Vec<_>>()
    })).collect();
    Ok(json!({
        "procedure":ir.procedure.value(),"semanticIrVersion":1,"executionDomains":ir.domains_value(),
        "hasBody":has_body,"entry":ir.entry,"exit":ir.exit,"unknown":ir.unknown,"lexicalBlockCount":ir.lexical_blocks.len(),"edgeCount":edge_count,
        "nodes":page(rows,offset,limit),"unsupportedConstructs":b.unsupported,
        "allStatementKindsModeled":has_body&&b.unsupported.is_empty(),"complete":false,
        "maxNodes":MAX_NODES,"maxEdges":MAX_EDGES,"maxDepth":MAX_DEPTH,"schedulingModeled":false,
        "coverage":"Statement-level structural edges only. Conditions are not evaluated. DM-syntax switch statements model one selector input and ordered non-fallthrough case/default branches; C-like case/fallthrough syntax, expression-level short circuiting, implicit runtime exceptions from expressions and calls, runtime scheduling and opaque subtrees are not modeled. Structured for loops model init/test/increment, one-time iterator input, a per-iteration next/exhausted header, per-variable binding nodes, and break/continue targets; initializer/increment and iterator locations refer to their header. Label nodes expand lexical bodies; labelName records label and jump names. Labeled break exits the nearest enclosing same-name block. Labeled continue targets the next-iteration point only when that label contains exactly one direct loop (including its increment/test or iterator-next header). Nonenclosing labels and other labeled continue shapes remain unsupported with unmodeled edges. Goto resolves a forward or backward target edge only for one unique same-name modeled label in the same lexical block, with no direct declaration between jump and label, matching exception regions, and no opaque spawn present in the procedure. Other goto shapes retain an explicit unmodeled edge and unsupported goto. GotoEvidence inventories up to eight same-name modeled label nodes, lexical block relationships, same exception region and direct same-block declaration counts; resolved targets have status resolved_same_block, while other evidence has status review_only and a structured reason. Opaque spawn bodies are excluded. Spawn nodes mark an asynchronous boundary; delay expression effects, spawned body, interleaving and exception propagation are not modeled, so a spawn remains an unsupported construct with an unmodeled unknown edge. Try/catch models try and catch entry nodes, catch parameter binding nodes, and explicit throw edges to the nearest enclosing catch; catch clauses are entered only by explicit throws in the modeled CFG, throw edges in a catch block propagate to the next enclosing catch or EXIT, and CRASH always exits without being catchable. Catch parameter type paths are declarations, not exception filters; multiple catch parameters are unsupported. Unreached nodes are not proof of dead code. Node IDs are deterministic within a procedure revision."
    }))
}

// Catch parameters are paths ending in the variable name. The language
// accepts an optional value binding; more than one parameter is reported
// by upstream as a warning and is treated as unsupported here.
fn catch_bindings(params:&[dm::ast::AbsolutePath])->Result<Vec<String>,&'static str>{
    if params.len()>1{return Err("multiple_catch_parameters");}
    let Some(param)=params.first()else{return Ok(Vec::new());};
    let Some((name,_))=param.as_slice().split_last()else{return Err("unsupported_catch_parameter");};
    if name.as_str().is_empty(){return Err("unsupported_catch_parameter");}
    Ok(vec![name.to_string()])
}
const MAX_FRONTIER_WORK:usize=4_000_000;
const MAX_FRONTIER_ENTRIES:usize=131_072;
struct Dominance{
    idom:Vec<Option<usize>>,
    frontier:Vec<BTreeSet<usize>>,
    predecessors:Vec<Vec<usize>>,
    rpo:Vec<usize>,
    frontier_work:usize,
}
fn frontier_tick(work:&mut usize)->Result<(),String>{
    *work+=1;
    if *work>MAX_FRONTIER_WORK{Err("Dominance frontier work budget exceeded".into())}else{Ok(())}
}
// Preserve revision-local node IDs; the graph is a projection, not a second IR.
// Petgraph owns traversal and immediate dominators. Limit input size before
// allocation; the host timeout bounds the library call, not a fake step counter.
fn bounded_graph(nodes:&[Node])->Result<DiGraph<(),()>,String>{
    if nodes.is_empty()||nodes.len()>MAX_NODES{return Err("Control-flow graph node capacity exceeded".into());}
    let edge_count=nodes.iter().try_fold(0usize,|count,n|count.checked_add(n.edges.len()))
        .filter(|&count|count<=MAX_EDGES).ok_or("Control-flow graph edge capacity exceeded")?;
    let mut graph=DiGraph::with_capacity(nodes.len(),edge_count);
    for _ in nodes{graph.add_node(());}
    for (id,node) in nodes.iter().enumerate(){
        for edge in &node.edges{
            if edge.target>=nodes.len(){return Err("Invalid control-flow edge".into());}
            graph.add_edge(NodeIndex::new(id),NodeIndex::new(edge.target),());
        }
    }
    Ok(graph)
}
impl Dominance{
    fn build(nodes:&[Node])->Result<Self,String>{
        let count=nodes.len();
        let graph=bounded_graph(nodes)?;
        let entry=NodeIndex::new(ENTRY);
        let dom=simple_fast(&graph,entry);
        let mut traversal=DfsPostOrder::new(&graph,entry);
        let mut rpo=Vec::new();
        while let Some(node)=traversal.next(&graph){rpo.push(node.index());}
        rpo.reverse();
        let mut idom=vec![None;count];
        idom[ENTRY]=Some(ENTRY);
        for &id in rpo.iter().skip(1){
            idom[id]=Some(dom.immediate_dominator(NodeIndex::new(id))
                .ok_or("Missing reachable dominator")?.index());
        }
        let mut predecessors=vec![Vec::<usize>::new();count];
        for &id in &rpo{
            for edge in &nodes[id].edges{predecessors[edge.target].push(id);}
        }
        for pred in &mut predecessors{pred.sort_unstable();pred.dedup();}
        let mut work=0usize;
        let mut frontier=vec![BTreeSet::new();count];
        let mut entries=0usize;
        for &join in &rpo{
            if predecessors[join].len()<2{continue;}
            let stop=idom[join].ok_or("Missing join dominator")?;
            for &pred in &predecessors[join]{
                let mut runner=pred;
                while runner!=stop{
                    frontier_tick(&mut work)?;
                    if frontier[runner].insert(join){
                        entries+=1;
                        if entries>MAX_FRONTIER_ENTRIES{return Err("Dominance frontier capacity exceeded".into());}
                    }
                    let parent=idom[runner].ok_or("Missing frontier dominator")?;
                    if parent==runner{return Err("Invalid dominator chain".into());}
                    runner=parent;
                }
            }
        }
        Ok(Self{idom,frontier,predecessors,rpo,frontier_work:work})
    }
}
pub(super) fn dominators(ctx:&dm::Context,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let code=p.get().code.as_ref().ok_or("Procedure has no parsed body")?;
    let mut b=Builder::new();
    b.build_body(code)?;
    let ir=b.ir(p);
    let d=Dominance::build(ir.nodes)?;
    let mut children=vec![Vec::<usize>::new();ir.nodes.len()];
    for (id,parent) in d.idom.iter().enumerate(){
        if let Some(parent)=parent{if *parent!=id{children[*parent].push(id);}}
    }
    let mut rank=vec![None;ir.nodes.len()];
    for (i,&id) in d.rpo.iter().enumerate(){rank[id]=Some(i);}
    let rows=ir.nodes.iter().enumerate().map(|(id,n)|json!({
        "id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
        "reachableInGraph":d.idom[id].is_some(),"reversePostorder":rank[id],
        "immediateDominator":if id==ENTRY{None}else{d.idom[id]},
        "dominatorChildren":children[id],"predecessors":d.predecessors[id],
        "dominanceFrontier":d.frontier[id]
    })).collect();
    Ok(json!({
        "procedure":{"owner":if p.ty().is_root(){"/".to_owned()}else{p.ty().path.clone()},"name":p.name(),"definitionIndex":p.index(),
            "symbolId":super::position_index::proc_id(&p.ty().path,p.name(),p.index())},
        "semanticIrVersion":1,
        "entry":ENTRY,"reachableNodes":d.rpo.len(),"unreachableNodes":ir.nodes.len()-d.rpo.len(),
        "nodes":page(rows,offset,limit),"solver":"petgraph-simple-fast-v1",
        "frontierWork":d.frontier_work,"maxFrontierWork":MAX_FRONTIER_WORK,
        "maxNodes":MAX_NODES,"maxEdges":MAX_EDGES,"maxFrontierEntries":MAX_FRONTIER_ENTRIES,
        "allStatementKindsModeled":b.unsupported.is_empty(),"unsupportedConstructs":b.unsupported,"complete":false,
        "coverage":"Immediate dominators and dominance frontiers of the modeled statement CFG. Only reachable predecessors are included. Entry and unreachable nodes have null immediateDominator. Opaque control flow, implicit exceptions, scheduling, expression-level branches and runtime feasibility are not modeled; not a runtime dominance guarantee."
    }))
}
