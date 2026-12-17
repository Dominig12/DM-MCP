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
fn scope_allows(ty:TypeRef<'_>,t:TypeRef<'_>,v:&TypeVar,scope:&str)->bool{
    match scope{
        "effective"=>true,
        "local"=>t.path==ty.path,
        "declared"=>t.path==ty.path&&v.declaration.is_some(),
        _=>false,
    }
}
#[derive(Clone,Copy)]
pub(super) enum Scalar<'a>{ Number(f64), Text(&'a str), Null }
impl Scalar<'_>{
    fn rank(self)->u8{match self{Self::Number(_)=>0,Self::Text(_)=>1,Self::Null=>2}}
    fn compare(self,other:Scalar<'_>)->Option<std::cmp::Ordering>{
        match (self,other){
            (Self::Number(a),Scalar::Number(b))=>a.partial_cmp(&b),
            (Self::Text(a),Scalar::Text(b))=>Some(a.cmp(b)),
            (Self::Null,Scalar::Null)=>Some(std::cmp::Ordering::Equal),
            _=>None,
        }
    }
}
fn scalar(c:&Constant)->Option<Scalar<'_>>{
    match c{
        Constant::Float(n) if n.is_finite()=>Some(Scalar::Number(*n as f64)),
        Constant::String(s)=>Some(Scalar::Text(s.as_ref())),
        Constant::Null(_)=>Some(Scalar::Null),
        _=>None,
    }
}
fn field_constant<'a>(ty:TypeRef<'a>,types:&[TypeRef<'a>],name:&str,scope:&str)->(&'static str,Option<&'a Constant>){
    let Some((t,v))=types.iter().find_map(|&t|t.get().vars.get(name).map(|v|(t,v))) else{return ("missing",None);};
    if !scope_allows(ty,t,v,scope){return ("outside_scope",None);}
    match v.value.constant.as_ref(){
        Some(c)=>("available",Some(c)),
        None=>("not_evaluated",None),
    }
}
fn field<'a>(ty:TypeRef<'a>,types:&[TypeRef<'a>],name:&str,scope:&str)->(&'static str,Option<Scalar<'a>>){
    let (state,c)=field_constant(ty,types,name,scope);
    (state,c.and_then(scalar))
}
const MAX_LIST_VISITS:usize=4096;
pub(super) const LIST_QUERY_BUDGET:usize=1_000_000;
pub(super) struct Predicate<'a>{field:&'a str,op:&'a str,value:&'a Value}
pub(super) fn predicates(q:&Value)->Result<Vec<Predicate<'_>>,String>{
    let values=match q.get("filters"){
        None|Some(Value::Null)=>return Ok(Vec::new()),
        Some(Value::Array(values)) if values.len()<=8=>values,
        _=>return Err("Expected at most 8 filters".into()),
    };
    let mut result=Vec::new();
    for p in values{
        let field=p["field"].as_str().filter(|s|!s.trim().is_empty()&&s.len()<=512).ok_or("Invalid filter field")?;
        let op=p["op"].as_str().ok_or("Missing filter operator")?;
        let value=&p["value"];
        match op{
            "state"=>if !matches!(value.as_str(),Some("available"|"missing"|"outside_scope"|"not_evaluated")){return Err("Invalid state filter".into());},
            "has_type_key"|"has_type_value"=>{
                let path=value.as_str().ok_or("Expected absolute DM type path")?;
                if !path.starts_with('/')||path.len()>4096||path.len()<2||path[1..].split('/').any(|p|p.is_empty()||!p.chars().all(|c|c.is_ascii_alphanumeric()||c=='_')){
                    return Err("Invalid absolute DM type path operand".into());
                }
            },
            "eq"|"ne"|"lt"|"le"|"gt"|"ge"|"has_key"|"has_value"=>{
                let comparable=match value{
                    Value::Number(n)=>n.as_f64().is_some_and(f64::is_finite),
                    Value::String(s)=>s.len()<=4096,
                    Value::Null=>matches!(op,"eq"|"ne"|"has_key"|"has_value"),
                    _=>false,
                };
                if !comparable{return Err("Invalid scalar filter value".into());}
            },
            _=>return Err("Invalid filter operator".into()),
        }
        result.push(Predicate{field,op,value});
    }
    Ok(result)
}
impl Predicate<'_>{
    fn list_member(&self,actual:&Constant,budget:&mut usize)->Option<bool>{
        let Constant::List(args)=actual else{return None;};
        let type_path=matches!(self.op,"has_type_key"|"has_type_value");
        let use_value=matches!(self.op,"has_value"|"has_type_value");
        let mut indeterminate=false;
        for (index,(key,value)) in args.iter().enumerate(){
            if index>=MAX_LIST_VISITS||*budget==0{return None;}
            *budget-=1;
            let candidate=if use_value{let Some(value)=value.as_ref() else{continue;};value}else{key};
            let found=match candidate{
                Constant::New{..}|Constant::Call(..)=>None,
                Constant::Float(n) if !n.is_finite()=>None,
                Constant::Prefab(p) if type_path=>Some(self.value.as_str()==Some(p.path.to_string().as_str())),
                _ if type_path=>Some(false),
                _=>match (scalar(candidate),self.value){
                    (Some(Scalar::Number(a)),Value::Number(b))=>b.as_f64().map(|b|a==b),
                    (Some(Scalar::Text(a)),Value::String(b))=>Some(a==b),
                    (Some(Scalar::Null),Value::Null)=>Some(true),
                    _=>Some(false),
                },
            };
            match found{Some(true)=>return Some(true),Some(false)=>{},None=>indeterminate=true}
        }
        if indeterminate{None}else{Some(false)}
    }
    fn test(&self,state:&str,actual:Option<&Constant>,budget:&mut usize)->Option<bool>{
        use std::cmp::Ordering::{Equal,Less,Greater};
        if self.op=="state"{return Some(self.value.as_str()==Some(state));}
        if matches!(self.op,"has_key"|"has_value"|"has_type_key"|"has_type_value"){
            return self.list_member(actual?,budget);
        }
        let expected=match self.value{
            Value::Number(n)=>Scalar::Number(n.as_f64()?),
            Value::String(s)=>Scalar::Text(s),
            Value::Null=>Scalar::Null,
            _=>return None,
        };
        let order=scalar(actual?)?.compare(expected)?;
        Some(match self.op{
            "eq"=>order==Equal,"ne"=>order!=Equal,"lt"=>order==Less,"le"=>order!=Greater,
            "gt"=>order==Greater,"ge"=>order!=Less,_=>return None,
        })
    }
}
pub(super) fn select<'a>(ty:TypeRef<'a>,filters:&[Predicate<'_>],sort_field:Option<&str>,scope:&str,unknown:&mut [usize],list_budget:&mut usize)->Result<(bool,Option<Scalar<'a>>),String>{
    if filters.is_empty()&&sort_field.is_none(){return Ok((true,None));}
    let types=hierarchy(ty)?;
    let mut matches=true;
    for (i,p) in filters.iter().enumerate(){
        let (state,actual)=field_constant(ty,&types,p.field,scope);
        match p.test(state,actual,list_budget){Some(true)=>{},Some(false)=>matches=false,None=>{unknown[i]+=1;matches=false;}}
    }
    let key=if matches{sort_field.and_then(|name|field(ty,&types,name,scope).1)}else{None};
    Ok((matches,key))
}
pub(super) fn sort_compare(a:Option<Scalar<'_>>,b:Option<Scalar<'_>>,descending:bool)->std::cmp::Ordering{
    use std::cmp::Ordering::{Equal,Less,Greater};
    match (a,b){
        (Some(a),Some(b))=>{
            let order=a.rank().cmp(&b.rank()).then_with(||a.compare(b).unwrap_or(Equal));
            if descending{order.reverse()}else{order}
        },
        (Some(_),None)=>Less,(None,Some(_))=>Greater,(None,None)=>Equal,
    }
}
// Aggregate native scalar values, not the potentially truncated JSON projection.
// Group keys borrow strings from the retained Object Tree; no copies per descendant.
#[derive(Clone,Copy,PartialEq,Eq,PartialOrd,Ord)]
enum GroupKey<'a>{ Number(u64), Text(&'a str), Null, Unknown(&'static str) }
impl<'a> GroupKey<'a>{
    fn from_field(state:&'static str,scalar:Option<Scalar<'a>>)->Self{
        match scalar{
            Some(Scalar::Number(n))=>GroupKey::Number(if n==0.0{0}else{n.to_bits()}),
            Some(Scalar::Text(s)) if s.len()<=4096=>GroupKey::Text(s),
            Some(Scalar::Text(_))=>GroupKey::Unknown("oversized_string"),
            Some(Scalar::Null)=>GroupKey::Null,
            None=>GroupKey::Unknown(if state=="available"{"non_scalar"}else{state}),
        }
    }
    fn json(self)->Value{
        match self{
            Self::Number(bits)=>json!({"state":"available","kind":"number","value":f64::from_bits(bits)}),
            Self::Text(s)=>json!({"state":"available","kind":"string","value":s}),
            Self::Null=>json!({"state":"available","kind":"null","value":null}),
            Self::Unknown(state)=>json!({"state":state}),
        }
    }
}
#[derive(Default)]
struct Statistics{count:usize,numeric_count:usize,sum:f64,min:Option<f64>,max:Option<f64>}
impl Statistics{
    fn add(&mut self,scalar:Option<Scalar<'_>>){
        self.count+=1;
        if let Some(Scalar::Number(n))=scalar{
            self.numeric_count+=1;self.sum+=n;
            self.min=Some(self.min.map_or(n,|v|v.min(n)));
            self.max=Some(self.max.map_or(n,|v|v.max(n)));
        }
    }
    fn json(&self)->Value{
        json!({"numericCount":self.numeric_count,"excludedCount":self.count-self.numeric_count,
            "sum":(self.numeric_count>0).then_some(self.sum),"min":self.min,"max":self.max,
            "mean":(self.numeric_count>0).then(||self.sum/self.numeric_count as f64)})
    }
}
#[derive(Default)]
pub(super) struct SubtypeCounts<'a>{all:Statistics,groups:BTreeMap<GroupKey<'a>,Statistics>}
impl<'a> SubtypeCounts<'a>{
    pub(super) fn add(&mut self,ty:TypeRef<'a>,scope:&str,group_field:Option<&str>,aggregate_field:Option<&str>)->Result<(),String>{
        if group_field.is_none()&&aggregate_field.is_none(){self.all.add(None);return Ok(());}
        let types=hierarchy(ty)?;
        let aggregate=aggregate_field.and_then(|name|field(ty,&types,name,scope).1);
        self.all.add(aggregate);
        if let Some(name)=group_field{
            let (state,scalar)=field(ty,&types,name,scope);
            let key=GroupKey::from_field(state,scalar);
            if self.groups.len()>=20_000&&!self.groups.contains_key(&key){return Err("Group capacity exceeded; narrow the subtype query".into());}
            self.groups.entry(key).or_default().add(aggregate);
        }
        Ok(())
    }
    pub(super) fn result(self,group_field:Option<&str>,aggregate_field:Option<&str>,offset:usize,limit:usize)->Value{
        let mut result=json!({"matchedCount":self.all.count,"groupField":group_field,"aggregateField":aggregate_field});
        if aggregate_field.is_some(){result["aggregate"]=self.all.json();}
        if group_field.is_some(){
            let mut groups:Vec<_>=self.groups.into_iter().collect();
            groups.sort_by(|(ak,a),(bk,b)|b.count.cmp(&a.count).then_with(||ak.cmp(bk)));
            let total=groups.len();
            let start=offset.min(total);
            let mut bytes=0;
            let mut items=Vec::new();
            for (key,stats) in groups.into_iter().skip(start).take(limit){
                let mut row=json!({"key":key.json(),"count":stats.count});
                if aggregate_field.is_some(){row["aggregate"]=stats.json();}
                let cost=row.to_string().len();
                if bytes+cost>100_000{break;}
                bytes+=cost;items.push(row);
            }
            let end=start+items.len();
            result["groups"]=json!({"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":items});
        }
        result
    }
}
// Compact projection reuses the same hierarchy and constant representation as var_context.
pub(super) fn project_fields(ctx:&dm::Context,ty:TypeRef<'_>,fields:&[&str],scope:&str)->Result<Value,String>{
    let types=hierarchy(ty)?;
    let mut result=Vec::with_capacity(fields.len());
    for &name in fields{
        let defs:Vec<_>=types.iter().filter_map(|&t|t.get().vars.get(name).map(|v|(t,v))).collect();
        let declaration=defs.iter().find_map(|&(t,v)|v.declaration.as_ref().map(|d|(t,d)));
        let selected=defs.first().copied().filter(|(t,v)|scope_allows(ty,*t,v,scope));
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
