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
pub(super) fn project_literal_shape(value:&mut serde_json::Value,project:&impl Fn(&str)->String){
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
    let mut shape=literal_path_shape(c,0,&mut 32usize);
    if let Some(value)=shape.as_mut(){project_literal_shape(value,project);}
    Ok(Some(serde_json::json!({"paths":paths,"literalShape":shape})))
}

// Narrow shape for a pure literal list tree, retaining order,
// multiplicity and key/value roles. Reject overrides and non-path leaves.
pub(super) fn literal_path_shape(value:&Constant,depth:usize,budget:&mut usize)->Option<serde_json::Value>{
    if depth>8||*budget==0{return None;}
    *budget-=1;
    match value{
        Constant::Prefab(p) if p.vars.is_empty()=>{
            let path=p.path.to_string();
            (path.len()<=1024&&path.starts_with('/')&&path[1..].split('/').count()<=64&&
                path[1..].split('/').all(|part|!part.is_empty()&&part.len()<=128&&
                    part.bytes().enumerate().all(|(i,b)|b==b'_'||b.is_ascii_alphabetic()||(i>0&&b.is_ascii_digit())))).then(||serde_json::json!(path))
        },
        Constant::List(args)=>{
            let mut rows=Vec::new();
            for (key,value) in args.iter(){
                let key=literal_path_shape(key,depth+1,budget)?;
                if let Some(value)=value{
                    let value=literal_path_shape(value,depth+1,budget)?;
                    rows.push(serde_json::json!({"key":key,"value":value}));
                }else{rows.push(key);}
            }
            Some(serde_json::json!(rows))
        },
        _=>None,
    }
}
