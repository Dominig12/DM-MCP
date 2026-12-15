// SPDX-License-Identifier: GPL-3.0-or-later
// Statement-level CFG. No claim of expression-level or exception completeness.
use super::{loc,page};
use dreammaker as dm;
use dm::ast::{Block,Statement,Expression,Term,Follow,UnaryOp,AssignOp};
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
#[derive(Clone,Copy,Default)]
struct Effect{reads:bool,writes:bool}
struct Node{kind:&'static str,location:Option<dm::Location>,edges:Vec<Edge>,effect:Effect}
struct Builder{nodes:Vec<Node>,unsupported:BTreeSet<&'static str>,binding:Option<String>,local_declarations:usize,analysis_issues:BTreeSet<&'static str>}
impl Builder{
    fn new(binding:Option<&str>)->Self{
        Self{nodes:vec![
            Node{kind:"entry",location:None,edges:vec![],effect:Effect::default()},
            Node{kind:"exit",location:None,edges:vec![],effect:Effect::default()},
            Node{kind:"unknown",location:None,edges:vec![],effect:Effect::default()},
        ],unsupported:BTreeSet::new(),binding:binding.map(str::to_owned),local_declarations:0,analysis_issues:BTreeSet::new()}
    }
    fn node(&mut self,kind:&'static str,at:dm::Location)->Result<usize,String>{
        if self.nodes.len()>=MAX_NODES{return Err("Control-flow node capacity exceeded".into());}
        let id=self.nodes.len();
        self.nodes.push(Node{kind,location:Some(at),edges:vec![],effect:Effect::default()});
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
    fn effect(&mut self,id:usize,e:&Expression,statement:bool){
        let Some(name)=self.binding.as_deref()else{return;};
        let mut budget=512;
        match expression_effect(e,name,statement,0,&mut budget){
            Ok(effect)=>self.nodes[id].effect=effect,
            Err(reason)=>{self.analysis_issues.insert(reason);}
        }
    }
    fn declaration(&mut self,id:usize,v:&dm::ast::VarStatement){
        let Some(name)=self.binding.as_deref()else{return;};
        let selected=v.name.as_str()==name;
        if let Some(e)=&v.value{self.effect(id,e,false);}
        if selected{
            self.local_declarations+=1;
            if v.var_type.flags.is_static()||v.var_type.flags.is_const(){self.analysis_issues.insert("static_or_const_binding");}
            if self.nodes[id].effect.reads{self.analysis_issues.insert("self_referencing_initializer");}
            self.nodes[id].effect.writes=true;
        }
    }
    fn unsupported_analysis(&mut self,reason:&'static str){
        if self.binding.is_some(){self.analysis_issues.insert(reason);}
    }
    fn block(&mut self,b:&Block,mut next:usize,loop_targets:Option<LoopTargets>,depth:usize)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        for s in b.iter().rev(){next=self.statement(&s.elem,s.location,next,loop_targets,depth+1)?;}
        Ok(next)
    }
    fn statement(&mut self,s:&Statement,at:dm::Location,next:usize,loop_targets:Option<LoopTargets>,depth:usize)->Result<usize,String>{
        if depth>=MAX_DEPTH{return Err("Control-flow nesting limit exceeded".into());}
        match s{
            Statement::Expr(e)=>{let id=self.simple("expression",at,next)?;self.effect(id,e,true);Ok(id)}
            Statement::Var(v)=>{let id=self.simple("declaration",at,next)?;self.declaration(id,v);Ok(id)}
            Statement::Vars(_)=>{self.unsupported_analysis("multiple_declaration");self.simple("declaration",at,next)}
            Statement::Setting{..}=>{self.unsupported_analysis("setting");self.simple("setting",at,next)}
            Statement::Del(_)=>{self.unsupported_analysis("del");self.simple("del",at,next)}
            Statement::Return(_)|Statement::Throw(_)|Statement::Crash(_)=>{
                let kind=match s{Statement::Return(_)=>"return",Statement::Throw(_)=>"throw",_=>"crash"};
                let id=self.node(kind,at)?;
                match s{
                    Statement::Return(Some(e))=>self.effect(id,e,false),
                    Statement::Return(None)=>{},
                    _=>self.unsupported_analysis("throw_or_crash"),
                }
                self.edge(id,EXIT,kind);Ok(id)
            }
            Statement::If{arms,else_arm}=>{
                let mut otherwise=if let Some(b)=else_arm{self.block(b,next,loop_targets,depth)?}else{next};
                for (condition,body) in arms.iter().rev(){
                    let id=self.node("if_condition",condition.location)?;
                    self.effect(id,&condition.elem,false);
                    let yes=self.block(body,next,loop_targets,depth)?;
                    self.edge(id,yes,"true");self.edge(id,otherwise,"false");otherwise=id;
                }
                Ok(otherwise)
            }
            Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{
                let id=self.node("loop_condition",condition.location)?;
                self.effect(id,&condition.elem,false);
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
                self.unsupported_analysis("for_loop_header");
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
        self.unsupported_analysis("implicit_iterator_writes");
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
    let mut b=Builder::new(None);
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

// Strict initial subset: single unshadowed local slot or parameter, plain
// scalar expression syntax, no references/calls/indirect or nested writes.
fn simple_ident(e:&Expression)->Option<&str>{
    if let Expression::Base{term,follow}=e{
        if follow.is_empty(){if let Term::Ident(n)=&term.elem{return Some(n.as_str());}}
    }
    None
}
fn expression_effect(e:&Expression,name:&str,statement:bool,depth:usize,budget:&mut usize)->Result<Effect,&'static str>{
    if depth>=64||*budget==0{return Err("expression_budget");}
    *budget-=1;
    let read=|reads|Ok(Effect{reads,writes:false});
    match e{
        Expression::BinaryOp{lhs,rhs,..}=>{
            let a=expression_effect(lhs,name,false,depth+1,budget)?;
            let b=expression_effect(rhs,name,false,depth+1,budget)?;
            read(a.reads||b.reads)
        }
        Expression::AssignOp{op,lhs,rhs} if statement=>{
            let dest=simple_ident(lhs).ok_or("indirect_assignment")?;
            if matches!(op,AssignOp::AssignInto|AssignOp::AndAssign|AssignOp::OrAssign){return Err("conditional_or_reference_assignment");}
            let input=expression_effect(rhs,name,false,depth+1,budget)?;
            Ok(Effect{reads:input.reads||(dest==name&&*op!=AssignOp::Assign),writes:dest==name})
        }
        Expression::AssignOp{..}=>Err("nested_assignment"),
        Expression::TernaryOp{cond,if_,else_}=>{
            let a=expression_effect(cond,name,false,depth+1,budget)?;
            let b=expression_effect(if_,name,false,depth+1,budget)?;
            let c=expression_effect(else_,name,false,depth+1,budget)?;
            read(a.reads||b.reads||c.reads)
        }
        Expression::Base{term,follow}=>{
            if statement&&follow.len()==1&&matches!(&follow[0].elem,Follow::Unary(UnaryOp::PreIncr|UnaryOp::PostIncr|UnaryOp::PreDecr|UnaryOp::PostDecr)){
                if let Term::Ident(n)=&term.elem{
                    return Ok(Effect{reads:n.as_str()==name,writes:n.as_str()==name});
                }
            }
            if !follow.iter().all(|f|matches!(&f.elem,Follow::Unary(UnaryOp::Neg|UnaryOp::Not|UnaryOp::BitNot))){
                return Err("complex_or_indirect_expression");
            }
            match &term.elem{
                Term::Ident(n) if !matches!(n.as_str(),"args"|"arglist")=>read(n.as_str()==name),
                Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>read(false),
                Term::Expr(inner)=>expression_effect(inner,name,false,depth+1,budget),
                _=>Err("opaque_term"),
            }
        }
    }
}
const MAX_DEFINITIONS:usize=256;
const MAX_STEPS:usize=1_000_000;
pub(super) fn reaching(ctx:&dm::Context,p:ProcRef,name:&str,offset:usize,limit:usize)->Result<Value,String>{
    if name.is_empty()||name.len()>128||!name.bytes().enumerate().all(|(i,c)|c==b'_'||c.is_ascii_alphabetic()||(i>0&&c.is_ascii_digit())){
        return Err("Expected an ASCII variable identifier".into());
    }
    let code=p.get().code.as_ref().ok_or("Procedure has no parsed body")?;
    let params=p.get().parameters.iter().filter(|v|v.name.as_str()==name).count();
    let mut b=Builder::new(Some(name));
    let first=b.block(code,EXIT,None,0)?;
    b.edge(ENTRY,first,"enter");
    let binding_kind=if params==1&&b.local_declarations==0{
        b.nodes[ENTRY].effect.writes=true;"parameter"
    }else if params==0&&b.local_declarations==1&&code.iter().next().is_some_and(|s|
        matches!(&s.elem,Statement::Var(v) if v.name.as_str()==name)){
        "local"
    }else{
        b.analysis_issues.insert("ambiguous_or_unsupported_binding");"unknown"
    };
    let procedure=json!({"owner":if p.ty().is_root(){"/"}else{p.ty().path.as_str()},"name":p.name(),"definitionIndex":p.index()});
    if !b.unsupported.is_empty()||!b.analysis_issues.is_empty(){
        return Ok(json!({"procedure":procedure,"variable":name,"bindingKind":binding_kind,
            "status":"unsupported","complete":false,"unsupportedConstructs":b.unsupported,
            "analysisIssues":b.analysis_issues,"nodes":page(Vec::new(),offset,limit)}));
    }
    let defs:Vec<_>=b.nodes.iter().enumerate().filter_map(|(id,n)|n.effect.writes.then_some(id)).collect();
    if defs.len()>MAX_DEFINITIONS{return Err("Reaching-definition capacity exceeded".into());}
    let mut def_bits=vec![[0u64;4];b.nodes.len()];
    for (bit,id) in defs.iter().enumerate(){def_bits[*id][bit/64]|=1u64<<(bit%64);}
    // May analysis: IN is the union of predecessor OUT; a definite slot
    // write kills all previous definitions of this binding and generates self.
    let mut incoming=vec![[0u64;4];b.nodes.len()];
    let mut seen=vec![false;b.nodes.len()];
    let mut queued=vec![false;b.nodes.len()];
    let mut queue=VecDeque::from([ENTRY]);
    seen[ENTRY]=true;queued[ENTRY]=true;
    let mut steps=0usize;
    while let Some(id)=queue.pop_front(){
        queued[id]=false;steps+=1;
        if steps>MAX_STEPS{return Err("Reaching-definition convergence budget exceeded".into());}
        let out=if b.nodes[id].effect.writes{def_bits[id]}else{incoming[id]};
        for edge in &b.nodes[id].edges{
            let target=edge.target;
            let mut changed=!seen[target];seen[target]=true;
            for k in 0..4{
                let merged=incoming[target][k]|out[k];
                changed|=merged!=incoming[target][k];
                incoming[target][k]=merged;
            }
            if changed&&!queued[target]{queued[target]=true;queue.push_back(target);}
        }
    }
    let rows=b.nodes.iter().enumerate().map(|(id,n)|{
        let reached:Vec<_>=defs.iter().enumerate().filter_map(|(bit,d)|
            (incoming[id][bit/64]&(1u64<<(bit%64))!=0).then_some(*d)).collect();
        json!({"id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
            "reachableInGraph":seen[id],"reads":n.effect.reads,"defines":n.effect.writes,
            "reachingDefinitions":reached})
    }).collect();
    Ok(json!({"procedure":procedure,"variable":name,"bindingKind":binding_kind,"status":"analyzed","complete":false,
        "definitions":defs,"iterations":steps,"maxDefinitions":MAX_DEFINITIONS,"maxIterations":MAX_STEPS,"nodes":page(rows,offset,limit),
        "coverage":"May-reaching definitions before statement execution, on the modeled CFG only. Definition IDs equal CFG node IDs. Accepts a single unshadowed parameter or first-statement local; rejects unsupported statements, ambiguous binding, complex expressions and indirect writes. No constant condition evaluation, implicit exception/control transfer, operator side effects or runtime proof."}))
}
