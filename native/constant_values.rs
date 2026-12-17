// SPDX-License-Identifier: GPL-3.0-or-later
use super::loc;
use dreammaker as dm;
use dm::constants::{Constant,Arguments,Pop};
use dm::objtree::{ObjectTree,TypeRef,TypeVar};
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet};

struct Budget { nodes:usize, chars:usize, truncated:bool }
impl Budget{
    fn new()->Self{Self{nodes:160,chars:6000,truncated:false}}
    fn string(&mut self,s:&str)->String{
        let text:String=s.chars().take(self.chars.min(2000)).collect();
        self.chars=self.chars.saturating_sub(text.chars().count());
        if text.len()<s.len(){self.truncated=true;}
        text
    }
    fn args(&mut self,args:&Arguments,depth:usize)->Value{
        let mut items=Vec::new();
        for (key,value) in args.iter(){
            if self.nodes==0||items.len()>=60{self.truncated=true;break;}
            let key=self.constant(key,depth+1);
            let value=value.as_ref().map(|v|self.constant(v,depth+1));
            items.push(json!({"key":key,"associated":value.is_some(),"value":value}));
        }
        json!({"total":args.len(),"items":items,"truncated":items.len()<args.len()})
    }
    fn prefab(&mut self,p:&Pop,depth:usize)->Value{
        let path=self.string(&p.path.to_string());
        let mut vars=Vec::new();
        for (name,value) in p.vars.iter(){
            if self.nodes==0||vars.len()>=60{self.truncated=true;break;}
            vars.push(json!({"name":self.string(name),"value":self.constant(value,depth+1)}));
        }
        json!({"path":path,"vars":vars,"varsTotal":p.vars.len(),"varsTruncated":vars.len()<p.vars.len()})
    }
    fn constant(&mut self,c:&Constant,depth:usize)->Value{
        if self.nodes==0||depth>8{self.truncated=true;return json!({"kind":"truncated"});}
        self.nodes-=1;
        match c{
            Constant::Null(path)=>json!({"kind":"null","typePath":path.as_ref().map(|p|self.string(&p.to_string()))}),
            Constant::Float(n)=>if n.is_finite(){json!({"kind":"number","value":*n})}else{
                json!({"kind":"number","value":null,"special":if n.is_nan(){"NaN"}else if n.is_sign_negative(){"-Infinity"}else{"Infinity"}})
            },
            Constant::String(s)=>json!({"kind":"string","value":self.string(s)}),
            Constant::Resource(s)=>json!({"kind":"resource","path":self.string(s)}),
            Constant::Prefab(p)=>json!({"kind":"typepath","prefab":self.prefab(p,depth)}),
            Constant::List(args)=>json!({"kind":"list","entries":self.args(args,depth)}),
            Constant::New{type_,args}=>json!({"kind":"new","symbolic":true,
                "type":type_.as_ref().map(|p|self.prefab(p,depth)),
                "arguments":args.as_ref().map(|a|self.args(a,depth))}),
            Constant::Call(function,args)=>json!({"kind":"constructor","symbolic":true,
                "function":function.to_string(),"arguments":self.args(args,depth)}),
        }
    }
}
fn value(c:&Constant)->Value{
    let mut budget=Budget::new();
    let data=budget.constant(c,0);
    json!({"data":data,"truncated":budget.truncated})
}
fn owner(t:TypeRef<'_>)->&str{if t.is_root(){"/"}else{&t.get().path}}
fn hierarchy(ty:TypeRef<'_>)->Result<Vec<TypeRef<'_>>,String>{
    let mut seen=BTreeSet::new();
    let mut result=Vec::new();
    let mut current=Some(ty);
    while let Some(t)=current{
        // Global variables are not instance members. Query "/" explicitly.
        if t.is_root()&&!ty.is_root(){break;}
        if !seen.insert(t.path.clone())||result.len()>=128{return Err("Inheritance cycle or depth limit".into());}
        result.push(t);
        current=t.parent_type();
    }
    Ok(result)
}
fn definition(ctx:&dm::Context,t:TypeRef<'_>,v:&TypeVar,symbol_id:Option<&str>)->Value{
    let c=v.value.constant.as_ref();
    json!({"owner":owner(t),"symbolId":symbol_id,"location":loc(ctx,v.value.location),
        "isDeclaration":v.declaration.is_some(),"hasInitializer":v.value.expression.is_some(),
        "state":if c.is_some(){"available"}else{"not_evaluated"},
        "initialValue":c.map(value)})
}
// Compact projection reuses the same hierarchy and constant representation as var_context.
pub(super) fn project_fields(ctx:&dm::Context,ty:TypeRef<'_>,fields:&[&str],scope:&str)->Result<Value,String>{
    let types=hierarchy(ty)?;
    let mut result=Vec::with_capacity(fields.len());
    for &name in fields{
        let defs:Vec<_>=types.iter().filter_map(|&t|t.get().vars.get(name).map(|v|(t,v))).collect();
        let declaration=defs.iter().find_map(|&(t,v)|v.declaration.as_ref().map(|d|(t,d)));
        let selected=defs.first().copied().filter(|(t,v)|match scope{
            "effective"=>true,
            "local"=>t.path==ty.path,
            "declared"=>t.path==ty.path&&v.declaration.is_some(),
            _=>false,
        });
        let Some((t,v))=selected else{
            result.push(json!({"name":name,"state":if defs.is_empty(){"missing"}else{"outside_scope"}}));
            continue;
        };
        let symbol_id=declaration.and_then(|(_,d)|super::position_index::declaration_id("var",name,&loc(ctx,d.location)));
        let mut row=definition(ctx,t,v,symbol_id.as_deref());
        row["name"]=json!(name);
        row["declarationOwner"]=json!(declaration.map(|(t,_)|owner(t)));
        // A single large compound constant must not make the entire page unpageable.
        if row["initialValue"].to_string().len()>6000{
            row["initialValue"]=json!({"data":{"kind":"truncated"},"truncated":true});
        }
        result.push(row);
    }
    Ok(json!(result))
}
pub(super) fn evaluate(expression:&str)->Result<Value,String>{
    if expression.is_empty()||expression.len()>4096{return Err("Expected a nonempty context-free DM expression of at most 4096 UTF-8 bytes".into());}
    // This is the upstream context-free constant folder, not a VM or compiler run.
    // No project variables, macros, proc invocation or environment lookup.
    match dm::constants::evaluate_str(dm::Location::UNKNOWN,expression.as_bytes()){
        Ok(c)=>Ok(json!({"evaluated":true,"value":value(&c),"scope":"context_free","runtimeExecuted":false})),
        Err(e)=>Ok(json!({"evaluated":false,"message":e.description(),"code":e.errortype(),
            "scope":"context_free","runtimeExecuted":false}))
    }
}
pub(super) fn query(ctx:&dm::Context,tree:&ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
    let path=q["path"].as_str().ok_or("Missing path")?;
    let ty=tree.find(if path=="/"{""}else{path}).ok_or("Unknown type")?;
    let name=q["name"].as_str().unwrap_or("");
    let types=hierarchy(ty)?;
    let coverage="Initial values available in the SpacemanDMM object tree, not live object state. Static/global/non-foldable initializers may be unavailable. New and constructor values are symbolic.";
    match q["method"].as_str().unwrap_or(""){
        "var_context"=>{
            if name.is_empty(){return Err("Variable name required".into());}
            let defs:Vec<_>=types.iter().filter_map(|&t|t.get().vars.get(name).map(|v|(t,v))).collect();
            let &(effective_owner,effective)=defs.first().ok_or("Unknown variable on requested type")?;
            let decl=defs.iter().find_map(|&(t,v)|v.declaration.as_ref().map(|d|json!({
                "owner":owner(t),"location":loc(ctx,d.location),
                "symbolId":super::position_index::declaration_id("var",name,&loc(ctx,d.location)),
                "typePath":d.var_type.type_path.to_string(),
                "flags":format!("{:?}",d.var_type.flags),
                "isConst":d.var_type.flags.is_const(),"isStatic":d.var_type.flags.is_static(),
                "isTmp":d.var_type.flags.is_tmp()
            })));
            let symbol_id=decl.as_ref().and_then(|d|d["symbolId"].as_str()).map(str::to_owned);
            let total=defs.len();
            let start=offset.min(total);
            let mut bytes=0;
            let items:Vec<_>=defs.iter().skip(start).take(limit).map(|&(t,v)|definition(ctx,t,v,symbol_id.as_deref()))
                .take_while(|v|{bytes+=v.to_string().len();bytes<=80_000}).collect();
            let end=start+items.len();
            Ok(json!({"path":path,"name":name,"symbolId":symbol_id,"coverage":coverage,"declaration":decl,
                "effective":definition(ctx,effective_owner,effective,symbol_id.as_deref()),
                "definitions":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                    "oversizedItem":end==start&&start<total,"items":items}}))
        }
        "var_list"=>{
            let mut members=BTreeMap::new();
            for &t in &types{for (name,v) in t.get().vars.iter(){
                members.entry(name.as_str()).or_insert((t,v));
            }}
            let only_const=q["direct"].as_bool().unwrap_or(false);
            let filter=name.to_lowercase();
            let matches:Vec<_>=members.into_iter().filter(|(name,_)|name.to_lowercase().contains(&filter))
                .filter_map(|(name,(t,v))|{
                    let d=types.iter().find_map(|ty|ty.get().vars.get(name).and_then(|v|v.declaration.as_ref()));
                    if only_const&&!d.is_some_and(|d|d.var_type.flags.is_const()){None}else{Some((name,t,v,d))}
                }).collect();
            let total=matches.len();
            let start=offset.min(total);
            let mut bytes=0;
            let items:Vec<_>=matches.into_iter().skip(start).take(limit).map(|(name,t,v,d)|{
                let symbol_id=d.and_then(|d|super::position_index::declaration_id("var",name,&loc(ctx,d.location)));
                json!({"name":name,"owner":owner(t),"symbolId":symbol_id,"location":loc(ctx,v.value.location),
                    "typePath":d.map(|d|d.var_type.type_path.to_string()),
                    "isConst":d.is_some_and(|d|d.var_type.flags.is_const()),
                    "hasInitializer":v.value.expression.is_some(),
                    "valueAvailable":v.value.constant.is_some()
                })
            }).take_while(|v|{bytes+=v.to_string().len();bytes<=100_000}).collect();
            let end=start+items.len();
            Ok(json!({"path":path,"query":name,"onlyConst":only_const,"coverage":coverage,
                "variables":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                    "oversizedItem":end==start&&start<total,"items":items}}))
        }
        _=>Err("Unknown variable query".into())
    }
}
