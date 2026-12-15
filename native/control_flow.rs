// SPDX-License-Identifier: GPL-3.0-or-later
// Statement-level CFG. No claim of expression-level or exception completeness.
use super::{loc,page};
use dreammaker as dm;
use dm::ast::{Block,Statement};
use dm::objtree::ProcRef;
use serde_json::{Value,json};
use std::collections::{BTreeSet,VecDeque};

const MAX_NODES:usize=4096;
const MAX_DEPTH:usize=128;
const ENTRY:usize=0;
const EXIT:usize=1;
const UNKNOWN:usize=2;
#[derive(Clone,Copy)]
struct LoopTargets{break_to:usize,continue_to:usize}
struct Edge{target:usize,kind:&'static str}
struct Node{kind:&'static str,location:Option<dm::Location>,edges:Vec<Edge>}
struct Builder{nodes:Vec<Node>,unsupported:BTreeSet<&'static str>}
impl Builder{
    fn new()->Self{
        Self{nodes:vec![
            Node{kind:"entry",location:None,edges:vec![]},
            Node{kind:"exit",location:None,edges:vec![]},
            Node{kind:"unknown",location:None,edges:vec![]},
        ],unsupported:BTreeSet::new()}
    }
    fn node(&mut self,kind:&'static str,at:dm::Location)->Result<usize,String>{
        if self.nodes.len()>=MAX_NODES{return Err("Control-flow node capacity exceeded".into());}
        let id=self.nodes.len();
        self.nodes.push(Node{kind,location:Some(at),edges:vec![]});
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
    fn block(&mut self,b:&Block,mut next:usize,loop_targets:Option<LoopTargets>,depth:usize)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        for s in b.iter().rev(){next=self.statement(&s.elem,s.location,next,loop_targets,depth+1)?;}
        Ok(next)
    }
    fn statement(&mut self,s:&Statement,at:dm::Location,next:usize,loop_targets:Option<LoopTargets>,depth:usize)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        match s{
            Statement::Expr(_)=>self.simple("expression",at,next),
            Statement::Var(_)|Statement::Vars(_)=>self.simple("declaration",at,next),
            Statement::Setting{..}=>self.simple("setting",at,next),
            Statement::Del(_)=>self.simple("del",at,next),
            Statement::Return(_)|Statement::Throw(_)|Statement::Crash(_)=>{
                let kind=match s{Statement::Return(_)=>"return",Statement::Throw(_)=>"throw",_=>"crash"};
                let id=self.node(kind,at)?;self.edge(id,EXIT,kind);Ok(id)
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
                let body=self.block(block,id,Some(LoopTargets{break_to:next,continue_to:id}),depth)?;
                self.edge(id,body,"true");self.edge(id,next,"false");
                Ok(if matches!(s,Statement::DoWhile{..}){body}else{id})
            }
            Statement::ForInfinite{block}=>{
                let id=self.node("loop_header",at)?;
                let body=self.block(block,id,Some(LoopTargets{break_to:next,continue_to:id}),depth)?;
                self.edge(id,body,"iterate");Ok(id)
            }
            Statement::ForLoop{init,test,inc,block}=>{
                let condition=self.node("for_condition",at)?;
                // These AST substatements have no independent statement
                // span. Their locations are explicitly the header point.
                let increment=if let Some(s)=inc{
                    self.statement(s,at,condition,Some(LoopTargets{break_to:next,continue_to:condition}),depth+1)?
                }else{condition};
                let body=self.block(block,increment,Some(LoopTargets{break_to:next,continue_to:increment}),depth)?;
                self.edge(condition,body,if test.is_some(){"true"}else{"iterate"});
                if test.is_some(){self.edge(condition,next,"false");}
                if let Some(s)=init{self.statement(s,at,condition,loop_targets,depth+1)}else{Ok(condition)}
            }
            Statement::ForList(s)=>self.iterator(&s.block,at,next,depth),
            Statement::ForKeyValue(s)=>self.iterator(&s.block,at,next,depth),
            Statement::ForRange(s)=>self.iterator(&s.block,at,next,depth),
            Statement::Break(None)|Statement::Continue(None)=>{
                let is_break=matches!(s,Statement::Break(_));
                let kind=if is_break{"break"}else{"continue"};
                if let Some(targets)=loop_targets{
                    let id=self.node(kind,at)?;
                    self.edge(id,if is_break{targets.break_to}else{targets.continue_to},kind);
                    Ok(id)
                }else{self.opaque(kind,at,next,false)}
            }
            Statement::Break(Some(_))=>self.opaque("labeled_break",at,next,false),
            Statement::Continue(Some(_))=>self.opaque("labeled_continue",at,next,false),
            Statement::Goto(_)=>self.opaque("goto",at,next,false),
            Statement::Label{..}=>self.opaque("label",at,next,true),
            Statement::Spawn{..}=>self.opaque("spawn",at,next,true),
            Statement::Switch{..}=>self.opaque("switch",at,next,true),
            Statement::TryCatch{..}=>self.opaque("try_catch",at,next,true),
        }
    }
    fn iterator(&mut self,b:&Block,at:dm::Location,next:usize,depth:usize)->Result<usize,String>{
        let id=self.node("iterator_header",at)?;
        let body=self.block(b,id,Some(LoopTargets{break_to:next,continue_to:id}),depth)?;
        self.edge(id,body,"next_item");self.edge(id,next,"exhausted");Ok(id)
    }
    fn reachable(&self)->BTreeSet<usize>{
        let mut seen=BTreeSet::from([ENTRY]);
        let mut queue=VecDeque::from([ENTRY]);
        while let Some(id)=queue.pop_front(){
            for edge in &self.nodes[id].edges{
                if seen.insert(edge.target){queue.push_back(edge.target);}
            }
        }
        seen
    }
}
pub(super) fn query(ctx:&dm::Context,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let mut b=Builder::new();
    let has_body=p.get().code.is_some();
    if let Some(code)=&p.get().code{
        let first=b.block(code,EXIT,None,0)?;b.edge(ENTRY,first,"enter");
    }
    let reachable=b.reachable();
    let edge_count:usize=b.nodes.iter().map(|n|n.edges.len()).sum();
    let rows=b.nodes.iter().enumerate().map(|(id,n)|json!({
        "id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
        "reachableInGraph":reachable.contains(&id),
        "successors":n.edges.iter().map(|e|json!({"target":e.target,"kind":e.kind})).collect::<Vec<_>>()
    })).collect();
    Ok(json!({
        "procedure":{"owner":if p.ty().is_root(){"/"}else{p.ty().path.as_str()},"name":p.name(),"definitionIndex":p.index()},
        "hasBody":has_body,"entry":ENTRY,"exit":EXIT,"unknown":UNKNOWN,"edgeCount":edge_count,
        "nodes":page(rows,offset,limit),"unsupportedConstructs":b.unsupported,
        "allStatementKindsModeled":has_body&&b.unsupported.is_empty(),"complete":false,
        "maxNodes":MAX_NODES,"maxDepth":MAX_DEPTH,
        "coverage":"Statement-level structural edges only. Conditions are not evaluated. Expression-level short circuiting, exceptions from calls, runtime scheduling and opaque subtrees are not modeled. Unreached nodes are not proof of dead code. Node IDs are deterministic within a procedure revision; for initializer/increment locations refer to their header."
    }))
}
