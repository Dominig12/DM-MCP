// SPDX-License-Identifier: GPL-3.0-or-later
// Shared semantic IR structures extracted from the CFG builder. The first
// slice keeps deterministic revision-local node/domain identities and a
// bounded linear-scalar summary subset; spawn execution domains and
// expression-level CFG nodes are intentionally not claimed yet.
use dreammaker as dm;
use dm::ast::{Expression,Term,Follow,UnaryOp,AssignOp};
use dm::objtree::ProcRef;
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet};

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

#[derive(Clone,Debug)]
pub(super) enum IrExpr{
    Const,
    Var(String),
    Unary(Box<IrExpr>),
    Binary(Box<IrExpr>,Box<IrExpr>),
    Ternary(Box<IrExpr>,Box<IrExpr>,Box<IrExpr>),
}
#[derive(Clone,Debug)]
pub(super) enum IrStmtOp{
    Declare{name:String,init:Option<IrExpr>},
    Assign{name:String,rhs:IrExpr},
    Return(IrExpr),
    Unsupported,
}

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
    pub(super) stmt:Option<IrStmtOp>,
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
    pub(super) parameters:Vec<String>,
    pub(super) varargs:bool,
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
        parameters:Vec<String>,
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
            parameters,
            varargs:p.is_varargs(),
            domains:vec![ExecutionDomain{id:0,parent_id:None,kind:"synchronous_root",entry,exit,unknown,launch_node:None}],
            nodes,lexical_blocks,unsupported,analysis_issues,entry,exit,unknown,
        }
    }
    pub(super) fn domains_value(&self)->Value{
        json!(self.domains.iter().map(ExecutionDomain::value).collect::<Vec<_>>())
    }
}

const MAX_IR_EXPR_DEPTH:usize=64;
pub(super) const MAX_IR_EXPR_WORK:usize=8192;
pub(super) const MAX_IR_SUBSET_LOCALS:usize=64;
pub(super) const MAX_IR_SUBSET_STATEMENTS:usize=64;

fn ir_expr(e:&Expression,depth:usize,work:&mut usize)->Option<IrExpr>{
    if depth>=MAX_IR_EXPR_DEPTH||*work==0{return None;}
    *work-=1;
    match e{
        Expression::BinaryOp{lhs,rhs,..}=>Some(IrExpr::Binary(
            Box::new(ir_expr(lhs,depth+1,work)?),Box::new(ir_expr(rhs,depth+1,work)?))),
        Expression::TernaryOp{cond,if_,else_}=>Some(IrExpr::Ternary(
            Box::new(ir_expr(cond,depth+1,work)?),Box::new(ir_expr(if_,depth+1,work)?),
            Box::new(ir_expr(else_,depth+1,work)?))),
        Expression::AssignOp{..}=>None,
        Expression::Base{term,follow}=>{
            if !follow.iter().all(|f|matches!(&f.elem,Follow::Unary(UnaryOp::Neg|UnaryOp::Not|UnaryOp::BitNot))){
                return None;
            }
            let inner=match &term.elem{
                Term::Ident(n)=>IrExpr::Var(n.to_string()),
                Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>IrExpr::Const,
                Term::Expr(inner)=>ir_expr(inner,depth+1,work)?,
                _=>return None,
            };
            if follow.is_empty(){Some(inner)}else{Some(IrExpr::Unary(Box::new(inner)))}
        }
    }
}
pub(super) fn ir_declare_op(v:&dm::ast::VarStatement,work:&mut usize)->IrStmtOp{
    if v.var_type.flags.is_static()||v.var_type.flags.is_const(){return IrStmtOp::Unsupported;}
    match &v.value{
        None=>IrStmtOp::Declare{name:v.name.to_string(),init:None},
        Some(e)=>match ir_expr(e,0,work){
            Some(init)=>IrStmtOp::Declare{name:v.name.to_string(),init:Some(init)},
            None=>IrStmtOp::Unsupported,
        },
    }
}
pub(super) fn ir_expression_stmt_op(e:&Expression,work:&mut usize)->IrStmtOp{
    let Expression::AssignOp{op:AssignOp::Assign,lhs,rhs}=e else{return IrStmtOp::Unsupported;};
    let Expression::Base{term,follow}=&**lhs else{return IrStmtOp::Unsupported;};
    if !follow.is_empty(){return IrStmtOp::Unsupported;}
    let Term::Ident(name)=&term.elem else{return IrStmtOp::Unsupported;};
    match ir_expr(rhs,0,work){
        Some(rhs)=>IrStmtOp::Assign{name:name.to_string(),rhs},
        None=>IrStmtOp::Unsupported,
    }
}
pub(super) fn ir_return_op(e:&Expression,work:&mut usize)->IrStmtOp{
    match ir_expr(e,0,work){
        Some(expr)=>IrStmtOp::Return(expr),
        None=>IrStmtOp::Unsupported,
    }
}

