// SPDX-License-Identifier: GPL-3.0-or-later
// Statement-level CFG. No claim of expression-level or exception completeness.
use super::{loc,page};
use super::semantic_ir::{
    Edge,Effect,GotoResolution,IrChannels,LabelSite,LexicalBlock,Node,ProcedureIr,
    MAX_IR_EXPR_WORK,ir_branch_op,ir_declare_op,ir_expression_stmt_op,ir_return_op,summarize_structured_subset,
};
use dreammaker as dm;
use dm::ast::{Block,Statement,Expression,Term,Follow,UnaryOp,AssignOp,Case};
use dm::objtree::ProcRef;
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet,VecDeque};

const MAX_NODES:usize=4096;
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
    nodes:Vec<Node>,unsupported:BTreeSet<&'static str>,binding:Option<String>,
    selected_declaration:Option<dm::Location>,visible:bool,analysis_issues:BTreeSet<&'static str>,
    throw_scopes:Vec<ThrowScope>,label_scopes:Vec<LabelScope>,
    lexical_blocks:Vec<LexicalBlock>,current_site:Option<LabelSite>,ir_work:usize
}
impl Builder{
    fn new(binding:Option<&str>,selected_declaration:Option<dm::Location>,visible:bool)->Self{
        Self{nodes:vec![
            Node{kind:"entry",location:None,edges:vec![],effect:Effect::default(),declared_name:None,label_name:None,label_site:None,goto_resolution:None,visible,scope_id:None,stmt:None},
            Node{kind:"exit",location:None,edges:vec![],effect:Effect::default(),declared_name:None,label_name:None,label_site:None,goto_resolution:None,visible,scope_id:None,stmt:None},
            Node{kind:"unknown",location:None,edges:vec![],effect:Effect::default(),declared_name:None,label_name:None,label_site:None,goto_resolution:None,visible,scope_id:None,stmt:None},
        ],unsupported:BTreeSet::new(),binding:binding.map(str::to_owned),selected_declaration,visible,
            analysis_issues:BTreeSet::new(),throw_scopes:Vec::new(),label_scopes:Vec::new(),
            lexical_blocks:Vec::new(),current_site:None,ir_work:MAX_IR_EXPR_WORK}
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
        self.nodes.push(Node{kind,location:Some(at),edges:vec![],effect:Effect::default(),declared_name:None,label_name:None,label_site:None,goto_resolution:None,visible:self.visible,scope_id,stmt:None});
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
        // Still check unsupported side effects in shadowed regions; just
        // suppress reads/writes of the selected binding there.
        match expression_effect(e,if self.visible{name}else{""},statement,0,&mut budget){
            Ok(effect)=>self.nodes[id].effect=effect,
            Err(reason)=>{self.analysis_issues.insert(reason);}
        }
    }
    fn add_effect(&mut self,id:usize,e:&Expression,statement:bool){
        let Some(name)=self.binding.as_deref()else{return;};
        let mut budget=512;
        match expression_effect(e,if self.visible{name}else{""},statement,0,&mut budget){
            Ok(effect)=>{self.nodes[id].effect.reads|=effect.reads;self.nodes[id].effect.writes|=effect.writes;}
            Err(reason)=>{self.analysis_issues.insert(reason);}
        }
    }
    fn case_effect(&mut self,id:usize,cases:&[Case]){
        let Some(name)=self.binding.as_deref()else{return;};
        let mut effect=Effect::default();
        for case in cases{
            let (left,right)=match case{
                Case::Exact(e)=>(e,None),
                Case::Range(a,b)=>(a,Some(b)),
            };
            for expression in std::iter::once(left).chain(right){
                let mut budget=512;
                match expression_effect(expression,if self.visible{name}else{""},false,0,&mut budget){
                    Ok(found)=>{effect.reads|=found.reads;effect.writes|=found.writes;}
                    Err(reason)=>{self.analysis_issues.insert(reason);}
                }
            }
        }
        self.nodes[id].effect=effect;
    }
    fn declaration(&mut self,id:usize,v:&dm::ast::VarStatement){
        self.nodes[id].declared_name=Some(v.name.to_string());
        let Some(name)=self.binding.as_deref()else{return;};
        let same_name=v.name.as_str()==name;
        let selected=same_name&&self.nodes[id].location==self.selected_declaration;
        if let Some(e)=&v.value{
            if same_name{
                // Upstream scope annotations start at the declaration.
                // Avoid guessing which binding its own initializer reads.
                let mut budget=512;
                match expression_effect(e,name,false,0,&mut budget){
                    Ok(effect) if effect.reads=>{self.analysis_issues.insert("self_referencing_initializer");}
                    Err(reason)=>{self.analysis_issues.insert(reason);}
                    _=>{}
                }
            }else{self.effect(id,e,false);}
        }
        if selected{
            if v.var_type.flags.is_static()||v.var_type.flags.is_const(){self.analysis_issues.insert("static_or_const_binding");}
            self.nodes[id].effect.writes=true;
        }
    }
    fn unsupported_analysis(&mut self,reason:&'static str){
        if self.binding.is_some(){self.analysis_issues.insert(reason);}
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
        let inherited=self.visible;
        // Build edges backwards, but use lexical visibility from the
        // forward statement order. At most one same-name declaration
        // per lexical block; duplicate declarations are ambiguous.
        let mut declaration=None;
        if let Some(name)=self.binding.as_deref(){
            for s in b.iter(){
                if matches!(&s.elem,Statement::Var(v) if v.name.as_str()==name){
                    if declaration.replace(s.location).is_some(){self.analysis_issues.insert("duplicate_binding_in_block");}
                }
            }
        }
        if let Some(at)=declaration{self.visible=self.selected_declaration==Some(at);}
        for (ordinal,s) in b.iter().enumerate().rev(){
            self.current_site=Some(LabelSite{block:block_id,ordinal});
            if declaration==Some(s.location){self.visible=inherited;}
            next=self.statement(&s.elem,s.location,next,loop_targets,depth+1,loop_label)?;
        }
        self.visible=inherited;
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
            Statement::Expr(e)=>{
                let id=self.simple("expression",at,next)?;
                self.effect(id,e,true);
                self.nodes[id].stmt=Some(ir_expression_stmt_op(e,&mut self.ir_work));
                Ok(id)
            }
            Statement::Var(v)=>{
                let id=self.simple("declaration",at,next)?;
                self.declaration(id,v);
                self.nodes[id].stmt=Some(ir_declare_op(v,&mut self.ir_work));
                Ok(id)
            }
            Statement::Vars(_)=>{self.unsupported_analysis("multiple_declaration");self.simple("declaration",at,next)}
            Statement::Setting{..}=>{self.unsupported_analysis("setting");self.simple("setting",at,next)}
            Statement::Del(_)=>{self.unsupported_analysis("del");self.simple("del",at,next)}
            Statement::Return(expression)=>{
                let id=self.node("return",at)?;
                if let Some(e)=expression{self.effect(id,e,false);}
                if let Some(e)=expression{self.nodes[id].stmt=Some(ir_return_op(e,&mut self.ir_work));}
                self.edge(id,EXIT,"return");Ok(id)
            }
            Statement::Throw(expression)=>{
                let id=self.node("throw",at)?;
                self.effect(id,expression,false);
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
            Statement::Crash(expression)=>{
                let id=self.node("crash",at)?;
                if let Some(e)=expression{self.effect(id,e,false);}
                // CRASH is not a catchable DM exception.
                self.edge(id,EXIT,"crash");Ok(id)
            }
            Statement::If{arms,else_arm}=>{
                let mut otherwise=if let Some(b)=else_arm{self.block(b,next,loop_targets,depth)?}else{next};
                for (condition,body) in arms.iter().rev(){
                    let id=self.node("if_condition",condition.location)?;
                    self.effect(id,&condition.elem,false);
                    self.nodes[id].stmt=Some(ir_branch_op(&condition.elem,next,&mut self.ir_work));
                    let yes=self.block(body,next,loop_targets,depth)?;
                    self.edge(id,yes,"true");self.edge(id,otherwise,"false");otherwise=id;
                }
                Ok(otherwise)
            }
            Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{
                let id=self.node("loop_condition",condition.location)?;
                self.effect(id,&condition.elem,false);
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
                let outer_visible=self.visible;
                let init_declares_name=self.binding.as_deref().map_or(false,|name|
                    matches!(init.as_deref(),Some(Statement::Var(v)) if v.name.as_str()==name));
                let inner_visible=if init_declares_name{self.selected_declaration==Some(at)}else{outer_visible};
                self.visible=inner_visible;
                let condition=self.node("for_condition",at)?;
                // These AST substatements have no independent statement
                // span. Their locations are explicitly the header point.
                if let Some(e)=test{self.add_effect(condition,e,false);}
                let increment=if let Some(s)=inc{
                    self.statement(s,at,condition,Some(LoopTargets{break_to:next,continue_to:condition}),depth+1,None)?
                }else{condition};
                self.set_label_continue(loop_label,increment);
                let body=self.block(block,increment,Some(LoopTargets{break_to:next,continue_to:increment}),depth)?;
                self.edge(condition,body,if test.is_some(){"true"}else{"iterate"});
                if test.is_some(){self.edge(condition,next,"false");}
                let result=if let Some(s)=init{
                    self.visible=outer_visible;
                    self.statement(s,at,condition,loop_targets,depth+1,None)?
                }else{condition};
                self.visible=outer_visible;
                self.current_site=outer_site;
                Ok(result)
            }
            Statement::ForList(s)=>{
                let inputs:Vec<&Expression>=s.in_list.iter().collect();
                self.iterator(at,next,&s.block,&[(s.name.as_str(),s.var_type.as_ref())],&inputs,depth,loop_label)
            }
            Statement::ForKeyValue(s)=>{
                let inputs:Vec<&Expression>=s.in_list.iter().collect();
                self.iterator(at,next,&s.block,
                    &[(s.key.as_str(),s.var_type.as_ref()),(s.value.as_str(),s.var_type.as_ref())],&inputs,depth,loop_label)
            }
            Statement::ForRange(s)=>{
                let inputs=[&s.start,&s.end];
                let mut all:Vec<&Expression>=inputs.to_vec();
                if let Some(step)=&s.step{all.push(step);}
                self.iterator(at,next,&s.block,&[(s.name.as_str(),s.var_type.as_ref())],&all,depth,loop_label)
            }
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
            Statement::Spawn{delay,block:_}=>{
                let id=self.opaque("spawn",at,next,true)?;
                if let Some(delay)=delay{self.effect(id,delay,false);}
                Ok(id)
            }
            Statement::Switch{input,cases,default}=>{
                let input_id=self.node("switch_input",at)?;
                self.effect(input_id,input,false);
                let mut otherwise=if let Some(b)=default{self.block(b,next,loop_targets,depth)?}else{next};
                // DM switch is an ordered if/else-if chain. Case arms do
                // not fall through, and unlabeled break/continue still
                // target the nearest enclosing loop rather than the switch.
                for (conditions,body) in cases.iter().rev(){
                    let id=self.node("switch_case",conditions.location)?;
                    self.case_effect(id,&conditions.elem);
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
                let outer_visible=self.visible;
                let catch_names=match catch_bindings(catch_params){
                    Ok(names)=>names,
                    Err(reason)=>{
                        self.unsupported.insert(reason);
                        self.unsupported_analysis(reason);
                        Vec::new()
                    }
                };
                let declares_selected=self.binding.as_deref().is_some_and(|name|
                    catch_names.iter().any(|candidate|candidate==name));
                let selected_catch=declares_selected&&self.selected_declaration==Some(at);
                let inner_visible=if declares_selected{selected_catch}else{outer_visible};
                let try_entry=self.node("try_entry",at)?;
                let catch_entry=self.node("catch_entry",at)?;
                let catch_scope=self.push_scope()?;
                let catch_site=Some(LabelSite{block:catch_scope,ordinal:outer_site.map_or(0,|site|site.ordinal)});
                self.current_site=catch_site;
                let mut binding_ids=Vec::with_capacity(catch_names.len());
                for name in &catch_names{
                    let id=self.node("catch_binding",at)?;
                    self.nodes[id].declared_name=Some(name.clone());
                    self.nodes[id].visible=false;
                    if selected_catch&&self.binding.as_deref()==Some(name.as_str()){
                        self.nodes[id].effect.writes=true;
                    }
                    binding_ids.push(id);
                }
                // Exceptions thrown in catch propagate to enclosing scopes,
                // not to the catch clause they are already executing in.
                self.visible=inner_visible;
                let catch_result=self.block_with_label(catch_block,next,loop_targets,depth,None,Some("catch"));
                self.visible=outer_visible;
                self.current_site=outer_site;
                let catch_first=catch_result?;
                let mut target=catch_first;
                for &id in binding_ids.iter().rev(){
                    self.edge(id,target,"next");
                    target=id;
                }
                self.edge(catch_entry,target,"catch");
                self.visible=outer_visible;
                self.throw_scopes.push(ThrowScope{catch_entry});
                let try_result=self.block_with_label(try_block,next,loop_targets,depth,None,Some("try"));
                self.throw_scopes.pop();
                self.visible=outer_visible;
                self.current_site=outer_site;
                let try_first=try_result?;
                self.edge(try_entry,try_first,"try");
                Ok(try_entry)
            }
        }
    }
    fn iterator(&mut self,at:dm::Location,next:usize,b:&Block,
        bindings:&[(&str,Option<&dm::ast::VarType>)],inputs:&[&Expression],depth:usize,loop_label:Option<usize>)->Result<usize,String>{
        let outer_site=self.current_site;
        let loop_scope=self.push_scope()?;
        let loop_site=Some(LabelSite{block:loop_scope,ordinal:outer_site.map_or(0,|site|site.ordinal)});
        let outer_visible=self.visible;
        let declares_selected=bindings.iter().any(|(name,var_type)|
            var_type.is_some()&&self.binding.as_deref()==Some(*name));
        let inner_visible=if declares_selected{
            bindings.iter().any(|(name,var_type)|
                var_type.is_some()&&self.binding.as_deref()==Some(*name)&&self.selected_declaration==Some(at))
        }else{outer_visible};
        // Input expressions are evaluated before the loop bindings enter
        // scope. A new binding node exists for each iterator variable so
        // selected-name visibility and definitions stay per-variable.
        self.visible=outer_visible;
        let input=self.node("iterator_input",at)?;
        for e in inputs{self.add_effect(input,e,false);}
        self.current_site=loop_site;
        // Evaluate inputs once, then test availability before *every*
        // binding, including iterations reached through continue.
        let header=self.node("iterator_next",at)?;
        let mut binding_ids=Vec::with_capacity(bindings.len());
        for (name,var_type) in bindings{
            let id=self.node("iterator_binding",at)?;
            let selected_name=self.binding.as_deref()==Some(*name);
            if let Some(var_type)=var_type{
                self.nodes[id].declared_name=Some((*name).to_owned());
                if selected_name&&self.selected_declaration==Some(at){
                    if var_type.flags.is_static()||var_type.flags.is_const(){
                        self.analysis_issues.insert("static_or_const_binding");
                    }
                    self.nodes[id].effect.writes=true;
                }
                self.nodes[id].visible=false;
            }else{
                self.nodes[id].effect.writes=selected_name&&outer_visible;
                self.nodes[id].visible=outer_visible;
            }
            binding_ids.push(id);
        }
        let Some(&first)=binding_ids.first()else{return Err("Iterator loop has no bindings".into());};
        self.set_label_continue(loop_label,header);
        self.visible=inner_visible;
        let body=self.block(b,header,Some(LoopTargets{break_to:next,continue_to:header}),depth)?;
        for (i,&id) in binding_ids.iter().enumerate(){
            let target=binding_ids.get(i+1).copied().unwrap_or(body);
            self.edge(id,target,"next");
        }
        self.edge(input,header,"next");
        self.edge(header,first,"next_item");
        self.edge(header,next,"exhausted");
        self.visible=outer_visible;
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
    pub(super) fn ir<'a>(&'a self,p:ProcRef<'a>)->ProcedureIr<'a>{
        ProcedureIr::new(
            p,
            p.get().parameters.iter().map(|v|v.name.to_string()).collect(),
            &self.nodes,&self.lexical_blocks,&self.unsupported,&self.analysis_issues,
            ENTRY,EXIT,UNKNOWN,
        )
    }
}

pub(super) fn summary_subset(p:ProcRef)->Result<IrChannels,&'static str>{
    let code=p.get().code.as_ref().ok_or("no_body")?;
    let mut b=Builder::new(None,None,false);
    b.build_body(code).map_err(|_|"control_flow_capacity")?;
    let ir=b.ir(p);
    summarize_structured_subset(&ir)
}
// Bounded monotone worklist foundation shared by CFG data-flow analyses.
// Transfer closures own construct-specific semantics; the worklist owns
// deterministic ordering, deduplication, reachability and the step budget.
fn solve_forward_monotone<S:Copy+PartialEq>(
    nodes:&[Node],roots:&[usize],initial:S,budget:usize,budget_message:&str,
    mut join:impl FnMut(&mut S,&S)->bool,
    transfer:impl Fn(usize,&S)->S,
)->Result<(Vec<S>,Vec<bool>,usize),String>{
    let mut states=vec![initial;nodes.len()];
    let mut seen=vec![false;nodes.len()];
    let mut queued=vec![false;nodes.len()];
    let mut queue=VecDeque::new();
    for &root in roots{
        seen[root]=true;
        if !queued[root]{queued[root]=true;queue.push_back(root);}
    }
    let mut steps=0usize;
    while let Some(id)=queue.pop_front(){
        queued[id]=false;
        steps+=1;
        if steps>budget{return Err(budget_message.into());}
        let out=transfer(id,&states[id]);
        for edge in &nodes[id].edges{
            let target=edge.target;
            let mut changed=!seen[target];
            seen[target]=true;
            changed|=join(&mut states[target],&out);
            if changed&&!queued[target]{queued[target]=true;queue.push_back(target);}
        }
    }
    Ok((states,seen,steps))
}
fn solve_backward_monotone<S:Copy+PartialEq>(
    nodes:&[Node],predecessors:&[Vec<usize>],seeds:&[usize],initial:S,budget:usize,budget_message:&str,
    mut join:impl FnMut(&mut S,S),
    transfer:impl Fn(usize,&S)->S,
)->Result<(Vec<S>,Vec<S>,usize),String>{
    let mut states=vec![initial;nodes.len()];
    let mut outputs=vec![initial;nodes.len()];
    let mut queued=vec![false;nodes.len()];
    let mut queue=VecDeque::new();
    for &seed in seeds{
        if !queued[seed]{queued[seed]=true;queue.push_back(seed);}
    }
    let mut steps=0usize;
    while let Some(id)=queue.pop_front(){
        queued[id]=false;
        steps+=1;
        if steps>budget{return Err(budget_message.into());}
        let mut out=initial;
        for edge in &nodes[id].edges{
            let successor=states[edge.target];
            join(&mut out,successor);
        }
        outputs[id]=out;
        let input=transfer(id,&out);
        if input!=states[id]{
            states[id]=input;
            for &pred in &predecessors[id]{
                if !queued[pred]{queued[pred]=true;queue.push_back(pred);}
            }
        }
    }
    Ok((states,outputs,steps))
}

pub(super) fn query(ctx:&dm::Context,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let mut b=Builder::new(None,None,false);
    let has_body=p.get().code.is_some();
    if let Some(code)=&p.get().code{
        b.build_body(code)?;
    }
    let ir=b.ir(p);
    let reachable=b.reachable();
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
        "maxNodes":MAX_NODES,"maxDepth":MAX_DEPTH,"schedulingModeled":false,
        "coverage":"Statement-level structural edges only. Conditions are not evaluated. DM-syntax switch statements model one selector input and ordered non-fallthrough case/default branches; C-like case/fallthrough syntax, expression-level short circuiting, implicit runtime exceptions from expressions and calls, runtime scheduling and opaque subtrees are not modeled. Structured for loops model init/test/increment, one-time iterator input, a per-iteration next/exhausted header, per-variable binding nodes, and break/continue targets; initializer/increment and iterator locations refer to their header. Label nodes expand lexical bodies; labelName records label and jump names. Labeled break exits the nearest enclosing same-name block. Labeled continue targets the next-iteration point only when that label contains exactly one direct loop (including its increment/test or iterator-next header). Nonenclosing labels and other labeled continue shapes remain unsupported with unmodeled edges. Goto resolves a forward or backward target edge only for one unique same-name modeled label in the same lexical block, with no direct declaration between jump and label, matching exception regions, and no opaque spawn present in the procedure. Other goto shapes retain an explicit unmodeled edge and unsupported goto. GotoEvidence inventories up to eight same-name modeled label nodes, lexical block relationships, same exception region and direct same-block declaration counts; resolved targets have status resolved_same_block, while other evidence has status review_only and a structured reason. Opaque spawn bodies are excluded. Spawn nodes preserve the delay expression's parent-domain effect conservatively; the spawned body and interleaving/async effects/exception propagation are not modeled, so a spawn remains an unsupported construct with an unmodeled unknown edge. Try/catch models try and catch entry nodes, catch parameter binding nodes, and explicit throw edges to the nearest enclosing catch; catch clauses are entered only by explicit throws in the modeled CFG, throw edges in a catch block propagate to the next enclosing catch or EXIT, and CRASH always exits without being catchable. Catch parameter type paths are declarations, not exception filters; multiple catch parameters are unsupported. Unreached nodes are not proof of dead code. Node IDs are deterministic within a procedure revision."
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
pub(super) fn reaching(ctx:&dm::Context,p:ProcRef,name:&str,binding_node:Option<usize>,offset:usize,limit:usize,ssa:bool)->Result<Value,String>{
    if name.is_empty()||name.len()>128||!name.bytes().enumerate().all(|(i,c)|c==b'_'||c.is_ascii_alphabetic()||(i>0&&c.is_ascii_digit())){
        return Err("Expected an ASCII variable identifier".into());
    }
    let code=p.get().code.as_ref().ok_or("Procedure has no parsed body")?;
    let params=p.get().parameters.iter().filter(|v|v.name.as_str()==name).count();
    let procedure=json!({"owner":if p.ty().is_root(){"/".to_owned()}else{p.ty().path.clone()},"name":p.name(),"definitionIndex":p.index(),
        "symbolId":super::position_index::proc_id(&p.ty().path,p.name(),p.index())});
    // Discover candidate declaration IDs from exactly the same CFG that
    // callers inspect. Selection must never alter node allocation order.
    let mut discovery=Builder::new(None,None,false);
    discovery.build_body(code)?;
    let mut candidates:Vec<_>=discovery.nodes.iter().enumerate()
        .filter_map(|(id,n)|(n.declared_name.as_deref()==Some(name)).then_some(id)).collect();
    if params==1{candidates.insert(0,ENTRY);}
    let selected=match binding_node{
        Some(id) if candidates.contains(&id)=>Some(id),
        None if candidates.len()==1=>Some(candidates[0]),
        _=>None,
    };
    let Some(selected)=selected else{
        return Ok(json!({"procedure":procedure,"variable":name,"bindingKind":"unknown","status":"unsupported","complete":false,
            "bindingCandidates":candidates,"unsupportedConstructs":discovery.unsupported,
            "analysisIssues":["ambiguous_or_unsupported_binding"],"nodes":page(Vec::new(),offset,limit)}));
    };
    let parameter=selected==ENTRY;
    let selected_location=discovery.nodes[selected].location;
    let duplicate_location=selected_location.is_some()&&discovery.nodes.iter().enumerate().any(|(id,n)|
        id!=selected&&n.location==selected_location&&n.declared_name.as_deref()==Some(name));
    drop(discovery);
    let mut b=Builder::new(Some(name),selected_location,parameter);
    b.build_body(code)?;
    b.nodes[EXIT].visible=false;b.nodes[UNKNOWN].visible=false;
    let binding_kind=if parameter{b.nodes[ENTRY].effect.writes=true;"parameter"}else{"local"};
    if duplicate_location||params>1{b.analysis_issues.insert("ambiguous_declaration_location");}
    if !b.nodes[selected].effect.writes{b.analysis_issues.insert("binding_identity_mismatch");}
    if !b.unsupported.is_empty()||!b.analysis_issues.is_empty(){
        return Ok(json!({"procedure":procedure,"variable":name,"bindingKind":binding_kind,"bindingNodeId":selected,
            "bindingCandidates":candidates,"status":"unsupported","complete":false,"unsupportedConstructs":b.unsupported,
            "analysisIssues":b.analysis_issues,"nodes":page(Vec::new(),offset,limit)}));
    }
    let ir=b.ir(p);
    if ssa{
        let mut result=ssa_binding(ctx,&ir,offset,limit)?;
        result["procedure"]=procedure;
        result["variable"]=json!(name);
        result["bindingKind"]=json!(binding_kind);
        result["bindingNodeId"]=json!(selected);
        result["bindingCandidates"]=json!(candidates);
        return Ok(result);
    }
    let defs:Vec<_>=ir.nodes.iter().enumerate().filter_map(|(id,n)|n.effect.writes.then_some(id)).collect();
    if defs.len()>MAX_DEFINITIONS{return Err("Reaching-definition capacity exceeded".into());}
    let mut def_bits=vec![[0u64;4];ir.nodes.len()];
    for (bit,id) in defs.iter().enumerate(){def_bits[*id][bit/64]|=1u64<<(bit%64);}
    // May analysis: IN is the union of predecessor OUT; a definite slot
    // write kills all previous definitions of this binding and generates self.
    let (incoming,seen,steps)=solve_forward_monotone(
        ir.nodes,&[ENTRY],[0u64;4],MAX_STEPS,"Reaching-definition convergence budget exceeded",
        |target,source|{
            let mut changed=false;
            for k in 0..4{
                let merged=target[k]|source[k];
                changed|=merged!=target[k];
                target[k]=merged;
            }
            changed
        },
        |id,incoming|if ir.nodes[id].effect.writes{def_bits[id]}else{*incoming},
    )?;
    // Use-def and def-use are inverse relations over reachable reads.
    // Keep each node response bounded; large inverse lists are returned
    // as review hints with an explicit count and truncation flag.
    let mut use_defs=vec![Vec::<usize>::new();ir.nodes.len()];
    let mut def_uses=vec![Vec::<usize>::new();ir.nodes.len()];
    for (id,n) in ir.nodes.iter().enumerate(){
        if !seen[id]||!n.effect.reads||!n.visible{continue;}
        for (bit,d) in defs.iter().enumerate(){
            if incoming[id][bit/64]&(1u64<<(bit%64))!=0{
                use_defs[id].push(*d);def_uses[*d].push(id);
            }
        }
    }
    let rows=ir.nodes.iter().enumerate().map(|(id,n)|{
        let reached:Vec<_>=if n.visible{defs.iter().enumerate().filter_map(|(bit,d)|
            (incoming[id][bit/64]&(1u64<<(bit%64))!=0).then_some(*d)).collect()}else{Vec::new()};
        json!({"id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
            "bindingVisibleBefore":n.visible,"reachableInGraph":seen[id],"reads":n.effect.reads,"defines":n.effect.writes,
            "reachingDefinitions":reached,"useDef":use_defs[id],
            "defUse":{"total":def_uses[id].len(),"items":def_uses[id].iter().take(256).copied().collect::<Vec<_>>(),
                "truncated":def_uses[id].len()>256}})
    }).collect();
    Ok(json!({"procedure":procedure,"variable":name,"bindingKind":binding_kind,"bindingNodeId":selected,
        "bindingCandidates":candidates,"status":"analyzed","complete":false,
        "solver":"monotone-worklist-v1","semanticIrVersion":1,
        "definitions":defs,"iterations":steps,"maxDefinitions":MAX_DEFINITIONS,"maxIterations":MAX_STEPS,"nodes":page(rows,offset,limit),
        "coverage":"May-reaching definitions before statement execution, on the modeled CFG only. Definition IDs equal CFG node IDs. Supports explicitly selected lexical declarations and parameters; rejects duplicate same-block declarations, self-referencing initializers, unsupported statements, ambiguous identity, complex expressions and indirect writes. No constant condition evaluation, implicit exception/control transfer, operator side effects or runtime proof."}))
}

// Cooper-Harvey-Kennedy immediate dominators over reachable CFG nodes.
// Reverse postorder is computed iteratively to avoid graph-depth recursion.
const MAX_DOMINANCE_WORK:usize=4_000_000;
const MAX_FRONTIER_ENTRIES:usize=131_072;
struct Dominance{
    idom:Vec<Option<usize>>,
    frontier:Vec<BTreeSet<usize>>,
    predecessors:Vec<Vec<usize>>,
    rpo:Vec<usize>,
    passes:usize,
    work:usize,
}
fn dominance_tick(work:&mut usize)->Result<(),String>{
    *work+=1;
    if *work>MAX_DOMINANCE_WORK{Err("Dominance analysis work budget exceeded".into())}else{Ok(())}
}
fn intersect_idom(mut a:usize,mut b:usize,rank:&[usize],idom:&[Option<usize>],work:&mut usize)->Result<usize,String>{
    while a!=b{
        dominance_tick(work)?;
        if rank[a]>rank[b]{a=idom[a].ok_or("Missing dominator")?;}
        else{b=idom[b].ok_or("Missing dominator")?;}
    }
    Ok(a)
}
impl Dominance{
    fn build(nodes:&[Node])->Result<Self,String>{
        let count=nodes.len();
        let mut visited=vec![false;count];
        let mut stack=vec![(ENTRY,false)];
        let mut rpo=Vec::new();
        while let Some((id,exit))=stack.pop(){
            if exit{rpo.push(id);continue;}
            if visited[id]{continue;}
            visited[id]=true;
            stack.push((id,true));
            for edge in nodes[id].edges.iter().rev(){
                if !visited[edge.target]{stack.push((edge.target,false));}
            }
        }
        rpo.reverse();
        let mut rank=vec![usize::MAX;count];
        for (i,&id) in rpo.iter().enumerate(){rank[id]=i;}
        let mut predecessors=vec![Vec::<usize>::new();count];
        for &id in &rpo{
            for edge in &nodes[id].edges{predecessors[edge.target].push(id);}
        }
        for pred in &mut predecessors{pred.sort_unstable();pred.dedup();}
        let mut idom=vec![None;count];
        idom[ENTRY]=Some(ENTRY);
        let mut passes=0usize;
        let mut work=0usize;
        loop{
            passes+=1;
            let mut changed=false;
            for &id in rpo.iter().skip(1){
                dominance_tick(&mut work)?;
                let mut candidate=None;
                for &pred in &predecessors[id]{
                    dominance_tick(&mut work)?;
                    if idom[pred].is_none(){continue;}
                    candidate=Some(match candidate{
                        None=>pred,
                        Some(other)=>intersect_idom(other,pred,&rank,&idom,&mut work)?,
                    });
                }
                if let Some(parent)=candidate{
                    if idom[id]!=Some(parent){idom[id]=Some(parent);changed=true;}
                }
            }
            if !changed{break;}
        }
        let mut frontier=vec![BTreeSet::new();count];
        let mut entries=0usize;
        for &join in &rpo{
            if predecessors[join].len()<2{continue;}
            let stop=idom[join].ok_or("Missing join dominator")?;
            for &pred in &predecessors[join]{
                let mut runner=pred;
                while runner!=stop{
                    dominance_tick(&mut work)?;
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
        Ok(Self{idom,frontier,predecessors,rpo,passes,work})
    }
}
pub(super) fn dominators(ctx:&dm::Context,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let code=p.get().code.as_ref().ok_or("Procedure has no parsed body")?;
    let mut b=Builder::new(None,None,false);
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
        "nodes":page(rows,offset,limit),"passes":d.passes,"work":d.work,
        "maxWork":MAX_DOMINANCE_WORK,"maxFrontierEntries":MAX_FRONTIER_ENTRIES,
        "allStatementKindsModeled":b.unsupported.is_empty(),"unsupportedConstructs":b.unsupported,"complete":false,
        "coverage":"Immediate dominators and dominance frontiers of the modeled statement CFG. Only reachable predecessors are included. Entry and unreachable nodes have null immediateDominator. Opaque control flow, implicit exceptions, scheduling, expression-level branches and runtime feasibility are not modeled; not a runtime dominance or SSA soundness guarantee."
    }))
}

// Pruned, statement-level SSA of a *single* validated lexical binding.
// Version 0 is an explicit undefined entry value, not a real definition.
// Phi operands are labeled by reachable predecessor node ID.
const MAX_SSA_WORK:usize=4_000_000;
const MAX_PHI_OPERANDS:usize=131_072;
fn ssa_tick(work:&mut usize)->Result<(),String>{
    *work+=1;
    if *work>MAX_SSA_WORK{Err("SSA analysis work budget exceeded".into())}else{Ok(())}
}
fn ssa_binding(ctx:&dm::Context,ir:&ProcedureIr,offset:usize,limit:usize)->Result<Value,String>{
    let d=Dominance::build(ir.nodes)?;
    let count=ir.nodes.len();
    // Backward liveness of the selected binding. A definite write kills
    // prior values; compound assignments read before they write. Do not
    // kill the outer binding merely because a nested scope shadows it.
    let seed_order:Vec<usize>=d.rpo.iter().rev().copied().collect();
    let (live_in,live_out,mut work)=solve_backward_monotone(
        ir.nodes,&d.predecessors,&seed_order,false,MAX_SSA_WORK,"SSA analysis work budget exceeded",
        |target,source|*target|=source,
        |id,out|{let n=&ir.nodes[id];n.effect.reads||(*out&&!n.effect.writes)},
    )?;
    // Iterated dominance frontier, pruned by live-in. A phi is itself a
    // definition and can induce further phi placement at loop joins.
    let mut phi=vec![false;count];
    let mut placed=VecDeque::new();
    for &id in &d.rpo{if ir.nodes[id].effect.writes{placed.push_back(id);}}
    while let Some(id)=placed.pop_front(){
        ssa_tick(&mut work)?;
        for &join in &d.frontier[id]{
            ssa_tick(&mut work)?;
            if live_in[join]&&!phi[join]{
                phi[join]=true;
                if !ir.nodes[join].effect.writes{placed.push_back(join);}
            }
        }
    }
    let operand_count:usize=phi.iter().enumerate().filter(|(_,v)|**v)
        .map(|(id,_)|d.predecessors[id].len()).sum();
    if operand_count>MAX_PHI_OPERANDS{return Err("SSA phi operand capacity exceeded".into());}
    // Assign deterministic version IDs by CFG node ID, phi before write.
    // Rename in dominator-tree order. An incoming value is passed to the
    // child explicitly instead of mutating a global stack.
    let mut phi_version=vec![None;count];
    let mut write_version=vec![None;count];
    let mut next_version=1usize;
    for id in 0..count{
        if d.idom[id].is_none(){continue;}
        if phi[id]{phi_version[id]=Some(next_version);next_version+=1;}
        if ir.nodes[id].effect.writes{write_version[id]=Some(next_version);next_version+=1;}
    }
    let mut children=vec![Vec::<usize>::new();count];
    for (id,parent) in d.idom.iter().enumerate(){
        if let Some(parent)=parent{if *parent!=id{children[*parent].push(id);}}
    }
    let mut read_version=vec![None;count];
    let mut out_version=vec![0usize;count];
    let mut stack=vec![(ENTRY,0usize)];
    while let Some((id,inherited))=stack.pop(){
        ssa_tick(&mut work)?;
        let before=phi_version[id].unwrap_or(inherited);
        if ir.nodes[id].effect.reads{read_version[id]=Some(before);}
        let after=write_version[id].unwrap_or(before);
        out_version[id]=after;
        for &child in children[id].iter().rev(){stack.push((child,after));}
    }
    // Count direct undefined operands over the entire projection, not
    // merely the returned page. A phi result can still depend transitively
    // on an undefined operand; these counters are not a safety guarantee.
    let undefined_reads=read_version.iter().filter(|v|**v==Some(0)).count();
    let mut undefined_phi_inputs=0usize;
    for &id in &d.rpo{
        if !phi[id]{continue;}
        for &pred in &d.predecessors[id]{
            if out_version[pred]==0{undefined_phi_inputs+=1;}
        }
    }
    // All predecessor versions are now known, including loop backedges.
    let rows=ir.nodes.iter().enumerate().map(|(id,n)|{
        let operands:Vec<_>=if phi[id]{d.predecessors[id].iter().map(|&pred|
            json!({"predecessor":pred,"version":out_version[pred]})).collect()}else{Vec::new()};
        json!({"id":id,"kind":n.kind,"location":n.location.map(|l|loc(ctx,l)),
            "reachableInGraph":d.idom[id].is_some(),"bindingVisibleBefore":n.visible,
            "liveIn":live_in[id],"liveOut":live_out[id],
            "readVersion":read_version[id],"writeVersion":write_version[id],
            "phi":phi_version[id].map(|version|json!({"version":version,"operands":operands}))})
    }).collect();
    Ok(json!({"status":"analyzed","complete":false,"solver":"monotone-worklist-v1","semanticIrVersion":1,"undefinedVersion":0,
        "undefinedReads":undefined_reads,"undefinedPhiInputs":undefined_phi_inputs,
        "versionCount":next_version-1,"phiCount":phi.iter().filter(|v|**v).count(),
        "phiOperandCount":operand_count,"nodes":page(rows,offset,limit),
        "work":work,"maxWork":MAX_SSA_WORK,"maxPhiOperands":MAX_PHI_OPERANDS,
        "coverage":"Pruned statement-level SSA for one validated lexical local or parameter. Phi placement uses iterated dominance frontiers and backward liveness; renaming uses the reachable dominator tree. Version 0 is undefined; unreachable nodes have no versions. Statement reads precede definite writes. Does not represent expression-level values, memory SSA, aliasing, opaque control flow, implicit exceptions or runtime semantics."}))
}
