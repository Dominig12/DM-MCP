// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc,call_analysis};
use dreammaker as dm;
use dm::constants::Constant;
use dm::objtree::ObjectTree;
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet};

struct Site{owner:String,name:String,kind:&'static str,location:dm::Location,definition_index:Option<usize>}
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
                    for path in paths{next.add(path,Site{owner:owner.to_owned(),name:name.to_string(),kind:"initial_value",location:var.value.location,definition_index:None})?;}
                }
            }
            for p in ty.iter_self_procs(){
                for (path,location) in call_analysis::resource_literals(tree,p){
                    next.add(path,Site{owner:owner.to_owned(),name:p.name().to_owned(),kind:"proc_literal",location,definition_index:Some(p.index())})?;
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
                let symbol_id=if let Some(index)=s.definition_index{
                    Some(super::position_index::proc_id(&s.owner,&s.name,index))
                }else{
                    tree.find(if s.owner=="/"{""}else{s.owner.as_str()})
                        .and_then(|ty|ty.get_var_declaration(&s.name))
                        .filter(|d|!d.location.is_builtins()&&d.location.file!=dm::FileId::UNKNOWN)
                        .and_then(|d|super::position_index::declaration_id("var",&s.name,&loc(ctx,d.location)))
                };
                let v=json!({"resource":path,"owner":s.owner,"name":s.name,"kind":s.kind,"symbolId":symbol_id,"location":loc(ctx,s.location)});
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
// Folded constants can reveal dependencies that are not in the procedure
// AST. They are semantic values, not proof of the original source spelling.
use super::type_constant_paths::collect_type_constants;
pub(super) fn type_move_constants(ctx:&dm::Context,tree:&ObjectTree,source:&str,destination:&str,offset:usize,limit:usize)->Value{
    const MAX_WORK:usize=1_000_000;
    let mut work=0usize;let mut rows=Vec::new();let mut bytes=0usize;
    let mut total=0usize;let mut fields=0usize;let mut affected=0usize;
    let mut outside=0usize;let mut unavailable=0usize;let mut unresolved=0usize;
    let mut truncated_fields=0usize;let mut limited=false;let mut output_limited=false;
    let mut counts=BTreeMap::<&'static str,usize>::new();
    'types: for ty in tree.iter_types(){
        if work>=MAX_WORK{limited=true;break;}
        work+=1;
        let owner=if ty.is_root(){"/"}else{ty.path.as_str()};
        for (name,var) in ty.vars.iter(){
            if work>=MAX_WORK{limited=true;break 'types;}
            work+=1;
            let at=var.value.location;
            if at.is_builtins()||at.file==dm::FileId::UNKNOWN{continue;}
            let Some(value)=&var.value.constant else{
                if var.value.expression.is_some(){unavailable+=1;}
                continue;
            };
            fields+=1;
            let initial=(MAX_WORK-work).min(10_000);
            let mut budget=initial;let mut truncated=false;
            let mut paths=BTreeSet::new();
            collect_type_constants(value,source,&mut paths,0,&mut budget,&mut truncated);
            work+=initial-budget;
            if truncated{truncated_fields+=1;limited=true;}
            if !paths.is_empty(){affected+=1;}
            let literal_shape=if paths.is_empty(){None}else{super::type_constant_paths::literal_path_shape(value,0,&mut 32usize)};
            for (kind,path) in paths{
                total+=1;*counts.entry(kind).or_default()+=1;
                let external=!super::within_move_path(owner,source);
                if external{outside+=1;}
                let resolved=tree.find(&path).is_some();
                if !resolved{unresolved+=1;}
                let projected=format!("{}{}",destination,&path[source.len()..]);
                let direct_literal=matches!(value,Constant::Prefab(p) if p.vars.is_empty()&&p.path.to_string()==path);
                let declaration_id=var.declaration.as_ref().filter(|d|d.location.file==at.file&&d.location.line==at.line)
                    .and_then(|_|super::position_index::field_id(ctx,ty,name.as_str(),at));
                // A top-level typed null can be a consequence of a
                // declaration, not an independently spelled path. Keep
                // the declaration identity and exact declared type as
                // evidence; the host must also verify the physical line.
                let implicit_declaration=var.declaration.as_ref().filter(|d|
                    kind=="typed_null"&&matches!(value,Constant::Null(Some(p)) if p.to_string()==path)&&
                    d.location.file==at.file&&d.location.line==at.line&&
                    !d.var_type.type_path.is_empty()&&
                    format!("/{}",d.var_type.type_path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/"))==path)
                    .and_then(|d|super::position_index::declaration_id("var",name.as_str(),&loc(ctx,d.location)));
                let row=json!({"kind":kind,"owner":owner,"name":name.to_string(),"location":loc(ctx,at),
                    "referencedPath":path,"projectedPath":projected,"targetResolved":resolved,"externalOwner":external,
                    "directFoldedPrefab":direct_literal,"literalPathShape":literal_shape,"declarationSymbolId":declaration_id,
                    "typedNullDeclarationSymbolId":implicit_declaration,
                    "requiresReview":true,"sourceSpellingVerified":false});
                let size=row.to_string().len();
                if rows.len()<8192&&bytes+size<=2*1024*1024{bytes+=size;rows.push(row);}
                else{output_limited=true;}
            }
        }
    }
    rows.sort_by(|a,b|a["owner"].as_str().cmp(&b["owner"].as_str())
        .then_with(||a["name"].as_str().cmp(&b["name"].as_str()))
        .then_with(||a["kind"].as_str().cmp(&b["kind"].as_str()))
        .then_with(||a["referencedPath"].as_str().cmp(&b["referencedPath"].as_str())));
    let retained=rows.len();let mut references=super::page(rows,offset,limit);
    references["totalObserved"]=json!(total);
    references["omittedByInventoryCap"]=json!(total-retained);
    json!({"status":"review_required","sourcePath":source,"destinationPath":destination,"references":references,
        "kindCounts":counts,"fieldsWithFoldedValuesInspected":fields,"affectedFields":affected,"externalOwnerDependencies":outside,
        "unavailableInitializerValues":unavailable,"unresolvedTargets":unresolved,"truncatedFields":truncated_fields,
        "work":work,"scanLimited":limited||output_limited,"complete":false,"writesPerformed":false,"safeToApply":false,
        "coverage":"Bounded folded field/global value traversal, including list keys/values, prefab overrides, symbolic constructors and typed nulls. Deduplicated by field, kind and path. Folded values may be computed or inferred and do not establish original source tokens. Unfolded initializers, string paths, dynamic values, maps and physical edit ranges are not covered."})
}
pub(super) fn types(tree:&ObjectTree,q:&Value)->Result<Value,String>{
    let raw=q["name"].as_str().ok_or("Missing type list")?;
    let paths:Vec<String>=serde_json::from_str(raw).map_err(|e|e.to_string())?;
    if paths.len()>100{return Err("Type batch limit is 100".into());}
    Ok(json!({"types":paths.iter().map(|p|json!({"path":p,"known":p.starts_with('/')&&tree.find(p).is_some()})).collect::<Vec<_>>()}))
}
