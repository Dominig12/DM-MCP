// SPDX-License-Identifier: GPL-3.0-or-later
use super::loc;
use dreammaker as dm;
use dm::objtree::ObjectTree;
use serde_json::{Value,json};
use std::collections::{BTreeMap,HashMap};
use std::path::Path;

pub(super) struct Diagnostics {
    parser_count: usize,
    fatal: bool,
    checker_elapsed: Option<u64>,
    checker_runs: u32,
}
fn normalized(path:&Path)->String {
    let path=if path.is_absolute(){path.to_path_buf()}else{std::env::current_dir().unwrap_or_default().join(path)};
    let path=path.canonicalize().unwrap_or(path);
    let s=path.to_string_lossy().replace('\\',"/");
    if cfg!(windows){s.trim_start_matches("//?/").to_ascii_lowercase()}else{s}
}
fn bounded(s:&str,limit:usize)->String {s.chars().take(limit).collect()}
fn render(ctx:&dm::Context,e:&dm::DMError,stage:&str)->Value{
    let message=bounded(e.description(),4000);
    let notes:Vec<_>=e.notes().iter().take(20).map(|note|json!({
        "location":loc(ctx,note.location()),"message":bounded(note.description(),1000),
        "messageTruncated":note.description().chars().count()>1000
    })).collect();
    json!({"severity":e.severity().to_string(),"code":e.errortype(),"component":e.component().name(),
        "stage":stage,"location":loc(ctx,e.location()),"message":message,
        "messageTruncated":e.description().chars().count()>4000,"notes":notes,
        "notesTotal":e.notes().len(),"notesTruncated":e.notes().len()>20})
}
impl Diagnostics{
    pub(super) fn new(ctx:&dm::Context,fatal:bool)->Self{
        Self{parser_count:ctx.errors().len(),fatal,checker_elapsed:None,checker_runs:0}
    }
    pub(super) fn query(&mut self,ctx:&dm::Context,tree:&ObjectTree,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let mode=q["name"].as_str().unwrap_or("parse");
        if !matches!(mode,"parse"|"check"){return Err("Mode must be parse or check".into());}
        let severity=q["severity"].as_str().unwrap_or("all");
        if !matches!(severity,"all"|"error"|"warning"|"info"|"hint"){return Err("Unknown diagnostic severity".into());}
        let code=q["code"].as_str().unwrap_or("");
        let file=q["path"].as_str().unwrap_or("");
        let file_key=if file.is_empty(){None}else{Some(normalized(Path::new(file)))};
        if mode=="check" && !self.fatal && self.checker_elapsed.is_none(){
            let start=std::time::Instant::now();
            dreamchecker::run(ctx,tree);
            self.checker_elapsed=Some(start.elapsed().as_millis().min(u64::MAX as u128) as u64);
            self.checker_runs+=1;
        }
        let errors=ctx.errors();
        let count=if mode=="parse"{self.parser_count.min(errors.len())}else{errors.len()};
        let mut totals=BTreeMap::from([("error",0usize),("warning",0),("info",0),("hint",0)]);
        let mut keys=HashMap::new();
        let mut matches=Vec::new();
        for (i,e) in errors[..count].iter().enumerate(){
            let sev=match e.severity(){dm::Severity::Error=>"error",dm::Severity::Warning=>"warning",dm::Severity::Info=>"info",dm::Severity::Hint=>"hint"};
            *totals.get_mut(sev).unwrap()+=1;
            if severity!="all" && severity!=sev{continue;}
            if !code.is_empty() && e.errortype()!=Some(code){continue;}
            if let Some(key)=&file_key{
                let id=e.location().file;
                if id==dm::FileId::UNKNOWN || id==dm::FileId::BUILTINS{continue;}
                let actual=keys.entry(id).or_insert_with(||normalized(&ctx.file_path(id)));
                if actual!=key{continue;}
            }
            matches.push((i,e));
        }
        matches.sort_by_key(|(i,e)|(e.location(),e.severity(),*i));
        let total=matches.len();
        let start=offset.min(total);
        let mut bytes=0;
        let items:Vec<_>=matches.into_iter().skip(start).take(limit).map(|(i,e)|render(ctx,e,if i<self.parser_count{"parser"}else{"dreamchecker"}))
            .take_while(|v|{bytes+=v.to_string().len();bytes<=100_000}).collect();
        let end=start+items.len();
        Ok(json!({"mode":mode,"fatalParse":self.fatal,"checkerRan":self.checker_elapsed.is_some(),
            "checkerSkipped":mode=="check" && self.fatal,"checkerRuns":self.checker_runs,
            "checkerElapsedMs":self.checker_elapsed,"summary":totals,"totalDiagnostics":count,
            "file":file,"severity":severity,"code":code,
            "diagnostics":{"total":total,"offset":start,"nextOffset":if end<total && end>start{Some(end)}else{None},
                "oversizedItem":end==start && start<total,"items":items}}))
    }
}
