// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc,preprocessor_index::PreprocessorIndex,position_index::{type_id,proc_id,declaration_id}};
use dreammaker as dm;
use dm::objtree::{ObjectTree,TypeRef};
use serde_json::{Value,json};

fn location(ctx:&dm::Context,l:dm::Location)->Value{
    if l.is_builtins()||l.file==dm::FileId::UNKNOWN{Value::Null}else{loc(ctx,l)}
}
fn proc_kind(ty:TypeRef,name:&str)->u32{
    if ty.is_root(){12}else if matches!(name,"New"|"init"|"Initialize"){9}else{6}
}
fn stub(ctx:&dm::Context,ty:TypeRef)->Value{
    json!({"name":ty.name(),"path":if ty.is_root(){"/"}else{ty.path.as_str()},"kind":5,
        "location":location(ctx,ty.location),"symbolId":type_id(&ty.path),"vars":[],"procs":[],"children":[],
        "n_vars":ty.vars.len(),"n_procs":ty.procs.len(),"n_children":ty.len_children()})
}
struct Page{
    offset:usize,limit:usize,budget:usize,total:usize,bytes:usize,items:Vec<Value>,blocked:bool,
}
impl Page{
    fn new(offset:usize,limit:usize,budget:usize)->Self{
        Self{offset,limit,budget,total:0,bytes:0,items:Vec::new(),blocked:false}
    }
    fn add(&mut self,render:impl FnOnce()->Value){
        let index=self.total;self.total+=1;
        if index<self.offset||self.items.len()>=self.limit||self.blocked{return;}
        let v=render();
        let size=v.to_string().len();
        if self.bytes+size>self.budget{self.blocked=true;return;}
        self.bytes+=size;self.items.push(v);
    }
    fn meta(&self)->Value{
        let start=self.offset.min(self.total);let end=start+self.items.len();
        json!({"total":self.total,"offset":start,"returned":self.items.len(),
            "nextOffset":if end<self.total&&end>start{Some(end)}else{None},
            "oversizedItem":end==start&&start<self.total})
    }
    fn truncated(&self)->bool{self.offset.min(self.total)>0||self.items.len()<self.total}
}
fn offset(v:&Value,key:&str)->usize{v[key].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize}
pub(super) fn type_view(ctx:&dm::Context,tree:&ObjectTree,q:&Value,limit:usize)->Result<Value,String>{
    let path=q["path"].as_str().ok_or("Missing type path")?;
    if !path.starts_with('/'){return Err("Expected absolute type path".into());}
    let ty=tree.find(if path=="/"{""}else{path}).ok_or("Unknown type")?;
    let cursors:Value=serde_json::from_str(q["name"].as_str().unwrap_or("{}")).map_err(|e|e.to_string())?;
    let mut children=Page::new(offset(&cursors,"childrenOffset"),limit,10_000);
    let mut vars=Page::new(offset(&cursors,"varsOffset"),limit,10_000);
    let mut procs=Page::new(offset(&cursors,"procsOffset"),limit,10_000);
    let mut child_types:Vec<_>=ty.children().collect();
    child_types.sort_by(|a,b|a.name().cmp(b.name()));
    for child in child_types{children.add(||stub(ctx,child));}
    let mut var_names:Vec<_>=ty.vars.keys().collect();var_names.sort_by(|a,b|a.as_str().cmp(b.as_str()));
    for name in var_names{
        let v=ty.vars.get(name.as_str()).ok_or("Variable disappeared")?;
        vars.add(||json!({"name":name.to_string(),"kind":if v.declaration.as_ref().is_some_and(|d|d.var_type.flags.is_const()){14}else{8},
            "location":location(ctx,v.value.location),"is_declaration":v.declaration.is_some(),
            "symbolId":ty.get_var_declaration(name.as_str()).and_then(|d|declaration_id("var",name.as_str(),&location(ctx,d.location)))}));
    }
    let mut proc_names:Vec<_>=ty.procs.keys().collect();proc_names.sort_by(|a,b|a.as_str().cmp(b.as_str()));
    for name in proc_names{
        let p=ty.procs.get(name.as_str()).ok_or("Procedure disappeared")?;
        for (index,value) in p.value.iter().enumerate(){
            procs.add(||json!({"name":name.to_string(),"kind":proc_kind(ty,name.as_str()),"location":location(ctx,value.location),
                "is_verb":if index==0{p.declaration.as_ref().map(|d|d.kind.is_verb())}else{None},
                "definitionIndex":index,"symbolId":proc_id(&ty.path,name.as_str(),index)}));
        }
    }
    let mut result=stub(ctx,ty);
    result["pages"]=json!({"children":children.meta(),"vars":vars.meta(),"procs":procs.meta()});
    result["truncated"]=json!(children.truncated()||vars.truncated()||procs.truncated());
    result["children"]=json!(children.items);result["vars"]=json!(vars.items);result["procs"]=json!(procs.items);
    Ok(result)
}
fn simplify(text:&str)->String{text.chars().flat_map(|c|c.to_lowercase()).filter(|c|c.is_alphanumeric()).collect()}
pub(super) fn search(ctx:&dm::Context,tree:&ObjectTree,pp:&PreprocessorIndex,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
    let raw=q["name"].as_str().unwrap_or("");
    if raw.len()>1024{return Err("Search query too long".into());}
    let (mode,term)=if let Some(v)=raw.strip_prefix('#'){("macro",v)}
        else if let Some(v)=raw.strip_prefix("var/"){("var",v)}
        else if let Some(v)=raw.strip_prefix("proc/"){("proc",v)}
        else if raw.contains('/'){("type",raw)}else{("all",raw)};
    let options:Value=serde_json::from_str(q["path"].as_str().filter(|s|!s.is_empty()).unwrap_or("{}")).map_err(|e|e.to_string())?;
    let match_mode=options["matchMode"].as_str().unwrap_or("legacy");
    let direct=options["directOnly"].as_bool().unwrap_or(false);
    let compact=options["compact"].as_bool().unwrap_or(false);
    let file=options["file"].as_str();
    if !matches!(match_mode,"legacy"|"exact"|"prefix"|"contains")||
        (direct&&(mode!="type"||match_mode!="prefix"||!term.starts_with('/'))){
        return Err("Invalid symbol search mode".into());
    }
    let root=std::env::current_dir().ok();
    let file_matches=|l:dm::Location|{
        let Some(expected)=file else{return true;};
        if l.is_builtins()||l.file==dm::FileId::UNKNOWN{return false;}
        let actual=ctx.file_path(l.file);
        let relative=root.as_ref().and_then(|r|actual.strip_prefix(r).ok()).unwrap_or(&*actual);
        let actual=relative.to_string_lossy().replace('\\',"/");
        if cfg!(windows){actual.eq_ignore_ascii_case(expected)}else{actual==expected}
    };
    let project=|mut row:Value|{
        if compact{
            let point=row["location"].clone();
            let obj=row.as_object_mut().expect("symbol row");
            obj.remove("kind");
            obj.remove("location");
            if obj.get("symbolType").and_then(Value::as_str)==Some("type"){obj.remove("containerName");}
            obj.insert("file".into(),point["file"].clone());
            obj.insert("line".into(),point["line"].clone());
            obj.insert("column".into(),point["column"].clone());
        }
        row
    };
    let needle=simplify(term);let path_query=term.to_lowercase();
    let mut page=Page::new(offset,limit,40_000);
    if !needle.is_empty(){
        let matches=|v:&str|match match_mode{
            "exact"=>v==term,"prefix"=>v.starts_with(term),"contains"=>v.contains(term),
            _=>simplify(v).starts_with(&needle)
        };
        let path_matches=|v:&str|{
            let base=term.trim_end_matches('/');
            let tail=v.strip_prefix(base).and_then(|s|s.strip_prefix('/'));
            match match_mode{
                "exact"=>v==term,
                "prefix" if direct=>tail.is_some_and(|s|!s.is_empty()&&!s.contains('/')),
                "prefix"=>v==base||tail.is_some(),
                "contains"=>v.contains(term),
                _=>v.to_lowercase().contains(&path_query),
            }
        };
        if matches!(mode,"all"|"macro"){
            pp.visit_macro_symbols(|name,l|{
                if matches(name)&&file_matches(l){page.add(||project(json!({"name":name,"kind":14,"location":location(ctx,l),"symbolType":"macro","symbolId":declaration_id("macro",name,&location(ctx,l))})));}
            });
        }
        if mode!="macro"{
            let mut types:Vec<_>=tree.iter_types().collect();
            types.sort_by(|a,b|a.path.cmp(&b.path));
            for ty in types{
                if !ty.is_root()&&file_matches(ty.location)&&((mode=="all"&&matches(ty.name()))||(mode=="type"&&path_matches(&ty.path))){
                    page.add(||project(json!({"name":ty.name(),"kind":5,"path":ty.path,"containerName":ty.parent_path_str(),
                        "location":location(ctx,ty.location),"symbolType":"type","symbolId":type_id(&ty.path)})));
                }
                if matches!(mode,"all"|"var"){
                    let mut names:Vec<_>=ty.vars.keys().collect();names.sort_by(|a,b|a.as_str().cmp(b.as_str()));
                    for name in names{
                        if let Some(decl)=ty.vars.get(name.as_str()).and_then(|v|v.declaration.as_ref()){
                            if matches(name.as_str())&&file_matches(decl.location){page.add(||project(json!({"name":name.to_string(),"kind":8,"containerName":ty.path,
                                "location":location(ctx,decl.location),"symbolType":"var","symbolId":declaration_id("var",name.as_str(),&location(ctx,decl.location))})));}
                        }
                    }
                }
                if matches!(mode,"all"|"proc"){
                    let mut names:Vec<_>=ty.procs.keys().collect();names.sort_by(|a,b|a.as_str().cmp(b.as_str()));
                    for name in names{
                        if !matches(name.as_str()){continue;}
                        if let Some(proc)=ty.procs.get(name.as_str()){
                            // Overrides have no declaration of their own. Each owned
                            // definition still has a distinct source location and ID.
                            for (index,value) in proc.value.iter().enumerate(){
                                if file_matches(value.location){page.add(||project(json!({"name":name.to_string(),"kind":proc_kind(ty,name.as_str()),
                                    "containerName":ty.path,"location":location(ctx,value.location),"symbolType":"proc","definitionIndex":index,"symbolId":proc_id(&ty.path,name.as_str(),index)})));}
                            }
                        }
                    }
                }
            }
        }
    }
    let mut result=page.meta();
    result["items"]=json!(page.items);
    result["matchMode"]=json!(match_mode);
    result["directOnly"]=json!(direct);
    result["compact"]=json!(compact);
    result["fileFilter"]=json!(file);
    result["coverage"]=json!("Type path prefix/directOnly use lexical slash segments, not semantic inheritance. Procedures include each owned definition and override, without duplicating inherited-only members. File filter uses procedure-definition locations and retained variable-declaration/type anchors; reopened type locations may differ.");
    Ok(result)
}
