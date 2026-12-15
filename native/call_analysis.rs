// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc, page};
use dreammaker as dm;
use dm::ast::{Block, Case, Expression, Follow, Statement, Term};
use dm::objtree::{ObjectTree, ProcRef};
use serde_json::{Value,json};
use std::collections::{BTreeSet,VecDeque};

#[derive(Clone, Debug, Eq, PartialEq, Ord, PartialOrd)]
struct Key { owner: String, name: String, index: usize }
impl Key {
    fn of(p: ProcRef<'_>) -> Self {
        Self { owner: p.ty().path.clone(), name: p.name().to_owned(), index:p.index() }
    }
    fn value(&self) -> Value {
        json!({"owner":if self.owner.is_empty(){"/"}else{&self.owner},"name":self.name,"definitionIndex":self.index})
    }
}
#[derive(Clone)]
struct Site {
    location: dm::Location,
    name: String,
    kind: &'static str,
    resolution: &'static str,
    target: Option<Key>,
}
impl Site {
    fn value(&self,ctx:&dm::Context,source:&Key)->Value {
        json!({"source":source.value(),"location":loc(ctx,self.location),"name":self.name,
            "kind":self.kind,"resolution":self.resolution,"target":self.target.as_ref().map(Key::value)})
    }
}
struct Visitor<'a> {
    tree: &'a ObjectTree,
    proc: ProcRef<'a>,
    sites: Vec<Site>,
}
impl<'a> Visitor<'a> {
    fn add(&mut self, location:dm::Location,name:&str,kind:&'static str,resolution:&'static str,target:Option<ProcRef<'a>>) {
        self.sites.push(Site {location,name:name.to_owned(),kind,
            resolution:if target.is_some(){resolution}else{"unresolved"},
            target:target.map(Key::of)});
    }
    fn args(&mut self,args:&[Expression]) {for e in args {self.expr(e);}}
    fn opt(&mut self,e:Option<&Expression>) {if let Some(e)=e {self.expr(e);}}
    fn block(&mut self,b:&Block) {for s in b.iter(){self.statement(&s.elem);}}
    fn statement(&mut self,s:&Statement) {
        match s {
            Statement::Expr(e)|Statement::Throw(e)|Statement::Del(e)=>self.expr(e),
            Statement::Return(e)|Statement::Crash(e)=>self.opt(e.as_ref()),
            Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{self.expr(&condition.elem);self.block(block);}
            Statement::If{arms,else_arm}=>{for (c,b) in arms {self.expr(&c.elem);self.block(b);}if let Some(b)=else_arm{self.block(b);}}
            Statement::ForInfinite{block}|Statement::Label{block,..}=>self.block(block),
            Statement::ForLoop{init,test,inc,block}=>{if let Some(s)=init{self.statement(s);}self.opt(test.as_deref());if let Some(s)=inc{self.statement(s);}self.block(block);}
            Statement::ForList(s)=>{self.opt(s.in_list.as_ref());self.block(&s.block);}
            Statement::ForKeyValue(s)=>{self.opt(s.in_list.as_ref());self.block(&s.block);}
            Statement::ForRange(s)=>{self.expr(&s.start);self.expr(&s.end);self.opt(s.step.as_ref());self.block(&s.block);}
            Statement::Var(s)=>self.opt(s.value.as_ref()),
            Statement::Vars(vars)=>{for v in vars{self.opt(v.value.as_ref());}}
            Statement::Setting{value,..}=>self.expr(value),
            Statement::Spawn{delay,block}=>{self.opt(delay.as_ref());self.block(block);}
            Statement::Switch{input,cases,default}=>{self.expr(input);for (cs,b) in cases.iter(){for c in &cs.elem {match c{Case::Exact(e)=>self.expr(e),Case::Range(a,b)=>{self.expr(a);self.expr(b);}}}self.block(b);}if let Some(b)=default{self.block(b);}}
            Statement::TryCatch{try_block,catch_block,..}=>{self.block(try_block);self.block(catch_block);}
            Statement::Continue(_)|Statement::Break(_)|Statement::Goto(_)=>{}
        }
    }
    fn expr(&mut self,e:&Expression) {
        match e {
            Expression::BinaryOp{lhs,rhs,..}|Expression::AssignOp{lhs,rhs,..}=>{self.expr(lhs);self.expr(rhs);}
            Expression::TernaryOp{cond,if_,else_}=>{self.expr(cond);self.expr(if_);self.expr(else_);}
            Expression::Base{term,follow}=>{
                let at=term.location;
                match &term.elem {
                    Term::Call(name,args)=>{
                        let target=self.proc.ty().get_proc(name).or_else(||self.tree.root().get_proc(name));
                        let resolution=if target.is_some_and(|p|p.ty().is_root()){"exact"}else{"static_candidate"};
                        self.add(at,name,"unqualified",resolution,target);self.args(args);
                    }
                    Term::GlobalCall(name,args)=>{self.add(at,name,"global","exact",self.tree.root().get_proc(name));self.args(args);}
                    Term::SelfCall(args)=>{let p=self.proc;self.add(at,p.name(),"self","exact",Some(p));self.args(args);}
                    Term::ParentCall(args)=>{let p=self.proc;self.add(at,p.name(),"parent","exact",p.parent_proc());self.args(args);}
                    Term::Expr(e)=>self.expr(e),
                    Term::Prefab(p)=>{for (_,v) in p.vars.iter(){self.expr(v);}}
                    Term::InterpString(_,parts)=>{for (e,_) in parts.iter(){self.opt(e.as_ref());}}
                    Term::NewPrefab{prefab,args}=>{
                        let path=prefab.path.to_string();
                        let target=self.tree.find(&path).and_then(|t|t.get_proc("New"));
                        self.add(at,"New","constructor","static_candidate",target);
                        for (_,v) in prefab.vars.iter(){self.expr(v);}
                        if let Some(args)=args{self.args(args);}
                    }
                    Term::NewImplicit{args}|Term::NewMiniExpr{args,..}=>{self.add(at,"New","constructor","unresolved",None);if let Some(args)=args{self.args(args);}}
                    Term::List(args)=>self.args(args),
                    Term::Input{args,in_list,..}|Term::Locate{args,in_list}=>{self.args(args);self.opt(in_list.as_deref());}
                    Term::Pick(args)=>{for (w,e) in args.iter(){self.opt(w.as_ref());self.expr(e);}}
                    Term::DynamicCall(a,b)=>{self.add(at,"call","dynamic","unresolved",None);self.args(a);self.args(b);}
                    Term::ExternalCall{library,function,args}=>{self.add(at,"call_ext","external","unresolved",None);self.opt(library.as_deref());self.expr(function);self.args(args);}
                    Term::Null|Term::Int(_)|Term::Float(_)|Term::Ident(_)|Term::String(_)|Term::Resource(_)|Term::As(_)|Term::__PROC__|Term::__TYPE__|Term::__IMPLIED_TYPE__|Term::GlobalIdent(_)=>{}
                }
                for (i,f) in follow.iter().enumerate(){
                    match &f.elem {
                        Follow::Index(_,e)=>self.expr(e),
                        Follow::Call(_,name,args)=>{
                            let (kind,target)=if i==0 {
                                match &term.elem {
                                    Term::Ident(id) if id.as_str()=="src"=>("src",self.proc.ty().get_proc(name)),
                                    Term::Ident(id) if id.as_str()=="global"=>("global",self.tree.root().get_proc(name)),
                                    _=>("member",None)
                                }
                            }else{("member",None)};
                            self.add(f.location,name,kind,if kind=="global"{"exact"}else{"static_candidate"},target);
                            self.args(args);
                        }
                        Follow::Field(..)|Follow::Unary(_)|Follow::StaticField(_)|Follow::ProcReference(_)=>{}
                    }
                }
            }
        }
    }
}
fn sites<'a>(tree:&'a ObjectTree,p:ProcRef<'a>)->Vec<Site>{
    let mut v=Visitor{tree,proc:p,sites:Vec::new()};
    if let Some(code)=&p.get().code {v.block(code);}
    for param in p.get().parameters.iter(){v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());}
    v.sites
}
fn find<'a>(tree:&'a ObjectTree,key:&Key)->Option<ProcRef<'a>>{
    tree.find(&key.owner)?.iter_self_procs().find(|p|p.name()==key.name && p.index()==key.index)
}
pub(super) fn query(ctx:&dm::Context,tree:&ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
    let path=q["path"].as_str().ok_or("Missing path")?;
    let name=q["name"].as_str().ok_or("Missing procedure name")?;
    let ty=tree.find(if path=="/"{""}else{path}).ok_or("Unknown type")?;
    let proc=if let Some(index)=q["definitionIndex"].as_u64(){
        ty.iter_self_procs().find(|p|p.name()==name && p.index() as u64==index)
    }else{ty.get_proc(name)}.ok_or("Unknown procedure or definition index")?;
    let key=Key::of(proc);
    let coverage="AST calls and parameter expressions; no receiver type inference, runtime dispatch expansion, implicit operator calls or callback registration";
    let result=match q["method"].as_str().unwrap_or("") {
        "callees"=>json!({"procedure":key.value(),"coverage":coverage,"calls":page(sites(tree,proc).iter().map(|s|s.value(ctx,&key)).collect(),offset,limit)}),
        "callers"=>{
            // Scan the existing parsed tree, not the filesystem. Only retain matching sites.
            let mut matches=Vec::new();let mut scanned=0usize;let mut total=0usize;let mut bytes=0usize;let mut blocked=false;
            let include_unresolved=q["direct"].as_bool().unwrap_or(false);
            for t in tree.iter_types(){for p in t.iter_self_procs(){
                scanned+=1;
                let source=Key::of(p);
                for s in sites(tree,p){
                    if s.target.as_ref()!=Some(&key) && !(include_unresolved && s.target.is_none() && s.name==name){continue;}
                    total+=1;
                    if total<=offset || matches.len()>=limit || blocked{continue;}
                    let item=s.value(ctx,&source);bytes+=item.to_string().len();
                    if bytes>100_000 {blocked=true;continue;}
                    matches.push(item);
                }
            }}
            let start=offset.min(total);let end=start+matches.len();
            json!({"procedure":key.value(),"coverage":coverage,"scannedProcedures":scanned,"includesUnresolvedNameMatches":include_unresolved,
                "calls":{"total":total,"offset":start,"nextOffset":if end<total && end>start{Some(end)}else{None},"oversizedItem":end==start && start<total,"items":matches}})
        }
        "callgraph"=>{
            let depth=q["depth"].as_u64().unwrap_or(2).clamp(1,5) as usize;
            let max_nodes=q["limit"].as_u64().unwrap_or(30).clamp(1,50) as usize;
            let mut queue=VecDeque::from([(key.clone(),0usize)]);
            let mut seen=BTreeSet::from([key.clone()]);
            let mut nodes=Vec::new();let mut edges=Vec::new();let mut truncated=false;
            while let Some((source,d))=queue.pop_front(){
                nodes.push(source.value());
                if d>=depth{continue;}
                let Some(p)=find(tree,&source)else{continue;};
                for s in sites(tree,p){
                    if edges.len()>=200{truncated=true;break;}
                    if let Some(target)=&s.target{
                        if !seen.contains(target){
                            if seen.len()>=max_nodes{truncated=true;}else{seen.insert(target.clone());queue.push_back((target.clone(),d+1));}
                        }
                    }
                    edges.push(s.value(ctx,&source));
                }
            }
            json!({"procedure":key.value(),"coverage":coverage,"depth":depth,"nodes":nodes,"edges":edges,"truncated":truncated})
        }
        _=>return Err("Unknown call query".into())
    };
    Ok(result)
}
