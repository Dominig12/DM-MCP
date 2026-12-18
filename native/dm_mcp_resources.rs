// SPDX-License-Identifier: GPL-3.0-or-later
mod type_constant_paths;
mod constant_format;
use type_constant_paths::collect_type_constants;
use dmm_tools::dmm::{Map,Coord3,Key,Prefab};
use dmm_tools::dmi::{Metadata,State};
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet};
use std::path::{Path,PathBuf};
use std::io::{self,BufRead,Write};
use sha2::{Digest,Sha256};

fn evaluate(expression:&str)->Result<Value,String>{
    if expression.is_empty()||expression.len()>4096{return Err("Expected a nonempty context-free DM expression of at most 4096 UTF-8 bytes".into());}
    // This is the upstream context-free constant folder, not a VM or compiler run.
    // No project variables, macros, proc invocation or environment lookup.
    match dreammaker::constants::evaluate_str(dreammaker::Location::UNKNOWN,expression.as_bytes()){
        Ok(c)=>Ok(json!({"evaluated":true,"value":constant_format::value(&c),"scope":"context_free","runtimeExecuted":false})),
        Err(e)=>Ok(json!({"evaluated":false,"message":e.description(),"code":e.errortype(),
            "scope":"context_free","runtimeExecuted":false}))
    }
}

const MAX_FILE_BYTES:u64=64*1024*1024;
const MAX_TILES:usize=4_000_000;
const PAGE_BYTES:usize=15_000;

