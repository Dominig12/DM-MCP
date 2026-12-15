// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc,page,call_analysis};
use dreammaker as dm;
use dm::constants::Constant;
use dm::objtree::ObjectTree;
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet};

struct Site{owner:String,name:String,kind:&'static str,location:dm::Location}
#[derive(Default)]
pub(super) struct ResourceIndex{
    sites:BTreeMap<String,Vec<Site>>,
    count:usize,
    hits:u64,
    ready:bool,
    partial:bool,
}
fn collect(c:&Constant,paths:&mut BTreeSet<String>,depth:usize,budget:&mut usize,partial:&mut bool){
    if depth>64||*budget==0{*partial=true;return;}
    *budget-=1;
    match c{
        Constant::Resource(p)=>{paths.insert(p.to_string());},
        Constant::List(args)|Constant::Call(_,args)=>{
            for (key,value) in args.iter(){
                collect(key,paths,depth+1,budget,partial);
                if let Some(v)=value{collect(v,paths,depth+1,budget,partial);}
                if *budget==0{*partial=true;break;}
            }
        },
        Constant::Prefab(p)=>{for (_,v) in p.vars.iter(){collect(v,paths,depth+1,budget,partial);if *budget==0{*partial=true;break;}}},
        Constant::New{type_,args}=>{
            if let Some(p)=type_{for (_,v) in p.vars.iter(){collect(v,paths,depth+1,budget,partial);if *budget==0{*partial=true;break;}}}
            if let Some(args)=args{for (key,value) in args.iter(){
                collect(key,paths,depth+1,budget,partial);
                if let Some(v)=value{collect(v,paths,depth+1,budget,partial);}
                if *budget==0{*partial=true;break;}
            }}
        },
        _=>{}
    }
}
impl ResourceIndex{
    fn add(&mut self,path:String,site:Site)->Result<(),String>{
        if self.count>=1_000_000{return Err("Resource reference index capacity exceeded".into());}
        self.sites.entry(path).or_default().push(site);self.count+=1;Ok(())
    }
    fn ensure(&mut self,tree:&ObjectTree)->Result<(),String>{
        if self.ready{self.hits+=1;return Ok(());}
        let mut next=Self::default();
        for ty in tree.iter_types(){
            let owner=if ty.is_root(){"/"}else{ty.path.as_str()};
            for (name,var) in ty.vars.iter(){
                if let Some(c)=&var.value.constant{
                    let mut paths=BTreeSet::new();let mut budget=10000;
                    collect(c,&mut paths,0,&mut budget,&mut next.partial);
                    for path in paths{next.add(path,Site{owner:owner.to_owned(),name:name.to_string(),kind:"initial_value",location:var.value.location})?;}
                }
            }
            for p in ty.iter_self_procs(){
                for (path,location) in call_analysis::resource_literals(tree,p){
                    next.add(path,Site{owner:owner.to_owned(),name:p.name().to_owned(),kind:"proc_literal",location})?;
                }
            }
        }
        for sites in next.sites.values_mut(){sites.sort_by(|a,b|(a.location,&a.owner,&a.name,a.kind).cmp(&(b.location,&b.owner,&b.name,b.kind)));}
        next.ready=true;*self=next;Ok(())
    }
    pub(super) fn query(&mut self,ctx:&dm::Context,tree:&ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        self.ensure(tree)?;
        let filter=q["name"].as_str().unwrap_or("");
        let exact=q["direct"].as_bool().unwrap_or(false);
        if q["method"].as_str()==Some("resource_names"){
            let matches:Vec<_>=self.sites.iter().filter(|(path,_)|if exact{path.as_str()==filter}else{path.contains(filter)}).collect();
            let total=matches.len();
            let start=offset.min(total);
            let mut bytes=0;
            let items:Vec<_>=matches.into_iter().skip(start).take(limit).map(|(path,sites)|json!({"resource":path,"referenceCount":sites.len()}))
                .take_while(|v|{bytes+=v.to_string().len();bytes<=80_000}).collect();
            let end=start+items.len();
            return Ok(json!({"query":filter,"index":{"resources":self.sites.len(),"sites":self.count,"hits":self.hits,"partial":self.partial},
                "resources":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                    "oversizedItem":end==start&&start<total,"items":items}}));
        }
        let mut items=Vec::new();
        // Page across individual sites, not just resource names.
        let mut total=0usize;let mut bytes=0usize;let mut capped=false;
        for (path,sites) in &self.sites{
            if (exact&&path!=filter)||(!exact&&!path.contains(filter)){continue;}
            for s in sites{
                let i=total;total+=1;
                if i<offset||items.len()>=limit||capped{continue;}
                let v=json!({"resource":path,"owner":s.owner,"name":s.name,"kind":s.kind,"location":loc(ctx,s.location)});
                bytes+=v.to_string().len();if bytes>100_000{capped=true;continue;}items.push(v);
            }
        }
        let start=offset.min(total);let end=start+items.len();
        Ok(json!({"query":filter,"exact":exact,"index":{"resources":self.sites.len(),"sites":self.count,"hits":self.hits,"partial":self.partial},
            "references":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":items},
            "coverage":"Folded variable initializers (location of declaration/value, deduplicated per variable) and explicit resource literals in visited procedure AST/parameter expressions. Not dynamic strings, runtime loads, unfurled initializers or every possible AST construct."}))
    }
}
pub(super) fn types(tree:&ObjectTree,q:&Value)->Result<Value,String>{
    let raw=q["name"].as_str().ok_or("Missing type list")?;
    let paths:Vec<String>=serde_json::from_str(raw).map_err(|e|e.to_string())?;
    if paths.len()>100{return Err("Type batch limit is 100".into());}
    Ok(json!({"types":paths.iter().map(|p|json!({"path":p,"known":p.starts_with('/')&&tree.find(p).is_some()})).collect::<Vec<_>>()}))
}
