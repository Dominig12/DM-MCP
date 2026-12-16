// SPDX-License-Identifier: GPL-3.0-or-later
use dreammaker::constants::Constant;
use std::collections::BTreeSet;

pub(super) fn collect_type_constants(c:&Constant,source:&str,paths:&mut BTreeSet<(&'static str,String)>,
    depth:usize,budget:&mut usize,truncated:&mut bool){
    if depth>64||*budget==0{*truncated=true;return;}
    *budget-=1;
    let mut add=|kind:&'static str,path:String|{
        if path==source||path.strip_prefix(source).is_some_and(|s|s.starts_with('/')){paths.insert((kind,path));}
    };
    match c{
        Constant::Null(Some(p))=>add("typed_null",p.to_string()),
        Constant::Prefab(p)=>{
            add("constant_typepath",p.path.to_string());
            for (_,v) in p.vars.iter(){
                collect_type_constants(v,source,paths,depth+1,budget,truncated);
                if *budget==0{*truncated=true;break;}
            }
        },
        Constant::List(args)|Constant::Call(_,args)=>{
            for (key,value) in args.iter(){
                collect_type_constants(key,source,paths,depth+1,budget,truncated);
                if let Some(v)=value{collect_type_constants(v,source,paths,depth+1,budget,truncated);}
                if *budget==0{*truncated=true;break;}
            }
        },
        Constant::New{type_,args}=>{
            if let Some(p)=type_{
                add("constant_constructor",p.path.to_string());
                for (_,v) in p.vars.iter(){
                    collect_type_constants(v,source,paths,depth+1,budget,truncated);
                    if *budget==0{*truncated=true;break;}
                }
            }
            if let Some(args)=args{
                for (key,value) in args.iter(){
                    collect_type_constants(key,source,paths,depth+1,budget,truncated);
                    if let Some(v)=value{collect_type_constants(v,source,paths,depth+1,budget,truncated);}
                    if *budget==0{*truncated=true;break;}
                }
            }
        },
        // Strings/resources are deliberately not interpreted as type paths.
        _=>{}
    }
}

// Project only the typed leaves of the bounded literal grammar. JSON
// object keys describe association roles, not arbitrary source strings.
fn project_literal_shape(value:&mut serde_json::Value,project:&impl Fn(&str)->String){
    match value{
        serde_json::Value::String(path)=>*path=project(path),
        serde_json::Value::Array(items)=>for item in items{project_literal_shape(item,project);},
        serde_json::Value::Object(pair)=>for item in pair.values_mut(){project_literal_shape(item,project);},
        _=>{}
    }
}
pub(super) fn path_evidence(c:&Constant,project:&impl Fn(&str)->String,remaining:&mut usize)
    ->Result<Option<serde_json::Value>,String>{
    let initial=(*remaining).min(10_000);
    let mut budget=initial;
    let mut truncated=false;
    let mut paths=BTreeSet::new();
    // An empty source selects all absolute path-bearing constant nodes.
    collect_type_constants(c,"",&mut paths,0,&mut budget,&mut truncated);
    *remaining-=initial-budget;
    if truncated{return Err("Type move folded constant path scan capacity exceeded".into());}
    if paths.is_empty(){return Ok(None);}
    let paths=paths.into_iter().map(|(kind,path)|(kind,project(&path))).collect::<BTreeSet<_>>();
    let mut shape=super::resource_index::literal_path_shape(c,0,&mut 32usize);
    if let Some(value)=shape.as_mut(){project_literal_shape(value,project);}
    Ok(Some(serde_json::json!({"paths":paths,"literalShape":shape})))
}
