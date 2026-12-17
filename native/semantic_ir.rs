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
    Branch{condition:IrExpr,join:usize},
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
const MAX_IR_SUBSET_NODE_VISITS:usize=8192;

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
pub(super) fn ir_branch_op(e:&Expression,join:usize,work:&mut usize)->IrStmtOp{
    match ir_expr(e,0,work){
        Some(condition)=>IrStmtOp::Branch{condition,join},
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

// CFG-based procedure-summary subset. The first slice covers straight-line
// declarations/assignments plus acyclic structured if/else with branch
// joins, lexical locals and explicit returns. Loops, switch, calls,
// throw/crash, labeled jumps and async domains remain unsupported rather
// than approximated.
#[derive(Clone)]
struct CfgFlowState{
    env:BTreeMap<String,u32>,
    control:u32,
}
#[derive(Clone)]
struct CfgRegionResult{
    state:Option<CfgFlowState>,
    exits:bool,
}
#[derive(Default)]
struct CfgSummaryAcc{
    returns:u32,
    return_control:u32,
    may_return:bool,
    statements:usize,
    visits:usize,
}

fn apply_cfg_stmt(
    node:&Node,
    state:&mut CfgFlowState,
    acc:&mut CfgSummaryAcc,
)->Result<(),&'static str>{
    acc.statements+=1;
    if acc.statements>MAX_IR_SUBSET_STATEMENTS{return Err("statement_capacity");}
    match (node.kind,&node.stmt){
        ("declaration",Some(IrStmtOp::Declare{name,init}))=>{
            if matches!(name.as_str(),"src"|"usr"|"args"|"arglist")||state.env.contains_key(name){
                return Err("ambiguous_local");
            }
            if state.env.len()>=MAX_IR_SUBSET_LOCALS{return Err("local_capacity");}
            let value=match init{Some(expr)=>eval_ir_expr(expr,&state.env)?,None=>0};
            state.env.insert(name.clone(),value|state.control);
            Ok(())
        }
        ("expression",Some(IrStmtOp::Assign{name,rhs}))=>{
            if !state.env.contains_key(name){return Err("nonlocal_or_indirect_write");}
            let value=eval_ir_expr(rhs,&state.env)?;
            state.env.insert(name.clone(),value|state.control);
            Ok(())
        }
        _=>Err("unsupported_statement"),
    }
}

fn analyze_cfg_until(
    ir:&ProcedureIr,
    mut current:usize,
    stop:usize,
    initial:&CfgFlowState,
    depth:usize,
    path:&mut BTreeSet<usize>,
    acc:&mut CfgSummaryAcc,
)->Result<CfgRegionResult,&'static str>{
    if depth>ir.nodes.len()+1{return Err("nonlinear_cfg");}
    let mut state=initial.clone();
    let mut exits=false;
    loop{
        if current==stop{return Ok(CfgRegionResult{state:Some(state),exits});}
        acc.visits+=1;
        if acc.visits>MAX_IR_SUBSET_NODE_VISITS{return Err("control_flow_capacity");}
        if !path.insert(current){return Err("nonlinear_cfg");}
        let node=ir.nodes.get(current).ok_or("invalid_ir_node")?;
        match node.kind{
            "entry"=>{
                if node.edges.len()!=1{return Err("nonlinear_cfg");}
                current=node.edges[0].target;
            }
            "exit"=>return Ok(CfgRegionResult{state:Some(state),exits}),
            "if_condition"=>{
                if node.edges.len()!=2{return Err("nonlinear_cfg");}
                let Some(IrStmtOp::Branch{condition,join})=&node.stmt else{return Err("unsupported_statement");};
                let mut true_target=None;
                let mut false_target=None;
                for edge in &node.edges{
                    match edge.kind{
                        "true"=>true_target=Some(edge.target),
                        "false"=>false_target=Some(edge.target),
                        _=>return Err("unsupported_node"),
                    }
                }
                let (Some(true_target),Some(false_target))=(true_target,false_target) else{
                    return Err("unsupported_node");
                };
                let condition_mask=eval_ir_expr(condition,&state.env)?;
                let branch_control=state.control|condition_mask;
                let mut normal=Vec::new();
                let mut arm_exits=false;
                for target in [true_target,false_target]{
                    let mut branch_path=path.clone();
                    let outcome=analyze_cfg_until(
                        ir,target,*join,&CfgFlowState{env:state.env.clone(),control:branch_control},
                        depth+1,&mut branch_path,acc,
                    )?;
                    arm_exits|=outcome.exits;
                    if let Some(state)=outcome.state{normal.push(state);}
                }
                if normal.is_empty(){
                    return Ok(CfgRegionResult{state:None,exits:arm_exits});
                }
                // Only bindings that existed before the conditional
                // survive the join; arm-local declarations are scoped.
                let outer_keys:Vec<String>=state.env.keys().cloned().collect();
                let mut joined=BTreeMap::new();
                for name in &outer_keys{joined.insert(name.clone(),0);}
                let mut continuing_control=0u32;
                for branch_state in &normal{
                    continuing_control|=branch_state.control;
                    for name in &outer_keys{
                        if let Some(value)=branch_state.env.get(name){
                            *joined.get_mut(name).expect("joined key")|=*value;
                        }
                    }
                }
                // A later statement is control-dependent only when some
                // branch already terminated; otherwise the conditional
                // itself does not add a dependency to the surviving value.
                let mut next_control=state.control;
                if arm_exits{next_control|=branch_control|continuing_control;}
                state.env=joined;
                state.control=next_control;
                exits|=arm_exits;
                current=*join;
            }
            "return"=>{
                let Some(IrStmtOp::Return(expr))=&node.stmt else{return Err("unsupported_statement");};
                if node.edges.len()!=1||node.edges[0].target!=ir.exit{return Err("nonlinear_cfg");}
                acc.statements+=1;
                if acc.statements>MAX_IR_SUBSET_STATEMENTS{return Err("statement_capacity");}
                let value=eval_ir_expr(expr,&state.env)?;
                acc.returns|=state.control|value;
                acc.return_control|=state.control;
                acc.may_return=true;
                return Ok(CfgRegionResult{state:None,exits:true});
            }
            "declaration"|"expression"=>{
                if node.edges.len()!=1{return Err("nonlinear_cfg");}
                apply_cfg_stmt(node,&mut state,acc)?;
                current=node.edges[0].target;
            }
            _=>return Err(if node.edges.len()!=1{"nonlinear_cfg"}else{"unsupported_statement"}),
        }
    }
}

pub(super) fn summarize_structured_subset(ir:&ProcedureIr)->Result<IrChannels,&'static str>{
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
    let mut acc=CfgSummaryAcc::default();
    let mut path=BTreeSet::new();
    let outcome=analyze_cfg_until(
        ir,ir.entry,ir.exit,&CfgFlowState{env,control:0},0,&mut path,&mut acc,
    )?;
    if outcome.state.is_some(){return Err("no_explicit_final_return");}
    Ok(IrChannels{
        normal:acc.may_return,
        return_mask:acc.returns,
        return_control_mask:acc.return_control,
        throw:false,throw_mask:0,throw_control_mask:0,crash:false,
    })
}
