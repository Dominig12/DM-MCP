// SPDX-License-Identifier: GPL-3.0-or-later
use super::loc;
use dreammaker as dm;
use dm::annotation::{Annotation,AnnotationTree};
use dm::preprocessor::DefineHistory;
use dm::lexer::{Token,Punctuation};
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet,HashMap,VecDeque};
use std::path::{Path,PathBuf};

struct Definition {
    location: dm::Location,
    end: dm::Location,
    parameters: Vec<String>,
    variadic: bool,
    text: String,
    truncated: bool,
    replacement_tokens: usize,
    parameter_usage: Option<Vec<ParameterUsage>>,
}
#[derive(Default)]
struct ParameterUsage {
    identifier_occurrences: usize,
    stringify_adjacent: usize,
    paste_adjacent: usize,
}
struct ReplacementWitness {
    location: dm::Location,
    token_occurrences: usize,
}
struct Use {
    location: dm::Location,
    definition: dm::Location,
}
struct Include {
    location: dm::Location,
    target: PathBuf,
    from_key: String,
    target_key: String,
}
#[derive(Default)]
pub(super) struct PreprocessorIndex {
    macros: BTreeMap<String,Vec<Definition>>,
    uses: BTreeMap<String,Vec<Use>>,
    includes: Vec<Include>,
    use_count: usize,
    definition_count: usize,
    replacement_edges: BTreeMap<String,BTreeSet<String>>,
    replacement_reverse: BTreeMap<String,BTreeSet<String>>,
    replacement_witnesses: BTreeMap<String,BTreeMap<String,ReplacementWitness>>,
    replacement_edge_count: usize,
    replacement_scan_limited: bool,
    replacement_skipped_definitions: usize,
}
pub(super) fn path_key(path:&Path)->String {
    // All paths originate in the parser or are used solely as query filters.
    // Normalize relative paths against the worker's fixed working directory.
    let path=if path.is_absolute(){path.to_path_buf()}else{std::env::current_dir().unwrap_or_default().join(path)};
    let canonical=path.canonicalize().unwrap_or(path);
    let mut key=canonical.to_string_lossy().replace('\\',"/");
    if cfg!(windows) {key=key.trim_start_matches("//?/").to_ascii_lowercase();}
    key
}
fn edge_path_id<'a>(path: &'a str, ids: &mut HashMap<&'a str, usize>, paths: &mut Vec<&'a str>) -> usize {
    *ids.entry(path).or_insert_with(|| {
        let id = paths.len();
        paths.push(path);
        id
    })
}
fn bounded_page<I,F>(items:I,total:usize,offset:usize,limit:usize,mut render:F)->Value
where I:IntoIterator, F:FnMut(I::Item)->Value {
    let start=offset.min(total);
    let mut bytes=0;
    let items:Vec<_>=items.into_iter().skip(start).take(limit).map(&mut render)
        .take_while(|v|{bytes+=v.to_string().len();bytes<=100_000}).collect();
    let end=start+items.len();
    json!({"total":total,"offset":start,"nextOffset":if end<total && end>start{Some(end)}else{None},
        "oversizedItem":end==start && start<total,"items":items})
}
impl PreprocessorIndex {
    pub(super) fn build(ctx:&dm::Context,history:&DefineHistory,annotations:AnnotationTree)->Self{
        let mut result=Self::default();
        for (span,(name,define)) in history.iter(){
            let full=define.display_with_name(name).to_string();
            let truncated=full.chars().count()>8000;
            let text=if truncated{full.chars().take(8000).collect()}else{full};
            // Count tokens in the original definition, not emitted expansion
            // tokens. Bound work for unusually large substitutions/arity.
            let parameter_usage=if define.params.len()<=32&&define.subst.len()<=4096{
                let mut usage:Vec<ParameterUsage>=(0..define.params.len()).map(|_|ParameterUsage::default()).collect();
                for (i,token) in define.subst.iter().enumerate(){
                    if let Token::Ident(ident,_)=token{
                        if let Some(index)=define.params.iter().position(|p|p==ident){
                            let row=&mut usage[index];
                            row.identifier_occurrences+=1;
                            let previous=i.checked_sub(1).and_then(|j|define.subst.get(j));
                            let next=define.subst.get(i+1);
                            if matches!(previous,Some(Token::Punct(Punctuation::Hash))){row.stringify_adjacent+=1;}
                            if matches!(previous,Some(Token::Punct(Punctuation::TokenPaste)))||
                                matches!(next,Some(Token::Punct(Punctuation::TokenPaste))){row.paste_adjacent+=1;}
                        }
                    }
                }
                Some(usage)
            }else{None};
            result.macros.entry(name.to_string()).or_default().push(Definition{
                location:define.location,end:span.end,
                parameters:define.params.iter().map(|p|p.to_string()).collect(),
                variadic:define.variadic,text,truncated,
                replacement_tokens:define.subst.len(),parameter_usage,
            });
            result.definition_count+=1;
        }
        let mut file_keys=BTreeMap::new();
        for (span,annotation) in annotations.iter(){
            match annotation {
                Annotation::MacroUse{name,definition_location,..}=>{
                    result.uses.entry(name.clone()).or_default().push(Use{
                        location:span.start,definition:*definition_location
                    });
                    result.use_count+=1;
                }
                Annotation::Include(target)=>{
                    let from_key=file_keys.entry(span.start.file).or_insert_with(||path_key(&ctx.file_path(span.start.file))).clone();
                    result.includes.push(Include{location:span.start,target:target.clone(),
                        from_key,target_key:path_key(target)});
                }
                _=>{}
            }
        }
        // Name-level candidate graph only: replacement identifiers can
        // bind to different historical definitions at expansion time.
        // Parameter tokens and stringification/paste operands are excluded.
        let mut scanned_tokens=0usize;
        for (_, (name,define)) in history.iter(){
            if define.subst.len()>4096||define.params.len()>32{
                result.replacement_scan_limited=true;
                result.replacement_skipped_definitions+=1;
                continue;
            }
            if scanned_tokens.saturating_add(define.subst.len())>2_000_000{
                result.replacement_scan_limited=true;
                result.replacement_skipped_definitions+=1;
                continue;
            }
            scanned_tokens+=define.subst.len();
            for (i,token) in define.subst.iter().enumerate(){
                let Token::Ident(ident,_)=token else{continue;};
                if define.params.iter().any(|p|p==ident)||!result.macros.contains_key(ident.as_str()){continue;}
                let previous=i.checked_sub(1).and_then(|j|define.subst.get(j));
                let next=define.subst.get(i+1);
                if matches!(previous,Some(Token::Punct(Punctuation::Hash|Punctuation::TokenPaste)))||
                    matches!(next,Some(Token::Punct(Punctuation::TokenPaste))){continue;}
                if let Some(w)=result.replacement_witnesses.get_mut(name.as_str()).and_then(|edges|edges.get_mut(ident.as_str())){
                    w.location=w.location.min(define.location);
                    w.token_occurrences+=1;
                    continue;
                }
                if result.replacement_edge_count>=100_000{
                    result.replacement_scan_limited=true;
                    break;
                }
                result.replacement_edges.entry(name.to_string()).or_default().insert(ident.to_string());
                result.replacement_reverse.entry(ident.to_string()).or_default().insert(name.to_string());
                result.replacement_witnesses.entry(name.to_string()).or_default().insert(ident.to_string(),ReplacementWitness{
                    location:define.location,token_occurrences:1
                });
                result.replacement_edge_count+=1;
            }
        }
        for defs in result.macros.values_mut(){defs.sort_by_key(|d|(d.location,d.end));}
        for uses in result.uses.values_mut(){uses.sort_by_key(|u|(u.location,u.definition));}
        result.includes.sort_by(|a,b|(a.location,&a.target).cmp(&(b.location,&b.target)));
        result
    }
    // A branch annotation carries the actual definition Location. Existing
    // file IDs are preserved by the cloned branch context. Never fall back
    // to the latest spelling when the exact historical identity is absent.
    pub(super) fn argument_parameter_evidence(&self,name:&str,location:dm::Location,
        argument_index:usize,argument_count:usize,slot_grammar_matches:bool)->Value{
        let Some(defs)=self.macros.get(name) else{return json!({"status":"definition_unavailable"});};
        let first=defs.partition_point(|d|d.location<location);
        let Some(d)=defs.get(first).filter(|d|d.location==location) else{
            return json!({"status":"definition_unavailable"});
        };
        if defs.get(first+1).is_some_and(|other|other.location==location){
            return json!({"status":"ambiguous_definition"});
        }
        let count=d.parameters.len();
        if count==0{return json!({"status":"object_like_definition","parameterCount":0});}
        if !slot_grammar_matches{return json!({"status":"unsupported_slot_grammar","parameterCount":count,"variadic":d.variadic});}
        let arity_matches=if d.variadic{argument_count>=count-1}else{argument_count==count};
        if !arity_matches||argument_index>=argument_count{
            return json!({"status":"argument_count_mismatch","parameterCount":count,"variadic":d.variadic});
        }
        let index=if d.variadic{argument_index.min(count-1)}else{argument_index};
        let usage=d.parameter_usage.as_ref().and_then(|v|v.get(index)).map(|u|json!({
            "identifierOccurrences":u.identifier_occurrences,"stringifyAdjacent":u.stringify_adjacent,
            "tokenPasteAdjacent":u.paste_adjacent}));
        json!({"status":"historical_parameter_candidate","parameterIndex":index,
            "parameterName":d.parameters[index],"parameterCount":count,"variadic":d.variadic,
            "variadicSlot":d.variadic&&index==count-1,"replacementTokenCount":d.replacement_tokens,
            "replacementUsage":usage,"usageScanLimited":d.parameter_usage.is_none(),
            "expansionVerified":false})
    }
    pub(super) fn references_to_macro(&self,ctx:&dm::Context,target:&Value,offset:usize,limit:usize)->Value{
        let name=target["name"].as_str().unwrap_or("");
        let definition=&target["location"];
        let uses=self.uses.get(name).map(Vec::as_slice).unwrap_or(&[]);
        // Historical definition identity, not merely same macro spelling.
        let matches:Vec<_>=uses.iter().filter(|u|!definition.is_null()&&loc(ctx,u.definition)==*definition).collect();
        bounded_page(matches.iter().copied(),matches.len(),offset,limit,|u|json!({
            "location":loc(ctx,u.location),"definition":loc(ctx,u.definition),"kind":"macro_use","resolution":"preprocessor_definition"
        }))
    }
    pub(super) fn visit_macro_symbols(&self,mut visit:impl FnMut(&str,dm::Location)){
        for (name,defs) in &self.macros{for d in defs{visit(name,d.location);}}
    }
    fn macro_witnesses(&self,ctx:&dm::Context,path:&[String],direction:&str)->Vec<Value>{
        path.windows(2).filter_map(|pair|{
            let (from,to)=if direction=="incoming"{(&pair[1],&pair[0])}else{(&pair[0],&pair[1])};
            let evidence=self.replacement_witnesses.get(from)?.get(to)?;
            Some(json!({"from":from,"to":to,"sourceDefinitionSample":loc(ctx,evidence.location),
                "historicalTokenOccurrences":evidence.token_occurrences,"targetDefinitionResolved":false}))
        }).collect()
    }
    // Historical edit-impact evidence is deliberately separate from the
    // resolved definition/use edges. Missing edges must never permit reuse.
    // Optional bounded projection for diagnostic snapshots only.
    fn replacement_snapshot(&self,ctx:&dm::Context)->Value{
        let mut bytes=0usize;
        let mut limited=self.replacement_scan_limited;
        let mut file_keys=BTreeMap::new();
        let mut definitions=BTreeSet::<(String,String)>::new();
        let mut uses=BTreeMap::<(String,String),usize>::new();
        let mut edges=Vec::new();
        let mut inspected=0usize;
        'definitions: for (name,defs) in &self.macros{
            for d in defs{
                if inspected>=100_000{limited=true;break 'definitions;}
                inspected+=1;
                if d.location.file==dm::FileId::UNKNOWN||d.location.is_builtins(){continue;}
                let file=file_keys.entry(d.location.file).or_insert_with(||path_key(&ctx.file_path(d.location.file)));
                let key=(name.clone(),file.clone());
                if definitions.contains(&key){continue;}
                let cost=json!([name,file]).to_string().len()+1;
                if bytes+cost>768*1024{limited=true;break 'definitions;}
                bytes+=cost;definitions.insert(key);
            }
        }
        let mut use_bytes=0usize;
        let mut inspected_uses=0usize;
        'uses: for (name,rows) in &self.uses{
            for u in rows{
                if inspected_uses>=100_000{limited=true;break 'uses;}
                inspected_uses+=1;
                if u.location.file==dm::FileId::UNKNOWN||u.location.is_builtins(){limited=true;continue;}
                let file=file_keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file)));
                let key=(name.clone(),file.clone());
                if let Some(count)=uses.get_mut(&key){*count+=1;continue;}
                let cost=json!([name,file,100000]).to_string().len()+1;
                if use_bytes+cost>768*1024{limited=true;break 'uses;}
                use_bytes+=cost;uses.insert(key,1);
            }
        }
        let mut edge_bytes=0usize;
        'edges: for (from,targets) in &self.replacement_edges{
            for to in targets{
                let row=json!([from,to]);
                let cost=row.to_string().len()+1;
                if edge_bytes+cost>512*1024{limited=true;break 'edges;}
                edge_bytes+=cost;edges.push(row);
            }
        }
        json!({"version":1,"scanLimited":limited,"complete":false,
            "definitions":definitions,"uses":uses.into_iter().map(|((name,file),sites)|json!([name,file,sites])).collect::<Vec<_>>(),
            "edges":edges})
    }

    fn replacement_edit_impact(&self,ctx:&dm::Context,roots:&BTreeSet<String>,offset:usize,limit:usize)->Value{
        let mut file_keys=BTreeMap::new();
        let mut seeds=BTreeSet::<String>::new();
        let mut inspected_definitions=0usize;
        let mut definition_scan_limited=false;
        'definitions: for (name,defs) in &self.macros{
            for d in defs{
                if inspected_definitions>=100_000{definition_scan_limited=true;break 'definitions;}
                inspected_definitions+=1;
                if d.location.file==dm::FileId::UNKNOWN||d.location.is_builtins(){continue;}
                let file=file_keys.entry(d.location.file).or_insert_with(||path_key(&ctx.file_path(d.location.file)));
                if roots.contains(file.as_str()){
                    if seeds.len()>=2_000&&!seeds.contains(name){definition_scan_limited=true;break 'definitions;}
                    seeds.insert(name.clone());
                }
            }
        }
        let mut seen=seeds.clone();
        let mut queue=VecDeque::from_iter(seeds.iter().map(|name|vec![name.clone()]));
        let mut reached=BTreeMap::<String,Vec<String>>::new();
        let mut examined_edges=0usize;
        let mut walk_limited=false;
        let mut depth_boundary=false;
        'walk: while let Some(witness)=queue.pop_front(){
            let Some(name)=witness.last() else{continue;};
            let Some(next)=self.replacement_reverse.get(name) else{continue;};
            for target in next{
                if examined_edges>=20_000{walk_limited=true;break 'walk;}
                examined_edges+=1;
                if seen.contains(target){continue;}
                if witness.len()>16{depth_boundary=true;continue;}
                if seen.len()>=2_000{walk_limited=true;break 'walk;}
                seen.insert(target.clone());
                let mut path=witness.clone();path.push(target.clone());
                reached.insert(target.clone(),path.clone());
                queue.push_back(path);
            }
        }
        // Keep a deterministic shortest name-level witness per file and
        // count only observed annotations of non-seed dependent names.
        let mut files=BTreeMap::<String,(usize,Vec<String>)>::new();
        let mut examined_uses=0usize;
        let mut unknown_uses=0usize;
        let mut use_scan_limited=false;
        'uses: for (name,witness) in &reached{
            if let Some(uses)=self.uses.get(name){
                for u in uses{
                    if examined_uses>=100_000{use_scan_limited=true;break 'uses;}
                    examined_uses+=1;
                    if u.location.file==dm::FileId::UNKNOWN||u.location.is_builtins(){unknown_uses+=1;continue;}
                    let file=file_keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file)));
                    if !files.contains_key(file.as_str())&&files.len()>=2_000{use_scan_limited=true;break 'uses;}
                    let row=files.entry(file.clone()).or_insert_with(||(0,witness.clone()));
                    row.0+=1;
                    if (witness.len(),witness)<(row.1.len(),&row.1){row.1=witness.clone();}
                }
            }
        }
        json!({"rootMacroNames":seeds.len(),"candidateDependentNames":reached.len(),
            "inspectedDefinitions":inspected_definitions,"examinedEdges":examined_edges,
            "examinedUseAnnotations":examined_uses,"unknownUseLocations":unknown_uses,
            "graphScanLimited":self.replacement_scan_limited,"definitionScanLimited":definition_scan_limited,
            "walkLimited":walk_limited,"depthBoundary":depth_boundary,"useScanLimited":use_scan_limited,
            "complete":false,"expansionVerified":false,"semanticReuseAllowed":false,
            "files":bounded_page(files.iter(),files.len(),offset,limit,|(file,(count,witness))|json!({
                "file":file,"candidateUseAnnotations":count,"witness":witness,
                "witnessEdges":self.macro_witnesses(ctx,witness,"incoming"),"changedFile":roots.contains(file)})),
            "coverage":"Pre-edit candidate reverse graph seeded by historical definitions in changed files. Non-seed dependent name uses only; historical union can overapproximate, and new definitions, generated tokens and nested expansions are not resolved."})
    }

    fn macro_use_impact(&self,ctx:&dm::Context,name:&str,rows:&[(String,Vec<String>)],offset:usize,limit:usize)->Value{
        // Observed use locations, not proof of transitive expansion. Include
        // all historical definitions of each candidate name, not just latest.
        let mut files=BTreeMap::<String,(usize,usize,BTreeSet<String>)>::new();
        let mut file_keys=BTreeMap::new();
        let mut examined=0usize;
        let mut unknown=0usize;
        let mut limited=false;
        'scan: for candidate in std::iter::once(name).chain(rows.iter().map(|(n,_)|n.as_str())){
            if let Some(uses)=self.uses.get(candidate){
                for u in uses{
                    if examined>=100_000{limited=true;break 'scan;}
                    examined+=1;
                    if u.location.file==dm::FileId::UNKNOWN||u.location.is_builtins(){unknown+=1;continue;}
                    let file=file_keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file)));
                    if !files.contains_key(file.as_str())&&files.len()>=2_000{limited=true;break 'scan;}
                    let row=files.entry(file.clone()).or_default();
                    if candidate==name{row.0+=1;}else{row.1+=1;}
                    row.2.insert(candidate.to_owned());
                }
            }
        }
        let total=files.len();
        json!({"examinedUseAnnotations":examined,"unknownUseLocations":unknown,"scanLimited":limited,
            "complete":false,"files":bounded_page(files.iter(),total,offset,limit,|(file,(direct,candidate,names))|json!({
                "file":file,"rootNameUseAnnotations":direct,"candidateDependentUseAnnotations":candidate,
                "macroNameCount":names.len(),"macroNameSample":names.iter().take(16).collect::<Vec<_>>(),
                "macroNameSampleLimited":names.len()>16})),
            "coverage":"Observed use annotations grouped by file for the root name and reached candidate dependent names. Counts are annotations, not unique locations or verified affected expansions."})
    }
    fn macro_dependencies(&self,ctx:&dm::Context,name:&str,direction:&str,depth:usize,offset:usize,limit:usize,include_use_files:bool)->Result<Value,String>{
        if !self.macros.contains_key(name){return Err("Unknown historical macro name".into());}
        let adjacency=match direction{
            "outgoing"=>&self.replacement_edges,
            "incoming"=>&self.replacement_reverse,
            _=>return Err("Direction must be outgoing or incoming".into()),
        };
        let mut seen=BTreeSet::from([name.to_owned()]);
        let mut queue=VecDeque::from([vec![name.to_owned()]]);
        let mut rows=Vec::new();
        let mut cycle:Option<Vec<String>>=None;
        let mut examined=0usize;
        let mut limited=false;
        let mut depth_boundary=false;
        'walk: while let Some(witness)=queue.pop_front(){
            let Some(last)=witness.last() else{continue;};
            let Some(next)=adjacency.get(last) else{continue;};
            for target in next{
                if examined>=20_000||rows.len()>=2_000{limited=true;break 'walk;}
                examined+=1;
                if witness.len()>depth{
                    if !seen.contains(target)||target==name{depth_boundary=true;}
                    continue;
                }
                if target==name{
                    if cycle.is_none(){let mut path=witness.clone();path.push(target.clone());cycle=Some(path);}
                    continue;
                }
                if !seen.insert(target.clone()){continue;}
                let mut path=witness.clone();path.push(target.clone());
                rows.push((target.clone(),path.clone()));
                queue.push_back(path);
            }
        }
        let total=rows.len();
        let use_impact=if include_use_files&&direction=="incoming"{Some(self.macro_use_impact(ctx,name,&rows,offset,limit))}else{None};
        let cycle_edges=cycle.as_ref().map(|path|self.macro_witnesses(ctx,path,direction));
        Ok(json!({"name":name,"direction":direction,"maxDepth":depth,"examinedEdges":examined,
            "graphEdgeCount":self.replacement_edge_count,"graphScanLimited":self.replacement_scan_limited,
            "skippedDefinitions":self.replacement_skipped_definitions,"walkLimited":limited,"depthBoundary":depth_boundary,
            "rootCycleWitness":cycle,"rootCycleEdges":cycle_edges,"useFileImpact":use_impact,"complete":false,"expansionVerified":false,
            "dependencies":bounded_page(rows.iter(),total,offset,limit,|(target,path)|json!({
                "name":target,"distance":path.len()-1,"witness":path,"witnessEdges":self.macro_witnesses(ctx,path,direction),
                "historicalDefinitionCount":self.macros.get(target).map_or(0,Vec::len)})),
            "coverage":"Candidate name graph of plain replacement identifiers across historical definitions. Not resolved expansion edges; parameters, paste/stringification operands, generated tokens and inactive definitions are excluded. Incoming witnesses follow reverse edges. A root cycle is only a lexical candidate, not a runtime expansion cycle."}))
    }

    pub(super) fn query(&self,ctx:&dm::Context,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        let method=q["method"].as_str().ok_or("Missing preprocessor method")?;
        let name=q["name"].as_str().unwrap_or("");
        let file=q["path"].as_str().unwrap_or("");
        let coverage="Active environment preprocessor annotations; inactive conditional branches and nested macro expansions are not indexed. Include paths are resolved directives, not proof of successful compilation.";
        if method=="pp_macro_dependencies"{
            return self.macro_dependencies(ctx,name,file,q["depth"].as_u64().unwrap_or(3).clamp(1,16) as usize,offset,limit,q["direct"].as_bool().unwrap_or(false));
        }
        let mut result=match method{
            "pp_info"=>json!({
                "macroNames":self.macros.len(),"definitions":self.definition_count,
                "macroUseSites":self.use_count,"includeSites":self.includes.len(),
            }),
            "pp_search"=>{
                let filter=name.to_lowercase();
                let names:BTreeSet<_>=self.macros.keys().chain(self.uses.keys()).filter(|n|n.to_lowercase().contains(&filter)).collect();
                json!({"query":name,"macros":bounded_page(names.iter().copied(),names.len(),offset,limit,|n|{
                    json!({"name":n,"definitionCount":self.macros.get(n).map_or(0,Vec::len),"useCount":self.uses.get(n).map_or(0,Vec::len)})
                })})
            }
            "pp_macro"=>{
                if name.is_empty(){return Err("Macro name required".into());}
                let defs=self.macros.get(name).map(Vec::as_slice).unwrap_or(&[]);
                json!({"name":name,"definitions":bounded_page(defs,defs.len(),offset,limit,|d|json!({
                    "location":loc(ctx,d.location),"symbolId":super::position_index::declaration_id("macro",name,&loc(ctx,d.location)),
                    "historyEnd":if d.end.file==dm::FileId::UNKNOWN{None}else{Some(loc(ctx,d.end))},
                    "parameters":d.parameters,"variadic":d.variadic,"text":d.text,"textTruncated":d.truncated,
                    "replacementTokenCount":d.replacement_tokens,"parameterUsageScanLimited":d.parameter_usage.is_none(),
                    "parameterUsage":d.parameter_usage.as_ref().map(|usage|usage.iter().enumerate().map(|(index,u)|json!({
                        "parameterIndex":index,"parameterName":d.parameters[index],"identifierOccurrences":u.identifier_occurrences,
                        "stringifyAdjacent":u.stringify_adjacent,"tokenPasteAdjacent":u.paste_adjacent
                    })).collect::<Vec<_>>())
                })),"useCount":self.uses.get(name).map_or(0,Vec::len),
                "historyNote":"Definitions are historical intervals, not a claim that every definition is active at a given source position."})
            }
            "pp_uses"=>{
                if name.is_empty(){return Err("Macro name required".into());}
                let uses=self.uses.get(name).map(Vec::as_slice).unwrap_or(&[]);
                // Avoid a filesystem lookup for each site: cache per file ID.
                let key=if file.is_empty(){None}else{Some(path_key(Path::new(file)))};
                let mut keys=BTreeMap::new();
                let matches:Vec<_>=uses.iter().filter(|u|key.as_ref().is_none_or(|k|{
                    keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file)))==k
                })).collect();
                json!({"name":name,"file":file,"uses":bounded_page(matches.iter().copied(),matches.len(),offset,limit,|u|json!({
                    "location":loc(ctx,u.location),"definition":loc(ctx,u.definition),
                    "definitionSymbolId":super::position_index::declaration_id("macro",name,&loc(ctx,u.definition))
                }))})
            }
            "pp_membership"=>{
                let files:Vec<String>=serde_json::from_str(name).map_err(|e|e.to_string())?;
                if files.len()>100{return Err("File batch limit is 100".into());}
                let included:BTreeSet<_>=self.includes.iter().flat_map(|i|[i.from_key.as_str(),i.target_key.as_str()]).collect();
                json!({"files":files.iter().map(|f|json!({"file":f,"observedInIncludes":included.contains(path_key(Path::new(f)).as_str())})).collect::<Vec<_>>()})
            }
            "pp_snapshot_edges"=>{
                let mut includes=BTreeMap::<(&str,&str),usize>::new();
                for i in &self.includes{
                    *includes.entry((&i.from_key,&i.target_key)).or_default()+=1;
                    if includes.len()>100_000{return Err("Snapshot include edge limit exceeded".into());}
                }
                let mut file_keys=BTreeMap::new();let mut macros=BTreeMap::<(String,String),usize>::new();let mut unknown=0usize;
                for uses in self.uses.values(){
                    for u in uses{
                        if u.definition.file==dm::FileId::UNKNOWN||u.location.file==dm::FileId::UNKNOWN{unknown+=1;continue;}
                        let from=file_keys.entry(u.definition.file).or_insert_with(||path_key(&ctx.file_path(u.definition.file))).clone();
                        let to=file_keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file))).clone();
                        *macros.entry((from,to)).or_default()+=1;
                        if macros.len()>100_000{return Err("Snapshot macro edge limit exceeded".into());}
                    }
                }
                let mut result=if q["compact"].as_bool()==Some(true){
                    // Intern paths across both edge lists. BlueMoon can
                    // repeat the same absolute path tens of thousands of times.
                    let mut paths=Vec::new();
                    let mut ids=HashMap::new();
                    let mut packed=|from,to,sites|[
                        edge_path_id(from,&mut ids,&mut paths),edge_path_id(to,&mut ids,&mut paths),sites
                    ];
                    let include_rows=includes.iter().map(|(&(from,to),&sites)|packed(from,to,sites)).collect::<Vec<_>>();
                    let macro_rows=macros.iter().map(|((from,to),&sites)|packed(from,to,sites)).collect::<Vec<_>>();
                    json!({"dependencyPaths":paths,"includes":include_rows,"macroUses":macro_rows,"unknownMacroLocations":unknown})
                }else{
                    json!({"includes":includes.into_iter().map(|((from,to),sites)|json!({"from":from,"to":to,"sites":sites})).collect::<Vec<_>>(),
                        "macroUses":macros.into_iter().map(|((from,to),sites)|json!({"from":from,"to":to,"sites":sites})).collect::<Vec<_>>(),
                        "unknownMacroLocations":unknown})
                };
                if q["replacementCandidates"].as_bool()==Some(true){
                    result["replacementCandidates"]=self.replacement_snapshot(ctx);
                    if result.to_string().len()>8*1024*1024{
                        result["replacementCandidates"]=json!({"version":1,"scanLimited":true,"complete":false,"definitions":[],"uses":[],"edges":[]});
                    }
                }
                if result.to_string().len()>8*1024*1024{return Err("Snapshot dependency export exceeds 8 MiB".into());}
                result
            }
            "pp_edit_impact"=>{
                let paths:Vec<String>=serde_json::from_str(name).map_err(|e|e.to_string())?;
                if paths.len()>100{return Err("At most 100 changed paths".into());}
                let roots:BTreeSet<String>=paths.iter().map(|p|path_key(Path::new(p))).collect();
                let mut adjacency=BTreeMap::<&str,BTreeSet<&str>>::new();
                for i in &self.includes{adjacency.entry(&i.target_key).or_default().insert(&i.from_key);}
                let mut seen:BTreeSet<String>=roots.clone();
                let mut queue:VecDeque<(String,usize)>=roots.iter().map(|p|(p.clone(),0)).collect();
                let mut dependents=BTreeMap::<String,usize>::new();
                let mut edges=0usize;let mut capped=false;
                'walk: while let Some((from,d))=queue.pop_front(){
                    if let Some(next)=adjacency.get(from.as_str()){
                        for &to in next{
                            if edges>=100_000||seen.len()>=50_000{capped=true;break 'walk;}
                            edges+=1;
                            if seen.insert(to.to_owned()){
                                dependents.insert(to.to_owned(),d+1);
                                queue.push_back((to.to_owned(),d+1));
                            }
                        }
                    }
                }
                // Cache file-id normalization. Macro uses are associated with
                // their actual historical definition, not merely their name.
                let mut file_keys=BTreeMap::new();
                let mut macro_files=BTreeMap::<String,usize>::new();
                let mut macro_names=BTreeSet::new();
                let mut use_sites=0usize;
                for (name,uses) in &self.uses{
                    for u in uses{
                        if u.definition.file==dm::FileId::UNKNOWN||u.location.file==dm::FileId::UNKNOWN{continue;}
                        let def=file_keys.entry(u.definition.file).or_insert_with(||path_key(&ctx.file_path(u.definition.file)));
                        if !roots.contains(def.as_str()){continue;}
                        let file=file_keys.entry(u.location.file).or_insert_with(||path_key(&ctx.file_path(u.location.file)));
                        *macro_files.entry(file.clone()).or_default()+=1;
                        macro_names.insert(name.as_str());use_sites+=1;
                    }
                }
                let affected:BTreeSet<_>=dependents.keys().chain(macro_files.keys()).cloned().collect();
                json!({"includeDependents":dependents.len(),"macroUseFiles":macro_files.len(),
                    "macroNames":macro_names.len(),"macroUseSites":use_sites,"examinedEdges":edges,"scanTruncated":capped,
                    "replacementCandidateImpact":self.replacement_edit_impact(ctx,&roots,offset,limit),
                    "affected":bounded_page(affected.iter(),affected.len(),offset,limit,|file|json!({
                        "file":file,"includeDistance":dependents.get(file),"macroUseSites":macro_files.get(file).copied().unwrap_or(0),
                        "changedFile":roots.contains(file)
                    }))})
            }
            "pp_dependencies"=>{
                if file.is_empty(){return Err("File required".into());}
                if !matches!(name,"outgoing"|"incoming"){return Err("Direction must be outgoing or incoming".into());}
                let root=path_key(Path::new(file));
                let depth=q["depth"].as_u64().unwrap_or(8).clamp(1,64) as usize;
                let mut adjacency=BTreeMap::<&str,Vec<(&str,&Include)>>::new();
                for i in &self.includes{
                    let (from,to)=if name=="outgoing"{(&i.from_key,&i.target_key)}else{(&i.target_key,&i.from_key)};
                    adjacency.entry(from.as_str()).or_default().push((to.as_str(),i));
                }
                for edges in adjacency.values_mut(){edges.sort_by(|a,b|(a.0,a.1.location).cmp(&(b.0,b.1.location)));}
                let mut seen=BTreeSet::from([root.as_str()]);
                let mut queue=VecDeque::from([(root.as_str(),0usize)]);
                let mut nodes=Vec::new();
                let mut examined=0usize;
                let mut truncated=false;
                let mut depth_boundary=false;
                'walk: while let Some((from,d))=queue.pop_front(){
                    if let Some(edges)=adjacency.get(from){
                        for &(to,edge) in edges{
                            if examined>=100_000{truncated=true;break 'walk;}
                            examined+=1;
                            if seen.contains(to){continue;}
                            if d>=depth{depth_boundary=true;continue;}
                            if nodes.len()>=50_000{truncated=true;break 'walk;}
                            seen.insert(to);
                            nodes.push((to,from,d+1,edge));
                            queue.push_back((to,d+1));
                        }
                    }
                }
                json!({"file":file,"direction":name,"maxDepth":depth,"examinedEdges":examined,
                    "scanTruncated":truncated,"depthBoundary":depth_boundary,
                    "dependencies":bounded_page(nodes.iter(),nodes.len(),offset,limit,|(to,from,d,edge)|json!({
                        "file":to,"via":from,"distance":d,"includeLocation":loc(ctx,edge.location),"includeTarget":edge.target.to_string_lossy()
                    }))})
            }
            "pp_includes"=>{
                let direction=if name.is_empty(){"both"}else{name};
                if !matches!(direction,"outgoing"|"incoming"|"both"){return Err("Direction must be outgoing, incoming or both".into());}
                let key=if file.is_empty(){None}else{Some(path_key(Path::new(file)))};
                let matches:Vec<_>=self.includes.iter().filter(|i|key.as_ref().is_none_or(|k|{
                    (direction!="incoming" && &i.from_key==k)||(direction!="outgoing" && &i.target_key==k)
                })).collect();
                json!({"file":file,"direction":direction,"includes":bounded_page(matches.iter().copied(),matches.len(),offset,limit,|i|json!({
                    "location":loc(ctx,i.location),"target":i.target.to_string_lossy(),
                    "kind":i.target.extension().map(|e|e.to_string_lossy().to_ascii_lowercase())
                }))})
            }
            _=>return Err("Unknown preprocessor method".into()),
        };
        result["coverage"]=json!(coverage);
        Ok(result)
    }
}