#[derive(Clone,Copy,PartialEq,Eq)]
pub(super) struct IrChannels{
    pub(super) normal:bool,
    pub(super) return_mask:u32,
    pub(super) return_control_mask:u32,
    pub(super) throw:bool,
    pub(super) throw_mask:u32,
    pub(super) throw_control_mask:u32,
    pub(super) crash:bool,
}

fn eval_ir_expr(e:&IrExpr,env:&BTreeMap<String,u32>)->Result<u32,&'static str>{
    match e{
        IrExpr::Const=>Ok(0),
        IrExpr::Var(name)=>env.get(name).copied().ok_or("external_or_unknown_read"),
        IrExpr::Unary(inner)=>eval_ir_expr(inner,env),
        IrExpr::Binary(lhs,rhs)=>Ok(eval_ir_expr(lhs,env)?|eval_ir_expr(rhs,env)?),
        IrExpr::Ternary(cond,if_,else_)=>Ok(eval_ir_expr(cond,env)?|eval_ir_expr(if_,env)?|eval_ir_expr(else_,env)?),
    }
}

// First CFG-based procedure-summary subset: straight-line declarations,
// plain scalar assignments and one explicit return, with scalar expressions
// only. Branching, loops, calls, side-effectful expressions, throw/crash and
// async domains are reported as unsupported subset rather than approximated.
pub(super) fn summarize_linear_subset(ir:&ProcedureIr)->Result<IrChannels,&'static str>{
    if !ir.unsupported.is_empty(){return Err("unsupported_construct");}
    if !ir.analysis_issues.is_empty(){return Err("unsupported_analysis_state");}
    if ir.varargs{return Err("varargs");}
    if ir.parameters.len()>16{return Err("parameter_capacity");}
    let mut env=BTreeMap::new();
    for (index,name) in ir.parameters.iter().enumerate(){
        if matches!(name.as_str(),"src"|"usr"|"args"|"arglist")||env.insert(name.clone(),1u32<<index).is_some(){
            return Err("ambiguous_parameter");
        }
    }
    let mut current=ir.entry;
    let mut visited=BTreeSet::new();
    let mut steps=0usize;
    let mut statements=0usize;
    loop{
        if !visited.insert(current){return Err("nonlinear_cfg");}
        steps+=1;
        if steps>ir.nodes.len()+1{return Err("nonlinear_cfg");}
        let node=ir.nodes.get(current).ok_or("invalid_ir_node")?;
        if node.kind=="entry"{
            if node.edges.len()!=1{return Err("nonlinear_cfg");}
            current=node.edges[0].target;
            continue;
        }
        if node.kind=="exit"{return Err("no_explicit_final_return");}
        if node.edges.len()!=1{return Err("nonlinear_cfg");}
        match (node.kind,&node.stmt){
            ("declaration",Some(IrStmtOp::Declare{name,init}))=>{
                statements+=1;
                if statements>MAX_IR_SUBSET_STATEMENTS{return Err("statement_capacity");}
                if matches!(name.as_str(),"src"|"usr"|"args"|"arglist")||env.contains_key(name){
                    return Err("ambiguous_local");
                }
                if env.len()>=MAX_IR_SUBSET_LOCALS{return Err("local_capacity");}
                let mask=match init{Some(expr)=>eval_ir_expr(expr,&env)?,None=>0};
                env.insert(name.clone(),mask);
                current=node.edges[0].target;
            }
            ("expression",Some(IrStmtOp::Assign{name,rhs}))=>{
                statements+=1;
                if statements>MAX_IR_SUBSET_STATEMENTS{return Err("statement_capacity");}
                if !env.contains_key(name){return Err("nonlocal_or_indirect_write");}
                let mask=eval_ir_expr(rhs,&env)?;
                env.insert(name.clone(),mask);
                current=node.edges[0].target;
            }
            ("return",Some(IrStmtOp::Return(expr)))=>{
                statements+=1;
                if statements>MAX_IR_SUBSET_STATEMENTS{return Err("statement_capacity");}
                let mask=eval_ir_expr(expr,&env)?;
                if node.edges[0].target!=ir.exit{return Err("nonlinear_cfg");}
                return Ok(IrChannels{normal:true,return_mask:mask,return_control_mask:0,
                    throw:false,throw_mask:0,throw_control_mask:0,crash:false});
            }
            (_,Some(IrStmtOp::Unsupported))|(_,None)=>return Err("unsupported_statement"),
            _=>return Err("unsupported_node"),
        }
    }
}