fn bounded(s:&str,n:usize)->String{s.chars().take(n).collect()}
fn page<I:IntoIterator<Item=Value>>(items:I,total:usize,offset:usize,limit:usize)->Value{
    let start=offset.min(total);
    let mut bytes=0;
    let items:Vec<_>=items.into_iter().skip(start).take(limit).take_while(|v|{
        bytes+=v.to_string().len();bytes<=PAGE_BYTES
    }).collect();
    let end=start+items.len();
    json!({"total":total,"offset":start,"returned":items.len(),
        "nextOffset":if end<total&&end>start{Some(end)}else{None},
        "oversizedItem":end==start&&start<total,"items":items})
}
fn read_map(path:&Path)->Result<Map,String>{
    let map=Map::from_file(path).map_err(|e|format!("{} at {}:{}",e.description(),e.location().line,e.location().column))?;
    if map.grid.is_empty()||map.grid.len()>MAX_TILES||!(1..=3).contains(&map.key_length()){
        return Err("Invalid or oversized map".into());
    }
    Ok(map)
}
fn matches(path:&str,query:&str,descendants:bool)->bool{
    path==query||(descendants&&path.strip_prefix(query).is_some_and(|s|s.starts_with('/')))
}
fn prefab(p:&Prefab)->Value{
    let mut vars=Vec::new();
    for (name,value) in p.vars.iter().take(20){
        let s=value.to_string();
        vars.push(json!({"name":bounded(name,128),"value":bounded(&s,400),"valueTruncated":s.chars().count()>400}));
    }
    json!({"path":bounded(&p.path,1000),"pathTruncated":p.path.chars().count()>1000,
        "overrides":vars,"overridesTotal":p.vars.len(),"overridesTruncated":vars.len()<p.vars.len()})
}
// Fingerprint deterministic parsed dictionary and grid separately.
// Project outer prefab paths or supported override literal values independently.
fn map_move_shape(map:&Map,q:&Value)->Result<Value,String>{
    let projection=match(q["source"].as_str(),q["destination"].as_str()){
        (None,None)=>None,
        (Some(source),Some(destination)) if source.starts_with('/')&&destination.starts_with('/')&&
            !matches(source,destination,true)&&!matches(destination,source,true)=>Some((source,destination)),
        _=>return Err("Invalid map shape projection".into())
    };
    let override_values=q["overrideValues"].as_bool().unwrap_or(false);
    let combined=q["combined"].as_bool().unwrap_or(false);
    fn part(hash:&mut Sha256,value:&str){
        hash.update((value.len() as u64).to_le_bytes());
        hash.update(value.as_bytes());
    }
    let mut dictionary=Sha256::new();let mut overrides=Sha256::new();let mut grid=Sha256::new();
    let mut prefabs=0usize;let mut values=0usize;let mut override_bytes=0usize;let mut projected=0usize;let mut projected_overrides=0usize;
    if map.dictionary.len()>8192{return Err("Map trial dictionary capacity exceeded".into());}
    for (&key,objects) in &map.dictionary{
        let key=map.format_key(key).to_string();
        part(&mut dictionary,&key);
        part(&mut overrides,&key);
        dictionary.update((objects.len() as u64).to_le_bytes());
        overrides.update((objects.len() as u64).to_le_bytes());
        for p in objects{
            prefabs+=1;
            if prefabs>100_000{return Err("Map trial prefab capacity exceeded".into());}
            let path=if let Some((source,destination))=projection.filter(|_|combined||!override_values){
                if matches(&p.path,source,true){projected+=1;format!("{}{}",destination,&p.path[source.len()..])}
                else{p.path.clone()}
            }else{p.path.clone()};
            part(&mut dictionary,&path);
            overrides.update((p.vars.len() as u64).to_le_bytes());
            for (name,value) in p.vars.iter(){
                values+=1;
                if values>100_000{return Err("Map trial override capacity exceeded".into());}
                // Use canonical tagged literal shapes in BOTH parses, never
                // textual replacement inside an arbitrary Constant display.
                let rendered=if let Some(mut shape)=type_constant_paths::literal_path_shape(value,0,&mut 32usize){
                    if let Some((source,destination))=projection.filter(|_|combined||override_values){
                        let mut affected=false;
                        let project=|path:&str|if matches(path,source,true){
                            format!("{}{}",destination,&path[source.len()..])
                        }else{path.to_owned()};
                        // A changed pure shape is one affected override,
                        // regardless of the number of repeated leaves.
                        let previous=shape.clone();
                        type_constant_paths::project_literal_shape(&mut shape,&project);
                        affected|=shape!=previous;
                        if affected{projected_overrides+=1;}
                    }
                    format!("literal:{}",shape)
                }else{format!("display:{}",value)};
                override_bytes=override_bytes.saturating_add(name.as_str().len()).saturating_add(rendered.len());
                if override_bytes>8*1024*1024{return Err("Map trial override byte capacity exceeded".into());}
                part(&mut overrides,name.as_str());part(&mut overrides,&rendered);
            }
        }
    }
    let (width,height,levels)=map.dim_xyz();
    for &key in map.grid.iter(){
        if !map.dictionary.contains_key(&key){return Err("Grid references undefined dictionary key".into());}
        part(&mut grid,&map.format_key(key).to_string());
    }
    Ok(json!({"width":width,"height":height,"levels":levels,"tileCount":map.grid.len(),"keyLength":map.key_length(),
        "dictionaryEntries":map.dictionary.len(),"prefabs":prefabs,"overrideValues":values,"projectedPrefabs":projected,"projectedOverrideValues":projected_overrides,
        "dictionarySha256":format!("{:x}",dictionary.finalize()),
        "overridesSha256":format!("{:x}",overrides.finalize()),"gridSha256":format!("{:x}",grid.finalize())}))
}
fn map_query(map:&Map,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
    let (width,height,levels)=map.dim_xyz();
    let method=q["method"].as_str().unwrap_or("");
    if method=="map_move_shape"{return map_move_shape(map,q);}
    if method=="tile"{
        let coordinate=|name:&str,max:usize|->Result<i32,String>{
            let v=q[name].as_i64().ok_or_else(||format!("Missing {name}"))?;
            if v<1||v>max as i64{return Err(format!("{name} outside 1..={max}"));}
            Ok(v as i32)
        };
        let x=coordinate("x",width)?;
        let y=coordinate("y",height)?;
        let z=coordinate("z",levels)?;
        let key=map[Coord3::new(x,y,z)];
        let objects=map.dictionary.get(&key).ok_or("Tile references undefined dictionary key")?;
        return Ok(json!({"x":x,"y":y,"z":z,"key":map.format_key(key).to_string(),
            "objects":page(objects.iter().map(prefab),objects.len(),offset,limit),
            "coordinateSystem":"BYOND, one-based, origin lower-left"}));
    }
    let mut counts=BTreeMap::<Key,usize>::new();
    for &key in map.grid.iter(){*counts.entry(key).or_default()+=1;}
    if counts.keys().any(|k|!map.dictionary.contains_key(k)){return Err("Grid references undefined dictionary key".into());}
    if matches!(method,"map_type_move"|"map_type_move_overrides"){
        let source=q["query"].as_str().ok_or("Missing source type path")?;
        let destination=q["destination"].as_str().ok_or("Missing destination type path")?;
        let valid=|p:&str|p.starts_with('/')&&p.len()<=1024&&p[1..].split('/').count()<=64&&
            p[1..].split('/').all(|part|!part.is_empty()&&part.len()<=128&&
                part.bytes().enumerate().all(|(i,b)|b==b'_'||b.is_ascii_alphabetic()||(i>0&&b.is_ascii_digit())));
        if !valid(source)||!valid(destination)||matches(source,destination,true)||matches(destination,source,true){
            return Err("Expected disjoint absolute type paths".into());
        }
        if method=="map_type_move_overrides"{
            const MAX_WORK:usize=1_000_000;
            let mut work=0usize;let mut rows=Vec::new();let mut bytes=0usize;let mut total=0usize;
            let mut prefabs=0usize;let mut values=0usize;let mut affected=0usize;let mut truncated=0usize;
            let mut limited=false;let mut output_limited=false;
            'dictionary: for (&key,objects) in &map.dictionary{
                let uses=counts.get(&key).copied().unwrap_or(0);
                for (index,p) in objects.iter().enumerate(){
                    if work>=MAX_WORK{limited=true;break 'dictionary;}
                    work+=1;prefabs+=1;
                    for (name,value) in p.vars.iter(){
                        if work>=MAX_WORK{limited=true;break 'dictionary;}
                        work+=1;values+=1;
                        let initial=(MAX_WORK-work).min(10_000);
                        let mut budget=initial;let mut cut=false;let mut paths=BTreeSet::new();
                        collect_type_constants(value,source,&mut paths,0,&mut budget,&mut cut);
                        work+=initial-budget;
                        if cut{truncated+=1;limited=true;}
                        if !paths.is_empty(){affected+=1;}
                        let literal_shape=if paths.is_empty(){None}else{type_constant_paths::literal_path_shape(value,0,&mut 32usize)};
                        for (kind,path) in paths{
                            total+=1;
                            let projected=format!("{}{}",destination,&path[source.len()..]);
                            let row=json!({"kind":kind,"key":map.format_key(key).to_string(),"prefabIndex":index,
                                "prefabPath":p.path,"prefabsInEntry":objects.len(),"overrideCount":p.vars.len(),
                                "literalPathShape":literal_shape,"overrideName":name.as_str(),"path":path,"projectedPath":projected,
                                "placementCount":uses,"unused":uses==0,"externalPrefab":!matches(&p.path,source,true),
                                "requiresReview":true,"sourceSpellingVerified":false});
                            let size=row.to_string().len();
                            if rows.len()<8192&&bytes+size<=2*1024*1024{bytes+=size;rows.push(row);}
                            else{output_limited=true;}
                        }
                    }
                }
            }
            rows.sort_by(|a,b|a["key"].as_str().cmp(&b["key"].as_str())
                .then_with(||a["prefabIndex"].as_u64().cmp(&b["prefabIndex"].as_u64()))
                .then_with(||a["overrideName"].as_str().cmp(&b["overrideName"].as_str()))
                .then_with(||a["kind"].as_str().cmp(&b["kind"].as_str()))
                .then_with(||a["path"].as_str().cmp(&b["path"].as_str())));
            let retained=rows.len();let mut references=page(rows,retained,offset,limit);
            references["totalObserved"]=json!(total);
            references["omittedByInventoryCap"]=json!(total-retained);
            return Ok(json!({"sourcePath":source,"destinationPath":destination,"referenceKind":"override_values",
                "dictionaryEntries":map.dictionary.len(),"prefabsInspected":prefabs,
                "overrideValuesInspected":values,"affectedOverrideValues":affected,"truncatedOverrideValues":truncated,
                "work":work,"scanLimited":limited||output_limited,"references":references,
                "complete":false,"writesPerformed":false,"safeToApply":false,
                "coverage":"Parsed constant dependencies in all dictionary override values, including external and unused prefabs. Deduplicated by dictionary key, prefab index, override name, kind and path. Placement count applies to the enclosing prefab. Strings, source tokens, dynamic values and edit ranges are not inferred."}));
        }
        let mut rows=Vec::new();let mut bytes=0usize;let mut total=0usize;let mut placements=0u64;
        let mut unused=0usize;let mut keys=0usize;let mut override_prefabs=0usize;let mut matching_overrides=0usize;
        let mut scanned=0usize;let mut limited=false;let mut output_limited=false;
        'dictionary: for (&key,objects) in &map.dictionary{
            let uses=counts.get(&key).copied().unwrap_or(0);
            let mut matched_key=false;
            for (index,p) in objects.iter().enumerate(){
                if scanned>=1_000_000{limited=true;break 'dictionary;}
                scanned+=1;
                if !p.vars.is_empty(){override_prefabs+=1;}
                if !matches(&p.path,source,true){continue;}
                if !matched_key{keys+=1;matched_key=true;}
                total+=1;placements+=uses as u64;
                if uses==0{unused+=1;}
                if !p.vars.is_empty(){matching_overrides+=1;}
                let target=format!("{}{}",destination,&p.path[source.len()..]);
                let row=json!({"key":map.format_key(key).to_string(),"prefabIndex":index,
                    "prefabsInEntry":objects.len(),"path":p.path,"projectedPath":target,"placementCount":uses,"unused":uses==0,
                    "overrideCount":p.vars.len(),"requiresOverrideReview":!p.vars.is_empty()});
                let size=row.to_string().len();
                if rows.len()<8192&&bytes+size<=2*1024*1024{bytes+=size;rows.push(row);}
                else{output_limited=true;}
            }
        }
        let retained=rows.len();let mut references=page(rows,retained,offset,limit);
        references["totalObserved"]=json!(total);
        references["omittedByInventoryCap"]=json!(total-retained);
        return Ok(json!({"sourcePath":source,"destinationPath":destination,"dictionaryEntries":map.dictionary.len(),
            "usedDictionaryEntries":counts.len(),"matchingDictionaryEntries":keys,"matchingPrefabs":total,
            "placedObjectsAffected":placements,"unusedMatchingPrefabs":unused,"matchingPrefabsWithOverrides":matching_overrides,
            "prefabsWithOverrides":override_prefabs,"prefabsInspected":scanned,"scanLimited":limited||output_limited,
            "references":references,"complete":false,"writesPerformed":false,"safeToApply":false,
            "coverage":"Dictionary prefab type paths, including unused dictionary entries. Placement counts are weighted by key frequency. Override values, resources referenced within values, runtime objects and physical edit ranges are not inspected."}));
    }
    let mut inventory=BTreeMap::<&str,u64>::new();
    for (key,count) in &counts{
        for p in &map.dictionary[key]{*inventory.entry(&p.path).or_default()+=*count as u64;}
    }
    if method=="map_info"{
        let total=inventory.len();
        let objects:u64=inventory.values().sum();
        return Ok(json!({"width":width,"height":height,"levels":levels,"tileCount":map.grid.len(),
            "dictionaryEntries":map.dictionary.len(),"usedDictionaryEntries":counts.len(),"keyLength":map.key_length(),
            "uniqueTypePaths":total,"placedObjects":objects,
            "types":page(inventory.into_iter().map(|(path,count)|json!({"path":path,"count":count})),total,offset,limit),
            "coordinateSystem":"BYOND, one-based, origin lower-left"}));
    }
    if method=="map_find"{
        let query=q["query"].as_str().ok_or("Missing type path")?;
        if !query.starts_with('/')||query.len()>1024||query.ends_with('/'){return Err("Expected absolute type path without trailing slash".into());}
        let descendants=q["descendants"].as_bool().unwrap_or(false);
        // Precompute matching prefab indices per dictionary key. Only render
        // the requested page, never allocate a result for each placed object.
        let matching:BTreeMap<Key,Vec<usize>>=map.dictionary.iter().filter_map(|(&k,objects)|{
            let indices:Vec<_>=objects.iter().enumerate().filter(|(_,p)|matches(&p.path,query,descendants)).map(|(i,_)|i).collect();
            if indices.is_empty(){None}else{Some((k,indices))}
        }).collect();
        let total:usize=counts.iter().map(|(k,n)|n*matching.get(k).map_or(0,Vec::len)).sum();
        let start=offset.min(total);
        let mut skipped=0usize;
        let mut items=Vec::new();
        let mut bytes=0usize;
        'outer: for (z,level) in map.iter_levels(){
            for (coord,key) in level.iter_top_down(){
                let Some(indices)=matching.get(&key)else{continue;};
                if skipped+indices.len()<=start{skipped+=indices.len();continue;}
                for &i in indices{
                    if skipped<start{skipped+=1;continue;}
                    if items.len()>=limit{break 'outer;}
                    let p=&map.dictionary[&key][i];
                    let v=json!({"x":coord.x,"y":coord.y,"z":z,"prefabIndex":i,
                        "key":map.format_key(key).to_string(),"path":p.path,"overrideCount":p.vars.len()});
                    bytes+=v.to_string().len();
                    if bytes>PAGE_BYTES{break 'outer;}
                    items.push(v);
                }
            }
        }
        let end=start+items.len();
        return Ok(json!({"query":query,"matchMode":if descendants{"lexical_descendants"}else{"exact"},
            "matches":{"total":total,"offset":start,"returned":items.len(),
                "nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":items},
            "order":"z ascending, y descending, x ascending, prefab order"}));
    }
    Err("Unknown map query".into())
}
fn state(s:&State)->Value{
    let n=s.frames.count();
    let delays:Vec<_>=(0..n.min(120)).map(|i|s.frames.delay(i)).collect();
    json!({"name":bounded(&s.name,1000),"nameTruncated":s.name.chars().count()>1000,
        "duplicateIndex":s.duplicate_index,"directions":s.dirs.count(),"frames":n,
        "spriteOffset":s.offset,"loop":s.loop_,"rewind":s.rewind,"movement":s.movement,
        "delays":delays,"delaysTruncated":n>120})
}
fn read_icon(path:&Path)->Result<(u32,u32,Metadata),String>{
    let bytes=std::fs::read(path).map_err(|e|e.to_string())?;
    if bytes.len()<33||&bytes[..8]!=b"\x89PNG\r\n\x1a\n"||&bytes[12..16]!=b"IHDR"{
        return Err("Expected a PNG-based DMI".into());
    }
    let width=u32::from_be_bytes(bytes[16..20].try_into().unwrap());
    let height=u32::from_be_bytes(bytes[20..24].try_into().unwrap());
    if width==0||height==0||u64::from(width)*u64::from(height)>32_000_000{
        return Err("Invalid or oversized DMI bitmap".into());
    }
    let (_,meta)=Metadata::from_bytes(&bytes).map_err(|e|e.to_string())?;
    if meta.width==0||meta.height==0||meta.width>width||meta.height>height{
        return Err("Invalid DMI frame dimensions".into());
    }
    Ok((width,height,meta))
}
fn icon_query(width:u32,height:u32,meta:&Metadata,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
    let capacity=u64::from(width/meta.width)*u64::from(height/meta.height);
    let declared=meta.states.iter().try_fold(0u64,|sum,s|{
        sum.checked_add((s.dirs.count() as u64).checked_mul(s.frames.count() as u64)?)
    }).ok_or("DMI sprite count overflow")?;
    let filter=q["query"].as_str().unwrap_or("");
    let exact=q["exact"].as_bool().unwrap_or(false);
    let matches:Vec<_>=meta.states.iter().filter(|s|if exact{s.name==filter}else{filter.is_empty()||s.name.contains(filter)}).collect();
    Ok(json!({"bitmapWidth":width,"bitmapHeight":height,"frameWidth":meta.width,"frameHeight":meta.height,
        "stateCount":meta.states.len(),"duplicateStates":meta.states.iter().filter(|s|s.duplicate_index>0).count(),
        "spriteCapacity":capacity,"declaredSprites":declared,"layoutValid":width%meta.width==0&&height%meta.height==0&&declared<=capacity,
        "states":page(matches.iter().map(|s|state(s)),matches.len(),offset,limit),
        "delayUnit":"DMI ticks (deciseconds)","query":filter}))
}
#[derive(Default)]
struct Cache{
    map:Option<(PathBuf,String,Map)>,
    icon:Option<(PathBuf,String,(u32,u32,Metadata))>,
    hits:u64,
    loads:u64,
}
impl Cache{
    fn query(&mut self,q:&Value)->Result<Value,String>{
        if q["method"].as_str()==Some("const_eval"){
            return evaluate(q["expression"].as_str().unwrap_or(""));
        }
        let file=q["file"].as_str().ok_or("Missing file")?;
        let path=Path::new(file);
        if std::fs::metadata(path).map_err(|e|e.to_string())?.len()>MAX_FILE_BYTES{return Err("Resource file exceeds 64 MiB".into());}
        let hash=q["sha256"].as_str().ok_or("Missing content fingerprint")?;
        let offset=q["offset"].as_u64().unwrap_or(0).min(u32::MAX as u64) as usize;
        let limit=q["limit"].as_u64().unwrap_or(30).clamp(1,100) as usize;
        let hit;
        let mut result=match q["method"].as_str().unwrap_or(""){
            "map_info"|"map_find"|"map_type_move"|"map_type_move_overrides"|"map_move_shape"|"tile"=>{
                hit=self.map.as_ref().is_some_and(|(p,h,_)|p==path&&h==hash);
                if !hit{
                    self.map=None;
                    self.map=Some((path.to_owned(),hash.to_owned(),read_map(path)?));
                    self.loads+=1;
                }
                map_query(&self.map.as_ref().unwrap().2,q,offset,limit)?
            },
            "icon_states"=>{
                hit=self.icon.as_ref().is_some_and(|(p,h,_)|p==path&&h==hash);
                if !hit{
                    self.icon=None;
                    self.icon=Some((path.to_owned(),hash.to_owned(),read_icon(path)?));
                    self.loads+=1;
                }
                let (width,height,meta)=&self.icon.as_ref().unwrap().2;
                icon_query(*width,*height,meta,q,offset,limit)?
            },
            _=>return Err("Unknown resource query".into())
        };
        if hit{self.hits+=1;}
        result["cache"]=json!({"hit":hit,"hits":self.hits,"loads":self.loads,"maps":self.map.is_some() as usize,"icons":self.icon.is_some() as usize});
        Ok(result)
    }
}
#[cfg(not(target_os="linux"))]
fn contain_to_parent(){}
// Linux has no parent-death containment inherited through stdio. Ask the
// kernel to kill this worker even if it is stopped when the host dies.
#[cfg(target_os="linux")]
fn contain_to_parent(){
    unsafe extern "C"{fn prctl(option:i32,...)->i32;fn getppid()->i32;}
    const PR_SET_PDEATHSIG:i32=1;
    const SIGKILL:i32=9;
    let expected=std::env::var("DM_MCP_PARENT_PID").ok().and_then(|v|v.parse::<i32>().ok());
    unsafe{
        let _=prctl(PR_SET_PDEATHSIG,SIGKILL);
        if let Some(parent)=expected{
            if getppid()!=parent{std::process::exit(0);}
        }
    }
}
fn main()->io::Result<()>{
    contain_to_parent();
    let mut cache=Cache::default();
    let mut out=io::stdout().lock();
    writeln!(out,"{}",json!({"ready":true}))?;out.flush()?;
    for line in io::stdin().lock().lines(){
        let line=line?;
        let answer=match serde_json::from_str::<Value>(&line){
            Ok(q)=>match std::panic::catch_unwind(std::panic::AssertUnwindSafe(||cache.query(&q))){
                Ok(Ok(v))=>json!({"result":v}),Ok(Err(e))=>json!({"error":bounded(&e,2000)}),
                Err(_)=>{cache=Cache::default();json!({"error":"Malformed resource or upstream parser assertion"})}
            },
            Err(e)=>json!({"error":e.to_string()}),
        };
        writeln!(out,"{answer}")?;out.flush()?;
    }
    Ok(())
}
