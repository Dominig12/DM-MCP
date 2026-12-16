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
