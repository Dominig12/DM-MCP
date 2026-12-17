// SPDX-License-Identifier: GPL-3.0-or-later
use super::{loc, page};
use dreammaker as dm;
use dm::ast::{Block, Case, Expression, Follow, Statement, Term, VarType, ProcReturnType, PropertyAccessKind, AssignOp, UnaryOp, BinaryOp as AstBinaryOp};
use dm::objtree::{ObjectTree, ProcRef, TypeRef};
use serde_json::{Value,json};
use std::collections::{BTreeMap,BTreeSet,VecDeque};

#[derive(Clone, Debug, Eq, PartialEq, Ord, PartialOrd)]
struct Key { owner: String, name: String, index: usize }
impl Key {
    fn of(p: ProcRef<'_>) -> Self {
        Self { owner: p.ty().path.clone(), name: p.name().to_owned(), index:p.index() }
    }
    fn value(&self) -> Value {
        json!({"owner":if self.owner.is_empty(){"/"}else{&self.owner},"name":self.name,"definitionIndex":self.index,"symbolId":super::position_index::proc_id(&self.owner,&self.name,self.index)})
    }
}
#[derive(Clone)]
struct Site {
    location: dm::Location,
    name: String,
    kind: &'static str,
    resolution: &'static str,
    target: Option<Key>,
    receiver_type: Option<String>,
    async_execution: bool,
}
impl Site {
    fn value(&self,ctx:&dm::Context,source:&Key)->Value {
        json!({"source":source.value(),"location":loc(ctx,self.location),"name":self.name,
            "kind":self.kind,"resolution":self.resolution,"target":self.target.as_ref().map(Key::value),
            "receiverType":self.receiver_type,"async":self.async_execution})
    }
}
pub(super) fn dependency_sites(tree: &ObjectTree, proc: ProcRef<'_>,
    index: &mut super::semantic_dependencies::Dependencies<'_>) {
    let source = super::position_index::proc_id(&proc.ty().path, proc.name(), proc.index());
    for site in sites(tree, proc) {
        if !index.step() { break; }
        let Some(target) = site.target else {
            index.unresolved_call();
            continue;
        };
        let Some(value) = tree.find(&target.owner).and_then(|ty| ty.get().procs.get(target.name.as_str()))
            .and_then(|group| group.value.get(target.index)) else {
            index.unresolved_call();
            continue;
        };
        let kind = if site.resolution == "exact" { "call_exact" } else { "call_candidate" };
        index.add(site.location, value.location, kind, Some(source.clone()),
            super::position_index::proc_id(&target.owner, &target.name, target.index));
        if let Some(receiver) = site.receiver_type.and_then(|path| tree.find(&path)) {
            index.add(site.location, receiver.location, "call_receiver", Some(source.clone()),
                super::position_index::type_id(&receiver.path));
        }
    }
}
// Access locations use the AST's term/operator positions. Navigation
// reconciles them with the exact source token before reporting a mode.
pub(super) type AccessSites=BTreeMap<(dm::Location,bool),&'static str>;
const MAX_ACCESS_FILE_SITES:usize=100_000;
const MAX_ACCESS_FILE_NAME_BYTES:usize=2*1024*1024;
const MAX_ACCESS_CACHE_SITES:usize=250_000;
const MAX_ACCESS_CACHE_FILES:usize=8;
#[derive(Default)]
struct AccessCollector{
    file:Option<dm::FileId>,
    sites:BTreeMap<String,AccessSites>,
    count:usize,
    name_bytes:usize,
    truncated:bool,
}
impl AccessCollector{
    fn record(&mut self,location:dm::Location,field:bool,name:&str,mode:&'static str){
        if Some(location.file)!=self.file||self.truncated{return;}
        if let Some(old)=self.sites.get_mut(name).and_then(|s|s.get_mut(&(location,field))){
            if *old!=mode{*old="unknown";}return;
        }
        let additional=if self.sites.contains_key(name){0}else{name.len()};
        if self.count>=MAX_ACCESS_FILE_SITES||self.name_bytes.saturating_add(additional)>MAX_ACCESS_FILE_NAME_BYTES{
            self.truncated=true;return;
        }
        self.sites.entry(name.to_owned()).or_default().insert((location,field),mode);
        self.count+=1;self.name_bytes+=additional;
    }
}
// Revision-scoped lazy file shards. Each shard indexes every AST name once;
// semantic identity is still resolved against source annotations at query time.
#[derive(Default)]
pub(super) struct VariableAccessIndex{
    files:VecDeque<(dm::FileId,AccessCollector)>,
    sites:usize,
    builds:u64,
    hits:u64,
    evictions:u64,
}
impl VariableAccessIndex{
    pub(super) fn file_sites(&mut self,tree:&ObjectTree,file:dm::FileId)->(&BTreeMap<String,AccessSites>,bool){
        if let Some(index)=self.files.iter().position(|(id,_)|*id==file){
            let entry=self.files.remove(index).unwrap();
            self.files.push_back(entry);self.hits+=1;
        }else{
            let entry=build_file_accesses(tree,file);self.builds+=1;
            while self.files.len()>=MAX_ACCESS_CACHE_FILES||self.sites+entry.count>MAX_ACCESS_CACHE_SITES{
                if let Some((_,old))=self.files.pop_front(){self.sites-=old.count;self.evictions+=1;}else{break;}
            }
            self.sites+=entry.count;self.files.push_back((file,entry));
        }
        let shard=&self.files.back().unwrap().1;
        (&shard.sites,shard.truncated)
    }
    pub(super) fn query(&mut self,tree:&ObjectTree,file:dm::FileId,name:&str)->(&AccessSites,bool){
        let (sites,truncated)=self.file_sites(tree,file);
        // A shared empty map avoids allocations for missing names.
        static EMPTY:std::sync::LazyLock<AccessSites>=std::sync::LazyLock::new(AccessSites::new);
        (sites.get(name).unwrap_or(&*EMPTY),truncated)
    }
    pub(super) fn stats(&self)->Value{
        json!({"files":self.files.len(),"sites":self.sites,"builds":self.builds,"hits":self.hits,"evictions":self.evictions,
            "maxFiles":MAX_ACCESS_CACHE_FILES,"maxSites":MAX_ACCESS_CACHE_SITES,"maxSitesPerFile":MAX_ACCESS_FILE_SITES,
            "maxNameBytesPerFile":MAX_ACCESS_FILE_NAME_BYTES})
    }
}
// Syntactic intraprocedural dependencies, not reaching definitions.
const MAX_FLOW_EVENTS:usize=2000;
struct FlowSite{
    location:dm::Location,
    kind:&'static str,
    destination:Option<String>,
    operator:String,
    inputs:BTreeSet<String>,
    opaque:bool,
    truncated:bool,
    async_execution:bool,
}
fn flow_slot(e:&Expression)->Option<(String,dm::Location)>{
    let Expression::Base{term,follow}=e else{return None;};
    let (mut name,location)=match &term.elem{
        Term::Ident(n)=>(n.to_string(),term.location),
        Term::GlobalIdent(n)=>(format!("global.{}",n),term.location),
        _=>return None,
    };
    for f in follow.iter(){
        match &f.elem{
            Follow::Field(PropertyAccessKind::Dot,n)=>{name.push('.');name.push_str(n.as_str());},
            _=>return None,
        }
        if name.len()>512{return None;}
    }
    if name.len()>512{return None;}
    Some((name,location))
}
impl FlowSite{
    fn add(&mut self,label:String){
        if label.len()>512||(self.inputs.len()>=64&&!self.inputs.contains(&label)){self.truncated=true;return;}
        self.inputs.insert(label);
    }
    fn collect(&mut self,e:&Expression,depth:usize,budget:&mut usize){
        if depth>=64||*budget==0{self.truncated=true;return;}
        *budget-=1;
        if let Some((name,_))=flow_slot(e){self.add(name);return;}
        match e{
            Expression::BinaryOp{lhs,rhs,..}=>{self.collect(lhs,depth+1,budget);self.collect(rhs,depth+1,budget);}
            Expression::AssignOp{rhs,..}=>{self.opaque=true;self.collect(rhs,depth+1,budget);}
            Expression::TernaryOp{cond,if_,else_}=>{
                self.opaque=true;self.collect(cond,depth+1,budget);self.collect(if_,depth+1,budget);self.collect(else_,depth+1,budget);
            }
            Expression::Base{term,follow}=>{
                match &term.elem{
                    Term::Ident(n)=>self.add(n.to_string()),
                    Term::GlobalIdent(n)=>self.add(format!("global.{}",n)),
                    Term::Expr(inner)=>self.collect(inner,depth+1,budget),
                    Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>{},
                    Term::Call(_,args)|Term::GlobalCall(_,args)|Term::SelfCall(args)|Term::ParentCall(args)|Term::List(args)=>{
                        self.opaque=true;
                        for arg in args.iter(){if *budget==0{self.truncated=true;break;}self.collect(arg,depth+1,budget);}
                    }
                    _=>{self.opaque=true;}
                }
                for f in follow.iter(){
                    if *budget==0{self.truncated=true;break;}
                    match &f.elem{
                        Follow::Index(_,index)=>{self.opaque=true;self.collect(index,depth+1,budget);}
                        Follow::Call(_,_,args)=>{self.opaque=true;for arg in args.iter(){if *budget==0{self.truncated=true;break;}self.collect(arg,depth+1,budget);}}
                        Follow::Unary(UnaryOp::Neg|UnaryOp::Not|UnaryOp::BitNot)=>{},
                        _=>{self.opaque=true;}
                    }
                }
            }
        }
    }
    fn value(&self,ctx:&dm::Context)->Value{
        json!({"location":loc(ctx,self.location),"kind":self.kind,"destination":self.destination,
            "operator":self.operator,"inputs":self.inputs,"opaque":self.opaque,"inputsTruncated":self.truncated,
            "async":self.async_execution})
    }
}
#[derive(Default)]
struct FlowCollector{sites:Vec<FlowSite>,truncated:bool}
impl FlowCollector{
    fn record(&mut self,location:dm::Location,kind:&'static str,destination:Option<String>,operator:String,rhs:&Expression,reads_destination:bool,async_execution:bool){
        if self.sites.len()>=MAX_FLOW_EVENTS{self.truncated=true;return;}
        let mut site=FlowSite{location,kind,destination,operator,inputs:BTreeSet::new(),opaque:false,truncated:false,async_execution};
        if reads_destination{if let Some(name)=site.destination.clone(){site.add(name);}else{site.opaque=true;}}
        if kind=="assignment"&&site.destination.is_none(){site.opaque=true;}
        let mut budget=512;
        site.collect(rhs,0,&mut budget);
        self.sites.push(site);
    }
}
// On-demand boundary inventory. Never retain argument summaries in the
// project-wide reverse-call index.
const MAX_BOUNDARIES:usize=256;
const MAX_BOUNDARY_ARGS:usize=16;
#[derive(Default)]
struct BoundaryCollector{rows:Vec<(Site,Value)>,truncated:bool}
fn expression_inputs(e:&Expression,location:dm::Location)->(Vec<String>,bool,bool){
    let mut site=FlowSite{location,kind:"expression",destination:None,
        operator:String::new(),inputs:BTreeSet::new(),opaque:false,truncated:false,async_execution:false};
    let mut budget=128;
    site.collect(e,0,&mut budget);
    let mut labels=Vec::new();
    for label in site.inputs{
        if labels.len()>=8||label.len()>128{site.truncated=true;continue;}
        labels.push(label);
    }
    (labels,site.opaque,site.truncated)
}
// Only scalar expressions over named parameters and literals can support
// the initial return-dependency projection. No guessed locals, call
// results, member access, mutations or implicit result-slot writes.
fn direct_return_inputs(e:&Expression,names:&[String],inputs:&mut BTreeSet<usize>,depth:usize,budget:&mut usize)->bool{
    if depth>=64||*budget==0{return false;}
    *budget-=1;
    match e{
        Expression::BinaryOp{lhs,rhs,..}=>direct_return_inputs(lhs,names,inputs,depth+1,budget)&&direct_return_inputs(rhs,names,inputs,depth+1,budget),
        Expression::Base{term,follow}=>{
            if !follow.iter().all(|f|matches!(&f.elem,Follow::Unary(UnaryOp::Neg|UnaryOp::Not|UnaryOp::BitNot))){return false;}
            match &term.elem{
                Term::Ident(n) if !matches!(n.as_str(),"args"|"arglist"|"src"|"usr")=>{
                    if let Some(i)=names.iter().position(|v|v==n.as_str()){inputs.insert(i);true}else{false}
                }
                Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>true,
                Term::Expr(inner)=>direct_return_inputs(inner,names,inputs,depth+1,budget),
                _=>false,
            }
        }
        _=>false,
    }
}
// DM named arguments share assignment AST syntax. Report only a bare
// identifier on the left of a direct argument assignment; not a text edit.
fn named_argument_label(e:&Expression)->Option<(&str,dm::Location)>{
    let Expression::AssignOp{op:AssignOp::Assign,lhs,..}=e else{return None;};
    let Expression::Base{term,follow}=lhs.as_ref() else{return None;};
    if !follow.is_empty(){return None;}
    let Term::Ident(name)=&term.elem else{return None;};
    Some((name.as_str(),term.location))
}
// Conservative syntactic evidence; never infer purity from an empty
// write set. Calls, overloaded operations and aliasing remain unknown.
#[derive(Default)]
struct ArgumentEffects {
    reads:BTreeSet<String>,writes:BTreeSet<String>,calls:bool,mutation:bool,unknown:bool,truncated:bool,
}
impl ArgumentEffects {
    fn slot(&mut self,name:String,write:bool){
        let set=if write{&mut self.writes}else{&mut self.reads};
        if name.len()>128||(set.len()>=16&&!set.contains(&name)){self.truncated=true;return;}
        set.insert(name);
    }
    fn collect(&mut self,e:&Expression,depth:usize,budget:&mut usize){
        if depth>=32||*budget==0{self.truncated=true;return;}
        *budget-=1;
        match e{
            Expression::AssignOp{op,lhs,rhs}=>{
                self.mutation=true;
                if let Some((name,_))=flow_slot(lhs){
                    if *op!=AssignOp::Assign{self.slot(name.clone(),false);}
                    self.slot(name,true);
                }else{self.unknown=true;self.collect(lhs,depth+1,budget);}
                self.collect(rhs,depth+1,budget);
            }
            Expression::BinaryOp{lhs,rhs,..}=>{
                // DM operators can be overloaded; scalar-looking arithmetic
                // is not a proof of absence of side effects.
                self.unknown=true;
                self.collect(lhs,depth+1,budget);self.collect(rhs,depth+1,budget);
            }
            Expression::TernaryOp{cond,if_,else_}=>{
                self.collect(cond,depth+1,budget);self.collect(if_,depth+1,budget);self.collect(else_,depth+1,budget);
            }
            Expression::Base{term,follow}=>{
                let bare=match &term.elem{
                    Term::Ident(n)=>Some(n.to_string()),
                    Term::GlobalIdent(n)=>Some(format!("global.{}",n)),
                    _=>None,
                };
                if let Some(n)=bare.as_ref(){self.slot(n.clone(),false);}
                match &term.elem{
                    Term::Ident(_)|Term::GlobalIdent(_)|Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>{},
                    Term::Expr(inner)=>self.collect(inner,depth+1,budget),
                    Term::Call(_,args)|Term::GlobalCall(_,args)|Term::SelfCall(args)|Term::ParentCall(args)=>{
                        self.calls=true;
                        for arg in args.iter(){if *budget==0{self.truncated=true;break;}self.collect(arg,depth+1,budget);}
                    }
                    _=>self.unknown=true,
                }
                for item in follow.iter(){
                    if *budget==0{self.truncated=true;break;}*budget-=1;
                    match &item.elem{
                        Follow::Unary(UnaryOp::PreIncr|UnaryOp::PostIncr|UnaryOp::PreDecr|UnaryOp::PostDecr)=>{
                            self.mutation=true;
                            if follow.len()==1{
                                if let Some(n)=bare.as_ref(){self.slot(n.clone(),true);}else{self.unknown=true;}
                            }else{self.unknown=true;}
                        }
                        Follow::Call(_,_,args)=>{
                            self.calls=true;
                            for arg in args.iter(){if *budget==0{self.truncated=true;break;}self.collect(arg,depth+1,budget);}
                        }
                        Follow::Index(_,index)=>{self.unknown=true;self.collect(index,depth+1,budget);}
                        _=>self.unknown=true,
                    }
                }
            }
        }
    }
    fn value(&self)->Value{
        json!({"reads":self.reads,"writes":self.writes,"hasCall":self.calls,"hasMutation":self.mutation,
            "unknownEffects":self.unknown,"truncated":self.truncated,
            "classification":if self.mutation{"explicit_mutation"}else if self.calls{"call_present"}
                else if self.unknown||self.truncated{"unknown"}else if !self.reads.is_empty(){"read_only_syntax"}else{"literal_syntax"}})
    }
}
fn argument_effects(e:&Expression)->Value{
    let mut effects=ArgumentEffects::default();let mut budget=128;
    // The top-level bare named label is not an assignment to caller state.
    let expression=if named_argument_label(e).is_some(){
        if let Expression::AssignOp{rhs,..}=e{rhs.as_ref()}else{e}
    }else{e};
    effects.collect(expression,0,&mut budget);
    effects.value()
}
fn argument_order_evidence(args:&[Value],new_index:&[usize],changed:bool,eligible:bool)->Value{
    if !changed{return json!({"status":"unchanged_signature","invertedPairs":0,"riskyPairs":0,"items":[]});}
    if !eligible||args.len()>new_index.len()||args.iter().any(|a|!a["namedLabel"].is_null()){
        return json!({"status":"not_projected","invertedPairs":0,"riskyPairs":0,"items":[]});}
    let mut rows=Vec::new();let mut pairs=0usize;let mut risky=0usize;
    for i in 0..args.len(){for j in i+1..args.len(){
        if new_index[i]==usize::MAX||new_index[j]==usize::MAX||new_index[i]<=new_index[j]{continue;}
        pairs+=1;
        let a=&args[i]["effects"];let b=&args[j]["effects"];
        let labels=|v:&Value,key:&str|->BTreeSet<String>{v[key].as_array().into_iter().flatten().filter_map(|s|s.as_str().map(str::to_owned)).collect()};
        let ar=labels(a,"reads");let aw=labels(a,"writes");let br=labels(b,"reads");let bw=labels(b,"writes");
        let overlap=aw.intersection(&br).chain(aw.intersection(&bw)).chain(bw.intersection(&ar)).cloned().collect::<BTreeSet<_>>();
        let effectful=|v:&Value|["hasCall","hasMutation","unknownEffects","truncated"].iter().any(|k|v[*k]==true);
        let reason=if !overlap.is_empty(){"syntactic_read_write_overlap"}else if effectful(a)||effectful(b){"potential_effect_order_change"}else{"no_explicit_effect_observed"};
        if reason!="no_explicit_effect_observed"{risky+=1;}
        if rows.len()<32{rows.push(json!({"oldArgumentIndices":[i,j],"newSlots":[new_index[i],new_index[j]],"reason":reason,"overlappingLabels":overlap}));}
    }}
    json!({"status":if risky>0{"review_required"}else if pairs>0{"no_explicit_effect_observed"}else{"no_inversion_observed"},
        "invertedPairs":pairs,"riskyPairs":risky,"omitted":pairs-rows.len(),"items":rows,
        "complete":false,"coverage":"Hypothetical positional permutation only, even for opaque arguments. Bare slot labels are syntactic, not alias or binding identities. Calls, operators, unknown forms and truncation require review. No purity or runtime evaluation order proof."})
}
// Restricted AST literal identity for signature correspondence checks.
 // Do not infer a value from a source spelling or an effect classification.
fn signature_literal(e:&Expression)->Value{
    let Expression::Base{term,follow}=e else{return Value::Null;};
    if !follow.is_empty(){return Value::Null;}
    match &term.elem{
        Term::Int(n)=>json!({"kind":"int","value":n.to_string()}),
        Term::Float(n)=>json!({"kind":"float","value":n.to_string()}),
        Term::Null=>json!({"kind":"null"}),
        _=>Value::Null,
    }
}
fn boundary_details(target:Option<ProcRef<'_>>,args:Option<&[Expression]>,kind:&str,location:dm::Location)->Value{
    let params:Vec<String>=target.map(|p|p.get().parameters.iter().take(MAX_BOUNDARY_ARGS).map(|v|v.name.to_string()).collect()).unwrap_or_default();
    let parameter_count=target.map(|p|p.get().parameters.len());
    let argument_count=args.map(|v|v.len());
    let mut summaries=Vec::new();
    let mut simple=true;
    if let Some(args)=args{
        for (i,e) in args.iter().take(MAX_BOUNDARY_ARGS).enumerate(){
            let (inputs,opaque,truncated)=expression_inputs(e,location);
            // Conservatively exclude named assignments, nested calls
            // (including arglist expansion) and other opaque syntax.
            simple&=!opaque&&!truncated&&!matches!(e,Expression::AssignOp{..});
            let label=named_argument_label(e).map(|(name,l)|json!({"name":name,"line":l.line,"column":l.column,
                "sameFileAsCall":l.file==location.file,
                "parameterIndices":params.iter().enumerate().filter_map(|(i,p)|(p==name).then_some(i)).collect::<Vec<_>>(),
                "resolution":"syntactic_candidate"}));
            summaries.push(json!({"index":i,"inputs":inputs,"opaque":opaque,"inputsTruncated":truncated,"namedLabel":label,"effects":argument_effects(e),"literalValue":signature_literal(e)}));
        }
    }
    let status=if target.is_none(){"unresolved_target"}
        else if args.is_none(){"unmodeled_arguments"}
        else if matches!(kind,"parent"|"self")&&argument_count==Some(0){"implicit_arguments"}
        else if target.is_some_and(|p|p.is_varargs()){"varargs_target"}
        else if argument_count.unwrap_or(0)>MAX_BOUNDARY_ARGS||parameter_count.unwrap_or(0)>MAX_BOUNDARY_ARGS{"capacity"}
        else if !simple{"opaque_arguments"}
        else if argument_count.unwrap_or(0)>params.len(){"extra_arguments"}
        else if params.iter().collect::<BTreeSet<_>>().len()!=params.len(){"ambiguous_parameters"}
        else{"positional_candidate"};
    let mut return_projection=json!({"status":"unsupported"});
    if status=="positional_candidate"{
        for (i,row) in summaries.iter_mut().enumerate(){row["parameter"]=json!({"index":i,"name":params[i]});}
        if let Some(p)=target{
            if let Some(code)=&p.get().code{
                if code.len()==1{
                    if let Statement::Return(Some(e))=&code[0].elem{
                        let mut inputs=BTreeSet::new();let mut budget=128;
                        if direct_return_inputs(e,&params,&mut inputs,0,&mut budget){
                            let omitted:Vec<_>=inputs.iter().copied().filter(|&i|i>=summaries.len()).collect();
                            let mut caller_inputs=BTreeSet::<String>::new();
                            for &i in &inputs{
                                if let Some(row)=summaries.get(i){
                                    if let Some(labels)=row["inputs"].as_array(){
                                        for label in labels{if let Some(label)=label.as_str(){caller_inputs.insert(label.to_owned());}}
                                    }
                                }
                            }
                            return_projection=json!({"status":if omitted.is_empty(){"direct_parameter_expression"}else{"omitted_parameter_dependency"},
                                "parameterIndices":inputs,"providedArgumentInputs":caller_inputs,"omittedParameterIndices":omitted});
                        }
                    }
                }
            }
        }
    }
    json!({"mappingStatus":status,"argumentCount":argument_count,"parameterCount":parameter_count,
        "arguments":summaries,"argumentsTruncated":argument_count.is_some_and(|n|n>MAX_BOUNDARY_ARGS),
        "parameters":params,"parametersTruncated":parameter_count.is_some_and(|n|n>MAX_BOUNDARY_ARGS),
        "omittedParameters":if status=="positional_candidate"{json!(&params[argument_count.unwrap_or(0)..])}else{Value::Null},
        "returnDependency":return_projection})
}
// Optional bounded type-path collector. It reuses the ordinary AST visitor
// but does not collect calls or infer dynamic type expressions.
struct TypePathCollector {
    source:String,destination:String,remaining:usize,truncated:bool,
    rows:Vec<Value>,bytes:usize,total:usize,counts:BTreeMap<&'static str,usize>,
    unresolved:usize,relative_paths:usize,
}
impl TypePathCollector {
    fn step(&mut self)->bool{
        if self.remaining==0{self.truncated=true;return false;}
        self.remaining-=1;true
    }
    fn record(&mut self,ctx:&dm::Context,tree:&ObjectTree,proc:ProcRef<'_>,
        kind:&'static str,path:String,name:Option<&str>,at:dm::Location){
        if !path.starts_with('/'){self.relative_paths+=1;return;}
        if !super::within_move_path(&path,&self.source){return;}
        self.total+=1;*self.counts.entry(kind).or_default()+=1;
        let resolved=tree.find(&path).is_some();
        if !resolved{self.unresolved+=1;}
        let projected=format!("{}{}",self.destination,&path[self.source.len()..]);
        let declaring=proc.ty();
        let owner=declaring.path.as_str();
        let physical=!at.is_builtins()&&at.file!=dm::FileId::UNKNOWN;
        let row=json!({"kind":kind,"procedure":Key::of(proc).value(),"name":name,
            "location":if physical{Some(loc(ctx,at))}else{None},
            "referencedPath":path,"projectedPath":projected,"targetResolved":resolved,
            "externalOwner":!super::within_move_path(owner,&self.source),"requiresReview":true});
        let size=row.to_string().len();
        if self.rows.len()<8192&&self.bytes+size<=2*1024*1024{self.bytes+=size;self.rows.push(row);}
        else{self.truncated=true;}
    }
}
// Trial-only bounded traversal. No changes to the ordinary call index.
struct BindingProbe {
    remaining:usize,
    fields:Vec<Value>,
}
struct Visitor<'a> {
    tree: &'a ObjectTree,
    proc: ProcRef<'a>,
    sites: Vec<Site>,
    resource_literals: Option<Vec<(String,dm::Location)>>,
    type_paths:Option<(&'a dm::Context,TypePathCollector)>,
    accesses:Option<AccessCollector>,
    flow:Option<FlowCollector>,
    boundaries:Option<BoundaryCollector>,
    scopes: Vec<BTreeMap<String, Option<TypeRef<'a>>>>,
    binding_probe:Option<BindingProbe>,
    async_depth:usize,
}
impl<'a> Visitor<'a> {
    fn declared(&self, var_type:&VarType)->Option<TypeRef<'a>> {
        if var_type.type_path.is_empty(){return None;}
        self.tree.type_by_path(var_type.type_path.iter())
    }
    fn return_type(&self,p:Option<ProcRef<'a>>)->Option<TypeRef<'a>>{
        let d=p?.get_declaration()?;
        match &d.return_type {
            ProcReturnType::TypePath(path) if !path.is_empty()=>self.tree.type_by_path(path.iter()),
            _=>None,
        }
    }
    fn field_type(&self,ty:TypeRef<'a>,name:&str)->Option<TypeRef<'a>>{
        let d=ty.get_var_declaration(name)?;
        self.declared(&d.var_type)
    }
    fn identifier(&self,name:&str)->Option<TypeRef<'a>>{
        if name=="src" && !self.proc.ty().is_root(){return Some(self.proc.ty());}
        for scope in self.scopes.iter().rev(){
            // An untyped local shadows a field just as a typed local does.
            if let Some(ty)=scope.get(name){return *ty;}
        }
        // If a member exists but is untyped, do not fall through to a global
        // variable with the same name.
        if let Some(d)=self.proc.ty().get_var_declaration(name){return self.declared(&d.var_type);}
        self.field_type(self.tree.root(),name)
    }
    fn enter(&mut self){self.scopes.push(BTreeMap::new());}
    fn leave(&mut self){self.scopes.pop();}
    fn bind(&mut self,name:&str,var_type:Option<&VarType>){
        let ty=var_type.and_then(|v|self.declared(v));
        self.scopes.last_mut().expect("scope").insert(name.to_owned(),ty);
    }
    fn type_step(&mut self)->bool{
        if let Some(probe)=&mut self.binding_probe{
            if probe.remaining==0{return false;}
            probe.remaining-=1;
        }
        self.type_paths.as_mut().map_or(true,|(_,c)|c.step())
    }
    fn binding_field(&mut self,name:&str,kind:&str,mode:&str,receiver:Option<TypeRef<'a>>,lexical:bool){
        let Some(probe)=self.binding_probe.as_mut()else{return;};
        if probe.fields.len()>=8192{probe.remaining=0;return;}
        let owner=|t:TypeRef<'_>|if t.is_root(){"/".to_owned()}else{t.path.clone()};
        let mut value_owner=None;let mut declaration_owner=None;
        let mut current=receiver;
        for _ in 0..128{
            let Some(t)=current else{break;};
            if let Some(v)=t.vars.get(name){
                if value_owner.is_none(){value_owner=Some(owner(t));}
                if v.declaration.is_some(){declaration_owner=Some(owner(t));break;}
            }
            current=t.parent_type();
        }
        let status=if lexical{"lexical_candidate"}else if declaration_owner.is_some(){"static_candidate"}else{"unresolved"};
        let row=json!({"name":name,"kind":kind,"mode":mode,"resolution":status,
            "receiverType":receiver.map(owner),"valueOwner":value_owner,"declarationOwner":declaration_owner});
        self.binding_probe.as_mut().expect("binding probe").fields.push(row);
    }
    fn type_path(&mut self,kind:&'static str,path:String,name:Option<&str>,at:dm::Location){
        if let Some((ctx,c))=&mut self.type_paths{c.record(ctx,self.tree,self.proc,kind,path,name,at);}
    }
    fn local_type(&mut self,kind:&'static str,name:&str,v:&VarType,at:dm::Location){
        if self.type_paths.is_some()&&!v.type_path.is_empty(){
            self.type_path(kind,format!("/{}",v.type_path.iter().map(|p|p.as_str()).collect::<Vec<_>>().join("/")),Some(name),at);
        }
    }
    fn var(&mut self,v:&dm::ast::VarStatement,at:dm::Location){
        self.local_type("local_type",&v.name,&v.var_type,at);
        self.opt(v.value.as_ref());
        self.bind(&v.name,Some(&v.var_type));
    }
    fn add(&mut self, location:dm::Location,name:&str,kind:&'static str,resolution:&'static str,target:Option<ProcRef<'a>>,args:Option<&[Expression]>) {
        self.add_typed(location,name,kind,resolution,target,None,args);
    }
    fn add_typed(&mut self,location:dm::Location,name:&str,kind:&'static str,resolution:&'static str,target:Option<ProcRef<'a>>,receiver:Option<TypeRef<'a>>,args:Option<&[Expression]>) {
        if self.resource_literals.is_some()||self.accesses.is_some()||self.flow.is_some()||self.type_paths.is_some(){return;}
        if let Some(probe)=&mut self.binding_probe{
            if self.sites.len()>=8192{probe.remaining=0;return;}
        }
        let site=Site {location,name:name.to_owned(),kind,
            resolution:if target.is_some(){resolution}else{"unresolved"},
            target:target.map(Key::of),receiver_type:receiver.map(|ty|ty.path.clone()),
            async_execution:self.async_depth>0};
        if let Some(b)=&mut self.boundaries{
            if b.rows.len()>=MAX_BOUNDARIES{b.truncated=true;return;}
            b.rows.push((site,boundary_details(target,args,kind,location)));
        }else{self.sites.push(site);}
    }
    fn args(&mut self,args:&[Expression]) {for e in args {
        // Named arguments and associative list entries share assignment AST
        // syntax; never treat their key/name as a variable-slot write.
        if self.accesses.is_some()||self.flow.is_some()||self.binding_probe.is_some(){
            if let Expression::AssignOp{op:AssignOp::Assign,lhs,rhs}=e{
                // Named/associative labels are not proven field references.
                if self.binding_probe.is_none()||named_argument_label(e).is_none(){self.expr_mode(lhs,"unknown");}
                self.expr(rhs);continue;
            }
        }
        self.expr(e);
    }}
    fn opt(&mut self,e:Option<&Expression>) {if let Some(e)=e {self.expr(e);}}
    fn block(&mut self,b:&Block) {
        self.enter();
        for s in b.iter(){
            if let Some(flow)=&mut self.flow{
                match &s.elem{
                    Statement::Var(v)=>{if let Some(e)=&v.value{flow.record(s.location,"initializer",Some(v.name.to_string()),"=".into(),e,false,self.async_depth>0);}}
                    Statement::Vars(vars)=>{for v in vars{if let Some(e)=&v.value{flow.record(s.location,"initializer",Some(v.name.to_string()),"=".into(),e,false,self.async_depth>0);}}}
                    Statement::Return(Some(e))=>flow.record(s.location,"return",None,"return".into(),e,false,self.async_depth>0),
                    _=>{}
                }
            }
            if !self.type_step(){break;}
            self.statement(&s.elem,s.location);
        }
        self.leave();
    }
    fn statement(&mut self,s:&Statement,at:dm::Location) {
        if !self.type_step(){return;}
        match s {
            Statement::Expr(e)|Statement::Throw(e)|Statement::Del(e)=>{self.expr(e);},
            Statement::Return(e)|Statement::Crash(e)=>self.opt(e.as_ref()),
            Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{self.expr(&condition.elem);self.block(block);}
            Statement::If{arms,else_arm}=>{for (c,b) in arms {self.expr(&c.elem);self.block(b);}if let Some(b)=else_arm{self.block(b);}}
            Statement::ForInfinite{block}|Statement::Label{block,..}=>self.block(block),
            Statement::ForLoop{init,test,inc,block}=>{self.enter();if let Some(s)=init{self.statement(s,at);}self.opt(test.as_deref());if let Some(s)=inc{self.statement(s,at);}self.block(block);self.leave();}
            Statement::ForList(s)=>{self.opt(s.in_list.as_ref());self.enter();if let Some(v)=&s.var_type{self.local_type("loop_local_type",&s.name,v,at);self.bind(&s.name,Some(v));}self.block(&s.block);self.leave();}
            Statement::ForKeyValue(s)=>{self.opt(s.in_list.as_ref());self.enter();if let Some(v)=&s.var_type{self.local_type("loop_local_type",&s.key,v,at);self.bind(&s.key,Some(v));}self.bind(&s.value,None);self.block(&s.block);self.leave();}
            Statement::ForRange(s)=>{self.expr(&s.start);self.expr(&s.end);self.opt(s.step.as_ref());self.enter();if let Some(v)=&s.var_type{self.local_type("loop_local_type",&s.name,v,at);self.bind(&s.name,Some(v));}self.block(&s.block);self.leave();}
            Statement::Var(s)=>self.var(s,at),
            Statement::Vars(vars)=>{for v in vars{if !self.type_step(){break;}self.var(v,at);}}
            Statement::Setting{value,..}=>{self.expr(value);},
            Statement::Spawn{delay,block}=>{
                self.opt(delay.as_ref());
                self.async_depth+=1;
                self.block(block);
                self.async_depth-=1;
            }
            Statement::Switch{input,cases,default}=>{self.expr(input);for (cs,b) in cases.iter(){for c in &cs.elem {match c{Case::Exact(e)=>{self.expr(e);},Case::Range(a,b)=>{self.expr(a);self.expr(b);}}}self.block(b);}if let Some(b)=default{self.block(b);}}
            Statement::TryCatch{try_block,catch_block,catch_params}=>{self.block(try_block);self.enter();for param in catch_params.iter(){if let Some((name,path))=param.as_slice().split_last(){let path=if path.first().is_some_and(|p|p.as_str()=="var"){&path[1..]}else{path};let var_type:VarType=path.iter().cloned().collect();self.local_type("catch_local_type",name,&var_type,at);self.bind(name,Some(&var_type));}}self.block(catch_block);self.leave();}
            Statement::Continue(_)|Statement::Break(_)|Statement::Goto(_)=>{}
        }
    }
    fn expr(&mut self,e:&Expression)->Option<TypeRef<'a>> {self.expr_mode(e,"read")}
    fn expr_mode(&mut self,e:&Expression,mode:&'static str)->Option<TypeRef<'a>> {
        if !self.type_step(){return None;}
        match e {
            Expression::BinaryOp{lhs,rhs,..}=>{self.expr(lhs);self.expr(rhs);None}
            Expression::AssignOp{op,lhs,rhs}=>{
                if let Some(flow)=&mut self.flow{
                    let slot=flow_slot(lhs);
                    let location=slot.as_ref().map(|(_,at)|*at).unwrap_or(self.proc.get().location);
                    flow.record(location,"assignment",slot.map(|(name,_)|name),op.to_string(),rhs,*op!=AssignOp::Assign,self.async_depth>0);
                }
                let access=match op{AssignOp::Assign=>"write",AssignOp::AssignInto=>"unknown",_=>"read_write"};
                self.expr_mode(lhs,access);self.expr(rhs);None
            }
            Expression::TernaryOp{cond,if_,else_}=>{
                self.expr(cond);let a=self.expr_mode(if_,if mode=="read"{"read"}else{"unknown"});let b=self.expr_mode(else_,if mode=="read"{"read"}else{"unknown"});
                if a==b{a}else{None}
            }
            Expression::Base{term,follow}=>{
                let at=term.location;
                let mut receiver=None;
                // Follows are in evaluation order. The last non-unary
                // follow owns the slot; earlier receivers are reads.
                let terminal=follow.iter().rposition(|f|!matches!(&f.elem,Follow::Unary(_)));
                let mut slot_mode=mode;
                for f in follow.iter().skip(terminal.map_or(0,|i|i+1)).rev(){
                    if let Follow::Unary(op)=&f.elem{
                        slot_mode=match op{
                            UnaryOp::PreIncr|UnaryOp::PostIncr|UnaryOp::PreDecr|UnaryOp::PostDecr if slot_mode!="unknown"=>"read_write",
                            UnaryOp::Reference|UnaryOp::Dereference=>"unknown",
                            _=>if slot_mode=="read"{"read"}else{"unknown"},
                        };
                    }
                }
                let base_mode=if terminal.is_none(){slot_mode}else{"read"};
                match &term.elem {
                    Term::Call(name,args)=>{
                        let target=self.proc.ty().get_proc(name).or_else(||self.tree.root().get_proc(name));
                        let resolution=if target.is_some_and(|p|p.ty().is_root()){"exact"}else{"static_candidate"};
                        self.add_typed(at,name,"unqualified",resolution,target,if resolution=="static_candidate"{Some(self.proc.ty())}else{None},Some(args));self.args(args);
                        receiver=self.return_type(target);
                    }
                    Term::GlobalCall(name,args)=>{
                        let target=self.tree.root().get_proc(name);
                        self.add(at,name,"global","exact",target,Some(args));self.args(args);
                        receiver=self.return_type(target);
                    }
                    Term::SelfCall(args)=>{let p=self.proc;self.add(at,p.name(),"self","exact",Some(p),Some(args));self.args(args);receiver=self.return_type(Some(p));}
                    Term::ParentCall(args)=>{let p=self.proc;let target=p.parent_proc();self.add(at,p.name(),"parent","exact",target,Some(args));self.args(args);receiver=self.return_type(target);}
                    Term::Ident(id)=>{
                        if let Some(c)=&mut self.accesses{c.record(at,false,id.as_str(),base_mode);}
                        if self.binding_probe.is_some()&&!matches!(id.as_str(),"src"|"usr"|"global"|"args"|"world"){
                            let lexical=self.scopes.iter().rev().any(|scope|scope.contains_key(id.as_str()));
                            let ty=self.proc.ty();
                            let selected=if lexical{None}else if ty.get_var_declaration(id).is_some(){Some(ty)}
                                else if self.tree.root().get_var_declaration(id).is_some(){Some(self.tree.root())}else{None};
                            self.binding_field(id,"unqualified",base_mode,selected,lexical);
                        }
                        receiver=self.identifier(id);
                    }
                    Term::GlobalIdent(id)=>{
                        if let Some(c)=&mut self.accesses{c.record(at,false,id.as_str(),base_mode);}
                        self.binding_field(id,"global",base_mode,Some(self.tree.root()),false);
                        receiver=self.field_type(self.tree.root(),id);
                    }
                    Term::Expr(e)=>{receiver=self.expr_mode(e,base_mode);}
                    Term::Prefab(p)=>{if self.type_paths.is_some(){self.type_path("type_expression",p.path.to_string(),None,at);}for (_,v) in p.vars.iter(){self.expr(v);}}
                    Term::InterpString(_,parts)=>{for (e,_) in parts.iter(){self.opt(e.as_ref());}}
                    Term::NewPrefab{prefab,args}=>{
                        let path=prefab.path.to_string();
                        if self.type_paths.is_some(){self.type_path("constructor_type",path.clone(),None,at);}
                        receiver=self.tree.find(&path);
                        let target=receiver.and_then(|t|t.get_proc("New"));
                        self.add_typed(at,"New","constructor","static_candidate",target,receiver,None);
                        for (_,v) in prefab.vars.iter(){self.expr(v);}
                        if let Some(args)=args{self.args(args);}
                    }
                    Term::NewImplicit{args}|Term::NewMiniExpr{args,..}=>{self.add(at,"New","constructor","unresolved",None,None);if let Some(args)=args{self.args(args);}}
                    Term::List(args)=>{self.args(args);receiver=self.tree.find("/list");}
                    Term::Input{args,in_list,..}|Term::Locate{args,in_list}=>{self.args(args);self.opt(in_list.as_deref());}
                    Term::Pick(args)=>{for (w,e) in args.iter(){self.opt(w.as_ref());self.expr(e);}}
                    Term::DynamicCall(a,b)=>{self.add(at,"call","dynamic","unresolved",None,None);self.args(a);self.args(b);}
                    Term::ExternalCall{library,function,args}=>{self.add(at,"call_ext","external","unresolved",None,Some(args));self.opt(library.as_deref());self.expr(function);self.args(args);}
                    Term::Resource(path)=>{if let Some(items)=&mut self.resource_literals{items.push((path.clone(),at));}}
                    Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::As(_)|Term::__PROC__|Term::__TYPE__|Term::__IMPLIED_TYPE__=>{}
                }
                for (i,f) in follow.iter().enumerate(){
                    if self.binding_probe.is_some()&&!self.type_step(){break;}
                    let global=i==0 && matches!(&term.elem,Term::Ident(id) if id.as_str()=="global");
                    match &f.elem {
                        Follow::Index(_,e)=>{self.expr(e);receiver=None;}
                        Follow::Field(access,name)=>{
                            let checked=matches!(access,PropertyAccessKind::Dot|PropertyAccessKind::SafeDot);
                            if let Some(c)=&mut self.accesses{
                                c.record(f.location,true,name.as_str(),if !checked{"unknown"}else if terminal==Some(i){slot_mode}else{"read"});
                            }
                            if self.binding_probe.is_some(){
                                let selected=if !checked{None}else if global{Some(self.tree.root())}else{receiver};
                                self.binding_field(name,if global{"global"}else{"member"},if !checked{"unknown"}else if terminal==Some(i){slot_mode}else{"read"},selected,false);
                            }
                            receiver=if !checked{None}else if global{self.field_type(self.tree.root(),name)}
                                else{receiver.and_then(|ty|self.field_type(ty,name))};
                        }
                        Follow::Call(access,name,args)=>{
                            let checked=matches!(access,PropertyAccessKind::Dot|PropertyAccessKind::SafeDot);
                            let src=i==0 && matches!(&term.elem,Term::Ident(id) if id.as_str()=="src");
                            let (kind,target)=if !checked{("member",None)}
                                else if global{("global",self.tree.root().get_proc(name))}
                                else{(if src{"src"}else{"member"},receiver.and_then(|ty|ty.get_proc(name)))};
                            self.add_typed(f.location,name,kind,if kind=="global"{"exact"}else{"static_candidate"},target,
                                if checked && !global{receiver}else{None},Some(args));
                            self.args(args);
                            receiver=self.return_type(target);
                        }
                        Follow::StaticField(name)=>{
                            if let Some(c)=&mut self.accesses{c.record(f.location,true,name.as_str(),if terminal==Some(i){slot_mode}else{"read"});}
                            self.binding_field(name,"static_field","unknown",None,false);
                            receiver=None;
                        }
                        Follow::Unary(_)|Follow::ProcReference(_)=>{receiver=None;}
                    }
                }
                receiver
            }
        }
    }
}
pub(super) fn type_move_expressions(ctx:&dm::Context,tree:&ObjectTree,source:&str,destination:&str,offset:usize,limit:usize)->Value{
    let mut collector=TypePathCollector{source:source.into(),destination:destination.into(),remaining:1_000_000,
        truncated:false,rows:Vec::new(),bytes:0,total:0,counts:BTreeMap::new(),unresolved:0,relative_paths:0};
    let mut procedures=0usize;
    'types: for ty in tree.iter_types(){
        if !collector.step(){break;}
        for p in ty.iter_self_procs(){
            if !collector.step(){break 'types;}
            if p.get().location.is_builtins(){continue;}
            procedures+=1;
            let mut v=Visitor{tree,proc:p,sites:Vec::new(),resource_literals:None,type_paths:Some((ctx,collector)),
                accesses:None,flow:None,boundaries:None,scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
            for param in p.get().parameters.iter(){
                if !v.type_step(){break;}
                v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());
                v.bind(&param.name,Some(&param.var_type));
            }
            if let Some(code)=&p.get().code{v.block(code);}
            collector=v.type_paths.take().expect("type path collector").1;
            if collector.remaining==0{collector.truncated=true;break 'types;}
        }
    }
    collector.rows.sort_by(|a,b|a["location"]["file"].as_str().cmp(&b["location"]["file"].as_str())
        .then_with(||a["location"]["line"].as_u64().cmp(&b["location"]["line"].as_u64()))
        .then_with(||a["location"]["column"].as_u64().cmp(&b["location"]["column"].as_u64()))
        .then_with(||a["kind"].as_str().cmp(&b["kind"].as_str()))
        .then_with(||a["referencedPath"].as_str().cmp(&b["referencedPath"].as_str())));
    let retained=collector.rows.len();
    let mut references=page(collector.rows,offset,limit);
    references["totalObserved"]=json!(collector.total);
    references["omittedByInventoryCap"]=json!(collector.total-retained);
    json!({"status":"review_required","sourcePath":source,"destinationPath":destination,
        "references":references,"kindCounts":collector.counts,"unresolvedTargets":collector.unresolved,
        "relativePathsSkipped":collector.relative_paths,"proceduresInspected":procedures,
        "work":1_000_000-collector.remaining,"scanLimited":collector.truncated,
        "complete":false,"writesPerformed":false,"safeToApply":false,
        "coverage":"Bounded procedure AST traversal of local declaration type paths, explicit absolute prefab expressions and new prefab constructors, including parameter defaults and constraints. Statement locations may be approximate. Field initializers, relative paths, implicit/dynamic construction, macro origin and maps are not covered. No editable source ranges."})
}
// Compare traversal-order candidate bindings, not physical coordinates
// (path replacement or a parent insertion shifts those coordinates).
pub(super) fn type_move_body_bindings<'a>(tree:&'a ObjectTree,p:ProcRef<'a>,
    project:&impl Fn(&str)->String,remaining:&mut usize)->Result<Value,String>{
    let mut v=Visitor{tree,proc:p,sites:Vec::new(),resource_literals:None,type_paths:None,
        accesses:None,flow:None,boundaries:None,scopes:vec![BTreeMap::new()],
        binding_probe:Some(BindingProbe{remaining:*remaining,fields:Vec::new()}),async_depth:0};
    for param in p.get().parameters.iter(){
        if !v.type_step(){break;}
        v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());
        v.bind(&param.name,Some(&param.var_type));
    }
    if let Some(code)=&p.get().code{v.block(code);}
    let mut probe=v.binding_probe.take().expect("binding probe");
    *remaining=probe.remaining;
    if *remaining==0||v.sites.len()>8192||probe.fields.len()>8192{
        return Err("Type move body binding scan capacity exceeded".into());
    }
    let path=|s:&str|project(if s.is_empty(){"/"}else{s});
    let calls=v.sites.into_iter().map(|site|json!({
        "name":site.name,"kind":site.kind,"resolution":site.resolution,
        "receiverType":site.receiver_type.as_deref().map(path),
        "target":site.target.map(|t|{
            let owner=path(&t.owner);
            json!({"owner":owner,"name":t.name,"definitionIndex":t.index,
                "symbolId":super::position_index::proc_id(&owner,&t.name,t.index)})
        })
    })).collect::<Vec<_>>();
    for field in &mut probe.fields{
        for key in ["receiverType","valueOwner","declarationOwner"]{
            if let Some(old)=field[key].as_str(){field[key]=json!(path(old));}
        }
    }
    Ok(json!({"calls":calls,"fields":probe.fields}))
}
fn sites<'a>(tree:&'a ObjectTree,p:ProcRef<'a>)->Vec<Site>{
    let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,accesses:None,flow:None,boundaries:None,scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
    for param in p.get().parameters.iter(){
        v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());
        v.bind(&param.name,Some(&param.var_type));
    }
    if let Some(code)=&p.get().code {v.block(code);}
    v.sites
}
pub(super) fn resource_literals<'a>(tree:&'a ObjectTree,p:ProcRef<'a>)->Vec<(String,dm::Location)>{
    let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:Some(Vec::new()),accesses:None,flow:None,boundaries:None,scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
    for param in p.get().parameters.iter(){
        v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());
        v.bind(&param.name,Some(&param.var_type));
    }
    if let Some(code)=&p.get().code {v.block(code);}
    v.resource_literals.unwrap_or_default()
}
fn build_file_accesses(tree:&ObjectTree,file:dm::FileId)->AccessCollector{
    let mut result=AccessCollector{file:Some(file),..Default::default()};
    'types: for ty in tree.iter_types(){for p in ty.iter_self_procs(){
        if p.get().location.file!=file{continue;}
        let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,
            accesses:Some(result),flow:None,boundaries:None,scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
        for param in p.get().parameters.iter(){
            v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());v.bind(&param.name,Some(&param.var_type));
        }
        if let Some(code)=&p.get().code{v.block(code);}
        result=v.accesses.take().expect("access collector");
        if result.truncated{break 'types;}
    }}
    result
}
fn data_flow(ctx:&dm::Context,tree:&ObjectTree,p:ProcRef,offset:usize,limit:usize)->Value{
    let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,accesses:None,
        flow:Some(FlowCollector::default()),boundaries:None,scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
    if let Some(code)=&p.get().code{v.block(code);}
    let flow=v.flow.take().expect("flow collector");
    let incomplete=flow.truncated||flow.sites.iter().any(|s|s.opaque||s.truncated);
    json!({"procedure":Key::of(p).value(),"hasBody":p.get().code.is_some(),"events":page(flow.sites.iter().map(|s|s.value(ctx)).collect(),offset,limit),
        "truncated":flow.truncated,"containsOpaqueOrTruncatedInputs":incomplete,"complete":false,
        "maxEvents":MAX_FLOW_EVENTS,"coverage":"Syntactic RHS dependencies, local initializers, explicit assignments and returns in a single parsed procedure. Compound assignments include destination as an input. Names are not resolved binding identities. No CFG, reaching definitions, alias analysis, implicit writes, parameter defaults, loop initializer inventory or interprocedural propagation. Complex destinations and opaque expressions require review."})
}
fn interprocedural(ctx:&dm::Context,tree:&ObjectTree,p:ProcRef,offset:usize,limit:usize)->Value{
    let key=Key::of(p);
    let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,accesses:None,flow:None,
        boundaries:Some(BoundaryCollector::default()),scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
    // Only the body is visited; parameter default calls are excluded.
    for param in p.get().parameters.iter(){v.bind(&param.name,Some(&param.var_type));}
    if let Some(code)=&p.get().code{v.block(code);}
    let b=v.boundaries.take().expect("boundary collector");
    let rows=b.rows.iter().map(|(site,details)|{
        let mut row=site.value(ctx,&key);
        row["boundary"]=details.clone();
        row
    }).collect();
    json!({"procedure":key.value(),"hasBody":p.get().code.is_some(),"complete":false,
        "truncated":b.truncated,"maxCallSites":MAX_BOUNDARIES,"maxArguments":MAX_BOUNDARY_ARGS,
        "calls":page(rows,offset,limit),
        "coverage":"One-hop syntactic argument-to-parameter candidates and single-return scalar parameter expression dependencies in the statically selected callee. Body calls only; no default evaluation, named/expanded argument resolution, implicit parent/self argument forwarding, constructor mapping, runtime dispatch guarantee, semantic caller binding IDs, side-effect or transitive propagation. Unresolved and opaque cases are explicit."})
}
// On-demand parameter-dependency summaries. No shared mutable cache or
// project-wide scan: a query owns its memo, active stack and budgets.
const MAX_SUMMARY_PROCS:usize=64;
const MAX_SUMMARY_DEPTH:usize=8;
const MAX_SUMMARY_STMTS:usize=64;
const MAX_SUMMARY_LOCALS:usize=64;
const MAX_SUMMARY_EXPR:usize=8192;
const MAX_SUMMARY_BLOCK_DEPTH:usize=16;
const MAX_SUMMARY_LOOP_ITERATIONS:usize=32;
const MAX_SUMMARY_RECURSION_ROUNDS:usize=32;
struct SummaryExit{values:BTreeMap<String,u32>,control:u32}
impl SummaryExit{
    fn merge(target:&mut Option<Self>,source:Self){
        if let Some(current)=target{
            current.control|=source.control;
            for (name,mask) in source.values{*current.values.entry(name).or_default()|=mask;}
        }else{*target=Some(source);}
    }
    fn join_bindings(&self,target:&mut BTreeMap<String,u32>,include_control:bool){
        for (name,mask) in target.iter_mut(){
            if let Some(value)=self.values.get(name){
                // A jump's selection mask taints bindings that already
                // depend on one of its predicates. Unrelated untouched
                // bindings keep their exact value dependencies so a
                // definite overwrite after the loop only retains its RHS.
                let taint=include_control.then_some(self.control)
                    .filter(|control| *control!=0&&(*value&*control)!=0).unwrap_or(0);
                *mask|=*value|taint;
            }
        }
    }
}
#[derive(Clone)]
struct SummaryThrow{values:BTreeMap<String,u32>,control:u32,value:u32}
impl SummaryThrow{
    fn merge(target:&mut Option<Self>,mut source:Self,visible:Option<&BTreeMap<String,u32>>){
        if let Some(visible)=visible{
            source.values.retain(|name,_|visible.contains_key(name));
        }
        if let Some(current)=target{
            current.control|=source.control;
            current.value|=source.value;
            for (name,mask) in source.values{*current.values.entry(name).or_default()|=mask;}
        }else{*target=Some(source);}
    }
}
struct SummaryBlock{returns:u32,return_control:u32,falls_through:bool,may_return:bool,control:u32,
    breaks:Option<SummaryExit>,continues:Option<SummaryExit>,
    throws:Option<SummaryThrow>,may_crash:bool}
#[derive(Clone,Copy,Default,PartialEq,Eq)]
struct SummaryChannels{
    normal:bool,
    return_mask:u32,
    return_control_mask:u32,
    throw:bool,
    throw_mask:u32,
    throw_control_mask:u32,
    crash:bool,
}
impl SummaryChannels{
    fn bottom()->Self{Self::default()}
    fn unconditionally_complete(&self)->bool{self.normal&&!self.crash&&!self.throw}
    fn join_monotone(self,previous:Self)->Self{
        Self{
            normal:self.normal||previous.normal,
            return_mask:self.return_mask|previous.return_mask,
            return_control_mask:self.return_control_mask|previous.return_control_mask,
            throw:self.throw||previous.throw,
            throw_mask:self.throw_mask|previous.throw_mask,
            throw_control_mask:self.throw_control_mask|previous.throw_control_mask,
            crash:self.crash||previous.crash,
        }
    }
}
#[derive(Clone)]
struct ExprOutcome{
    value:u32,
    normal:bool,
    throws:Option<SummaryThrow>,
    crash:bool,
    selection:u32,
}
impl ExprOutcome{
    fn pure(value:u32)->Self{Self{value,normal:true,throws:None,crash:false,selection:0}}
    fn unconditionally_normal(&self)->bool{
        self.normal&&!self.crash&&self.throws.is_none()&&self.selection==0
    }
}
#[derive(Clone)]
struct ProcedureSummary{
    params:Vec<String>,
    parameter_count:usize,
    result:Result<SummaryChannels,&'static str>,
    calls:BTreeSet<Key>,
}
impl ProcedureSummary{
    fn value(&self,key:&Key)->Value{
        let indices=|mask:u32| (0..self.params.len()).filter(|&i|mask&(1u32<<i)!=0).collect::<Vec<_>>();
        let (status,reason,return_indices,throw_indices,channels)=match self.result{
            Ok(found)=>{
                let observed=|value:bool|if value{"observed"}else{"not_observed"};
                ("analyzed",None,Some(indices(found.return_mask)),Some(indices(found.throw_mask)),json!({
                    "normalReturn":{"status":observed(found.normal),"parameterIndices":indices(found.return_mask)},
                    "explicitThrow":{"status":observed(found.throw),"parameterIndices":indices(found.throw_mask),
                        "selectionParameterIndices":indices(found.throw_control_mask)},
                    "crash":{"status":observed(found.crash)},
                    "unknownExceptional":{"status":"unmodeled","possible":true,
                        "reason":"Implicit runtime exceptions, dynamic dispatch and unmodeled effects are outside this summary."}
                }))
            }
            Err(reason)=>{
                let unsupported=||json!({"status":"unsupported","parameterIndices":null});
                ("unsupported",Some(reason),None,None,json!({
                    "normalReturn":unsupported(),
                    "explicitThrow":{"status":"unsupported","parameterIndices":null,"selectionParameterIndices":null},
                    "crash":{"status":"unsupported"},
                    "unknownExceptional":{"status":"unmodeled","possible":true}
                }))
            }
        };
        json!({"procedure":key.value(),"status":status,"reason":reason,
            "parameters":self.params,"parameterCount":self.parameter_count,"returnParameterIndices":return_indices,
            "throwParameterIndices":throw_indices,"completionChannels":channels,
            "directCallees":self.calls.iter().map(Key::value).collect::<Vec<_>>(),
            "sideEffectsAnalyzed":false})
    }
}
struct SummaryAnalysis<'a>{
    tree:&'a ObjectTree,
    memo:BTreeMap<Key,ProcedureSummary>,
    active:BTreeSet<Key>,
    work:usize,
    hits:usize,
    loop_iterations:usize,
    recursive:bool,
    replay:bool,
    recursion_rounds:usize,
    limits:BTreeSet<&'static str>,
    missing:BTreeSet<Key>,
}
impl<'a> SummaryAnalysis<'a>{
    fn visit(&mut self,p:ProcRef<'a>,depth:usize)->Result<SummaryChannels,&'static str>{
        let key=Key::of(p);
        // During discovery a backedge starts at bottom. During replay
        // all calls read the previous round's immutable summary table.
        if self.replay{
            self.hits+=1;
            if let Some(summary)=self.memo.get(&key){return summary.result;}
            self.missing.insert(key);
            return Err("summary_graph_incomplete");
        }
        if self.active.contains(&key){self.recursive=true;return Ok(SummaryChannels::bottom());}
        if depth>=MAX_SUMMARY_DEPTH{self.limits.insert("call_depth");return Err("call_depth");}
        if let Some(summary)=self.memo.get(&key){self.hits+=1;return summary.result;}
        if self.memo.len()+self.active.len()>=MAX_SUMMARY_PROCS{
            self.limits.insert("procedure_budget");return Err("procedure_budget");
        }
        let params:Vec<_>=p.get().parameters.iter().take(MAX_BOUNDARY_ARGS).map(|param|param.name.to_string()).collect();
        let parameter_count=p.get().parameters.len();
        self.active.insert(key.clone());
        let mut calls=BTreeSet::new();
        let result=self.body(p,&params,depth,&mut calls);
        self.active.remove(&key);
        self.memo.insert(key,ProcedureSummary{params,parameter_count,result,calls});
        result
    }
    // With at most 64 vertices, bounded reachability is enough to
    // identify SCC membership without another recursive graph traversal.
    fn recursive_components(&self)->Vec<Vec<Key>>{
        let mut reach=BTreeMap::<Key,BTreeSet<Key>>::new();
        for key in self.memo.keys(){
            let mut seen=BTreeSet::new();
            let mut queue=VecDeque::from([key.clone()]);
            while let Some(node)=queue.pop_front(){
                if let Some(summary)=self.memo.get(&node){
                    for target in &summary.calls{
                        if self.memo.contains_key(target)&&seen.insert(target.clone()){queue.push_back(target.clone());}
                    }
                }
            }
            reach.insert(key.clone(),seen);
        }
        let mut assigned=BTreeSet::new();let mut components=Vec::new();
        for (key,targets) in &reach{
            if assigned.contains(key)||!targets.contains(key){continue;}
            let members:Vec<_>=targets.iter().filter(|target|reach[*target].contains(key)).cloned().collect();
            assigned.extend(members.iter().cloned());components.push(members);
        }
        components
    }
    // Discovery is demand-driven DFS. If it finds a backedge, solve the
    // bounded reachable graph by synchronous monotone rounds (including
    // callers of recursive SCCs). No provisional mask escapes the query.
    fn converge(&mut self){
        if !self.recursive{return;}
        self.replay=true;
        let mut converged=false;
        for _ in 0..MAX_SUMMARY_RECURSION_ROUNDS{
            self.recursion_rounds+=1;
            self.missing.clear();
            let entries:Vec<_>=self.memo.iter().map(|(k,s)|(k.clone(),s.clone())).collect();
            let mut next=BTreeMap::new();let mut changed=false;
            for (key,mut previous) in entries{
                if let Ok(old)=previous.result{
                    let mut calls=BTreeSet::new();
                    let computed=if let Some(p)=find(self.tree,&key){
                        self.body(p,&previous.params,0,&mut calls)
                    }else{Err("summary_graph_incomplete")};
                    match computed{
                        Ok(channels)=>{
                            let result=Ok(channels.join_monotone(old));
                            changed|=result!=previous.result;
                            previous.result=result;
                            previous.calls.extend(calls);
                        }
                        Err("summary_graph_incomplete")=>{
                            changed=true;
                        }
                        Err(reason)=>{
                            changed|=previous.result!=Err(reason);
                            previous.result=Err(reason);
                        }
                    }
                }
                next.insert(key,previous);
            }
            self.memo=next;
            let missing=std::mem::take(&mut self.missing);
            if !missing.is_empty(){
                let was_replay=self.replay;
                self.replay=false;
                for key in missing{
                    if self.memo.contains_key(&key){continue;}
                    let Some(p)=find(self.tree,&key) else{continue;};
                    if self.memo.len()+self.active.len()>=MAX_SUMMARY_PROCS{
                        self.limits.insert("procedure_budget");
                        continue;
                    }
                    let _=self.visit(p,0);
                }
                self.replay=was_replay;
                changed=true;
            }
            if !changed{converged=true;break;}
        }
        self.replay=false;
        if !converged{
            self.limits.insert("recursive_fixed_point");
            for summary in self.memo.values_mut(){
                if summary.result.is_ok(){summary.result=Err("recursive_fixed_point");}
            }
        }
    }
    fn body(&mut self,p:ProcRef<'a>,params:&[String],depth:usize,calls:&mut BTreeSet<Key>)->Result<SummaryChannels,&'static str>{
        if p.is_varargs(){return Err("varargs");}
        if p.get().parameters.len()>MAX_BOUNDARY_ARGS{return Err("parameter_capacity");}
        let mut env=BTreeMap::new();
        for (i,name) in params.iter().enumerate(){
            if matches!(name.as_str(),"src"|"usr"|"args"|"arglist")||env.insert(name.clone(),1u32<<i).is_some(){
                return Err("ambiguous_parameter");
            }
        }
        let code=p.get().code.as_ref().ok_or("no_body")?;
        let mut statements=0;
        let result=self.block_summary(p,code,&mut env,depth,0,0,false,&mut statements,calls)?;
        if result.breaks.is_some()||result.continues.is_some(){return Err("jump_outside_loop");}
        if result.falls_through{return Err("no_explicit_final_return");}
        Ok(SummaryChannels{
            normal:result.may_return,
            return_mask:result.returns,
            return_control_mask:result.return_control,
            throw:result.throws.is_some(),
            throw_mask:result.throws.as_ref().map_or(0,|throw|throw.value),
            throw_control_mask:result.throws.as_ref().map_or(0,|throw|throw.control),
            crash:result.may_crash,
        })
    }
    // Structured for loops use the same bounded monotone iteration as
    // while/do-while. Init/header-local declarations are scoped to the
    // loop; increment runs after a falling-through or continuing body.
    fn for_loop_summary(&mut self,p:ProcRef<'a>,init:Option<&Statement>,test:Option<&Expression>,
        inc:Option<&Statement>,block:&Block,env:&mut BTreeMap<String,u32>,depth:usize,nesting:usize,
        mut control:u32,statements:&mut usize,calls:&mut BTreeSet<Key>)->Result<SummaryBlock,&'static str>{
        let outer=env.clone();
        let outer_keys:Vec<String>=outer.keys().cloned().collect();
        let mut loop_env=outer.clone();
        let mut loop_throws=None;
        let mut loop_may_crash=false;
        if let Some(init)=init{
            if *statements>=MAX_SUMMARY_STMTS{self.limits.insert("statement_capacity");return Err("statement_capacity");}
            *statements+=1;
            let outcome=self.update_statement(p,init,&mut loop_env,control,depth,calls,true)?;
            if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
            loop_may_crash|=outcome.crash;
            if !outcome.normal{
                return Ok(SummaryBlock{returns:0,return_control:0,falls_through:false,may_return:false,control,breaks:None,continues:None,throws:loop_throws,may_crash:loop_may_crash});
            }
            control|=outcome.selection;
        }
        let mut head=loop_env;
        let mut loop_control=control;
        let mut exits:Option<SummaryExit>=None;
        let mut loop_returns=0u32;
        let mut loop_return_control=0u32;
        let mut loop_may_return=false;
        let mut converged=false;
        for _ in 0..MAX_SUMMARY_LOOP_ITERATIONS{
            self.loop_iterations+=1;
            let mut predicate=loop_control;
            if let Some(e)=test{
                let outcome=self.expression(p,e,&head,loop_control,depth,0,calls)?;
                if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
                loop_may_crash|=outcome.crash;
                if !outcome.normal{
                    return Ok(SummaryBlock{returns:loop_returns,return_control:loop_return_control,falls_through:false,may_return:loop_may_return,control,breaks:None,continues:None,throws:loop_throws,may_crash:loop_may_crash});
                }
                predicate|=outcome.value|outcome.selection;
            }
            if test.is_some(){
                SummaryExit::merge(&mut exits,SummaryExit{values:head.clone(),control:0});
            }
            let mut local=head.clone();
            let branch=self.block_summary(p,block,&mut local,depth,nesting+1,predicate,true,statements,calls)?;
            loop_returns|=branch.returns;
            loop_return_control|=branch.return_control;
            loop_may_return|=branch.may_return;
            loop_may_crash|=branch.may_crash;
            if let Some(throw)=branch.throws{SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
            if let Some(exit)=branch.breaks{
                let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                exit.join_bindings(&mut values,true);
                SummaryExit::merge(&mut exits,SummaryExit{values,control:exit.control});
            }
            let mut back=None;
            if branch.falls_through{
                let mut values=head.keys().map(|name|(name.clone(),local[name])).collect();
                let state_control=branch.control;
                let mut continues=true;
                let mut next_control=state_control;
                if let Some(step)=inc{
                    if *statements>=MAX_SUMMARY_STMTS{self.limits.insert("statement_capacity");return Err("statement_capacity");}
                    *statements+=1;
                    let outcome=self.update_statement(p,step,&mut values,state_control,depth,calls,false)?;
                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
                    loop_may_crash|=outcome.crash;
                    continues=outcome.normal;
                    next_control|=outcome.selection;
                }
                if continues{SummaryExit::merge(&mut back,SummaryExit{values,control:next_control});}
            }
            if let Some(exit)=branch.continues{
                let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                exit.join_bindings(&mut values,true);
                let mut continues=true;
                let mut next_control=exit.control;
                if let Some(step)=inc{
                    if *statements>=MAX_SUMMARY_STMTS{self.limits.insert("statement_capacity");return Err("statement_capacity");}
                    *statements+=1;
                    let outcome=self.update_statement(p,step,&mut values,exit.control,depth,calls,false)?;
                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
                    loop_may_crash|=outcome.crash;
                    continues=outcome.normal;
                    next_control|=outcome.selection;
                }
                if continues{SummaryExit::merge(&mut back,SummaryExit{values,control:next_control});}
            }
            let mut next=head.clone();
            let mut next_control=loop_control;
            if let Some(back)=back{
                back.join_bindings(&mut next,false);
                next_control|=back.control;
            }
            if next==head&&next_control==loop_control{
                converged=true;
                let exit_selection=exits.as_ref().map_or(0,|exit|exit.control);
                if loop_may_return||loop_throws.is_some()||loop_may_crash||(test.is_none()&&exits.is_some()){
                    control|=predicate|loop_control|exit_selection;
                }
                break;
            }
            head=next;loop_control=next_control;
        }
        if !converged{self.limits.insert("loop_fixed_point");return Err("loop_fixed_point");}
        if let Some(exit)=exits{
            let mut joined=outer_keys.iter().map(|name|(name.clone(),0)).collect();
            exit.join_bindings(&mut joined,false);
            *env=joined;
            Ok(SummaryBlock{returns:loop_returns,return_control:loop_return_control,falls_through:true,may_return:loop_may_return,control,breaks:None,continues:None,throws:loop_throws,may_crash:loop_may_crash})
        }else{
            Ok(SummaryBlock{returns:loop_returns,return_control:loop_return_control,falls_through:false,may_return:loop_may_return,control,breaks:None,continues:None,throws:loop_throws,may_crash:loop_may_crash})
        }
    }
    // Iterator loops bind one or two variables per iteration. A typed
    // iterator variable is a loop-scoped local; an untyped name updates an
    // existing binding. Exhaustion is always a possible zero-iteration exit.
    fn iterator_loop_summary(&mut self,p:ProcRef<'a>,inputs:&[&Expression],
        bindings:&[(&str,bool)],block:&Block,env:&mut BTreeMap<String,u32>,depth:usize,nesting:usize,
        mut control:u32,statements:&mut usize,calls:&mut BTreeSet<Key>)->Result<SummaryBlock,&'static str>{
        let mut input_mask=0u32;
        let mut input_throws=None;
        let mut input_crash=false;
        let mut inputs_normal=true;
        let mut input_control=control;
        for input in inputs{
            let outcome=self.expression(p,input,env,input_control,depth,0,calls)?;
            if inputs_normal{
                if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut input_throws,throw,None);}
                input_crash|=outcome.crash;
                input_mask|=outcome.value|outcome.selection;
                input_control|=outcome.selection;
                inputs_normal=outcome.normal;
            }
        }
        if !inputs_normal{
            return Ok(SummaryBlock{returns:0,return_control:0,falls_through:false,may_return:false,control,breaks:None,continues:None,throws:input_throws,may_crash:input_crash});
        }
        let outer=env.clone();
        let outer_keys:Vec<String>=outer.keys().cloned().collect();
        let mut loop_env=outer.clone();
        for &(name,declared) in bindings{
            if matches!(name,"src"|"usr"|"args"|"arglist"){return Err("ambiguous_local");}
            if declared{
                if loop_env.contains_key(name){return Err("ambiguous_local");}
                if loop_env.len()>=MAX_SUMMARY_LOCALS{return Err("local_capacity");}
                loop_env.insert(name.to_string(),0);
            }else if !loop_env.contains_key(name){
                return Err("nonlocal_or_indirect_write");
            }
        }
        let mut head=loop_env;
        let mut loop_control=control;
        let mut exits:Option<SummaryExit>=None;
        let mut loop_returns=0u32;
        let mut loop_return_control=0u32;
        let mut loop_may_return=false;
        let mut loop_throws=input_throws;
        let mut loop_may_crash=input_crash;
        let mut converged=false;
        for _ in 0..MAX_SUMMARY_LOOP_ITERATIONS{
            self.loop_iterations+=1;
            let predicate=loop_control|input_mask;
            SummaryExit::merge(&mut exits,SummaryExit{values:head.clone(),control:0});
            let mut local=head.clone();
            for &(name,_) in bindings{local.insert(name.to_string(),predicate);}
            let branch=self.block_summary(p,block,&mut local,depth,nesting+1,predicate,true,statements,calls)?;
            loop_returns|=branch.returns;
            loop_return_control|=branch.return_control;
            loop_may_return|=branch.may_return;
            loop_may_crash|=branch.may_crash;
            if let Some(throw)=branch.throws{SummaryThrow::merge(&mut loop_throws,throw,Some(&outer));}
            if let Some(exit)=branch.breaks{
                let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                exit.join_bindings(&mut values,true);
                SummaryExit::merge(&mut exits,SummaryExit{values,control:exit.control});
            }
            let mut back=None;
            if branch.falls_through{
                let values=head.keys().map(|name|(name.clone(),local[name])).collect();
                SummaryExit::merge(&mut back,SummaryExit{values,control:branch.control});
            }
            if let Some(exit)=branch.continues{
                let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                exit.join_bindings(&mut values,true);
                SummaryExit::merge(&mut back,SummaryExit{values,control:exit.control});
            }
            let mut next=head.clone();
            let mut next_control=loop_control;
            if let Some(back)=back{
                back.join_bindings(&mut next,false);
                next_control|=back.control;
            }
            if next==head&&next_control==loop_control{
                converged=true;
                let exit_selection=exits.as_ref().map_or(0,|exit|exit.control);
                if loop_may_return||loop_throws.is_some()||loop_may_crash{control|=predicate|loop_control|exit_selection;}
                break;
            }
            head=next;loop_control=next_control;
        }
        if !converged{self.limits.insert("loop_fixed_point");return Err("loop_fixed_point");}
        let Some(exit)=exits else{return Err("loop_fixed_point");};
        let mut joined=outer_keys.iter().map(|name|(name.clone(),0)).collect();
        exit.join_bindings(&mut joined,false);
        *env=joined;
        Ok(SummaryBlock{returns:loop_returns,return_control:loop_return_control,falls_through:true,may_return:loop_may_return,control,breaks:None,continues:None,throws:loop_throws,may_crash:loop_may_crash})
    }
    // Shared scalar update used by ordinary statements and for-loop
    // headers. Compound assignments include both the destination's old
    // dependencies and the RHS; increment/decrement has the same scalar
    // dependency as a read-modify-write.
    fn update_statement(&mut self,p:ProcRef<'a>,statement:&Statement,env:&mut BTreeMap<String,u32>,
        control:u32,depth:usize,calls:&mut BTreeSet<Key>,allow_declarations:bool)->Result<ExprOutcome,&'static str>{
        match statement{
            Statement::Var(v) if allow_declarations=>{
                if v.var_type.flags.is_static()||v.var_type.flags.is_const(){return Err("nonlocal_storage");}
                let name=v.name.to_string();
                if matches!(name.as_str(),"src"|"usr"|"args"|"arglist")||env.contains_key(&name){
                    return Err("ambiguous_local");
                }
                if env.len()>=MAX_SUMMARY_LOCALS{return Err("local_capacity");}
                let outcome=if let Some(e)=&v.value{self.expression(p,e,env,control,depth,0,calls)?}else{ExprOutcome::pure(0)};
                if outcome.normal{env.insert(name,outcome.value|control);}
                Ok(outcome)
            }
            Statement::Expr(e)=>self.update_expression(p,e,env,control,depth,calls),
            Statement::Spawn{..}=>Err("async_spawn"),
            _=>Err("unsupported_statement"),
        }
    }
    fn update_expression(&mut self,p:ProcRef<'a>,e:&Expression,env:&mut BTreeMap<String,u32>,
        control:u32,depth:usize,calls:&mut BTreeSet<Key>)->Result<ExprOutcome,&'static str>{
        match e{
            Expression::AssignOp{op,lhs,rhs}=>{
                let Expression::Base{term,follow}=&**lhs else{return Err("indirect_write");};
                let Term::Ident(name)=&term.elem else{return Err("indirect_write");};
                if !follow.is_empty()||!env.contains_key(name.as_str()){return Err("nonlocal_or_indirect_write");}
                if matches!(op,AssignOp::AssignInto|AssignOp::AndAssign|AssignOp::OrAssign){
                    return Err("unsupported_statement");
                }
                let outcome=self.expression(p,rhs,env,control,depth,0,calls)?;
                if outcome.normal{
                    let mask=if matches!(op,AssignOp::Assign){outcome.value}else{outcome.value|env[name.as_str()]};
                    env.insert(name.to_string(),mask|control);
                }
                Ok(outcome)
            }
            Expression::Base{term,follow}=>{
                if follow.len()==1&&matches!(&follow[0].elem,Follow::Unary(UnaryOp::PreIncr|UnaryOp::PostIncr|UnaryOp::PreDecr|UnaryOp::PostDecr)){
                    let Term::Ident(name)=&term.elem else{return Err("indirect_write");};
                    let Some(old)=env.get(name.as_str()).copied()else{return Err("nonlocal_or_indirect_write");};
                    env.insert(name.to_string(),old|control);
                    Ok(ExprOutcome::pure(0))
                }else{
                    self.expression(p,e,env,control,depth,0,calls)
                }
            }
            _=>self.expression(p,e,env,control,depth,0,calls),
        }
    }
    // Structured control flow. Each arm gets its own lexical
    // environment; only pre-existing bindings survive the join.
    // Include predicate masks in conditional writes and returns, even
    // when both arms happen to compute equal values (may-dependency).
    fn block_summary(&mut self,p:ProcRef<'a>,code:&Block,env:&mut BTreeMap<String,u32>,depth:usize,
        nesting:usize,mut control:u32,in_loop:bool,statements:&mut usize,calls:&mut BTreeSet<Key>)->Result<SummaryBlock,&'static str>{
        if nesting>=MAX_SUMMARY_BLOCK_DEPTH{
            self.limits.insert("block_depth");return Err("block_depth");
        }
        let mut returns=0;let mut return_control=0;let mut may_return=false;
        let mut breaks=None;let mut continues=None;
        let mut throws=None;let mut may_crash=false;
        for statement in code.iter(){
            if *statements>=MAX_SUMMARY_STMTS{
                self.limits.insert("statement_capacity");return Err("statement_capacity");
            }
            *statements+=1;
            match &statement.elem{
                Statement::Var(_)|Statement::Expr(_)=>{
                    let outcome=self.update_statement(p,&statement.elem,env,control,depth,calls,true)?;
                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                    may_crash|=outcome.crash;
                    if !outcome.normal{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                    control|=outcome.selection;
                }
                Statement::Return(Some(e))=>{
                    let outcome=self.expression(p,e,env,control,depth,0,calls)?;
                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                    may_crash|=outcome.crash;
                    if outcome.normal{
                        returns|=control|outcome.selection|outcome.value;
                        return_control|=control|outcome.selection;
                        may_return=true;
                    }
                    return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                }
                Statement::Throw(e)=>{
                    let outcome=self.expression(p,e,env,control,depth,0,calls)?;
                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                    may_crash|=outcome.crash;
                    if outcome.normal{
                        SummaryThrow::merge(&mut throws,SummaryThrow{values:env.clone(),control:control|outcome.selection,value:outcome.value},None);
                    }
                    return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                }
                Statement::Crash(e)=>{
                    if let Some(e)=e{
                        let outcome=self.expression(p,e,env,control,depth,0,calls)?;
                        if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                        may_crash|=outcome.crash;
                        if outcome.normal{may_crash=true;}
                    }else{may_crash=true;}
                    return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                }
                Statement::Break(None)|Statement::Continue(None)=>{
                    if !in_loop{return Err("jump_outside_loop");}
                    let exit=SummaryExit{values:env.clone(),control};
                    if matches!(&statement.elem,Statement::Break(None)){SummaryExit::merge(&mut breaks,exit);}
                    else{SummaryExit::merge(&mut continues,exit);}
                    return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                }
                Statement::If{arms,else_arm}=>{
                    let mut joined=BTreeMap::<String,u32>::new();
                    let mut fallthrough=false;let mut arm_exits=false;
                    let mut predicates=control;
                    let mut continuing_control=control;
                    let mut condition_selection=0u32;
                    let mut chain_continues=true;
                    for (condition,block) in arms{
                        if !chain_continues{break;}
                        let outcome=self.expression(p,&condition.elem,env,predicates,depth,0,calls)?;
                        if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,Some(env));}
                        may_crash|=outcome.crash;
                        condition_selection|=outcome.selection;
                        predicates|=outcome.value|outcome.selection;
                        if !outcome.normal{
                            chain_continues=false;
                            arm_exits=true;
                            break;
                        }
                        let mut local=env.clone();
                        let branch=self.block_summary(p,block,&mut local,depth,nesting+1,predicates,in_loop,statements,calls)?;
                        returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;may_crash|=branch.may_crash;
                        arm_exits|=branch.may_return||branch.may_crash||branch.throws.is_some()||
                            branch.breaks.is_some()||branch.continues.is_some()||!branch.falls_through;
                        if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,Some(env));}
                        if let Some(exit)=branch.breaks{SummaryExit::merge(&mut breaks,exit);}
                        if let Some(exit)=branch.continues{SummaryExit::merge(&mut continues,exit);}
                        if branch.falls_through{
                            fallthrough=true;continuing_control|=branch.control;
                            for name in env.keys(){*joined.entry(name.clone()).or_default()|=local[name];}
                        }
                    }
                    if chain_continues{
                        let mut local=env.clone();
                        let branch=if let Some(block)=else_arm{
                            self.block_summary(p,block,&mut local,depth,nesting+1,predicates,in_loop,statements,calls)?
                        }else{SummaryBlock{returns:0,return_control:0,falls_through:true,may_return:false,control:predicates,breaks:None,continues:None,throws:None,may_crash:false}};
                        returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;may_crash|=branch.may_crash;
                        arm_exits|=branch.may_return||branch.may_crash||branch.throws.is_some()||
                            branch.breaks.is_some()||branch.continues.is_some()||!branch.falls_through;
                        if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,Some(env));}
                        if let Some(exit)=branch.breaks{SummaryExit::merge(&mut breaks,exit);}
                        if let Some(exit)=branch.continues{SummaryExit::merge(&mut continues,exit);}
                        if branch.falls_through{
                            fallthrough=true;continuing_control|=branch.control;
                            for name in env.keys(){*joined.entry(name.clone()).or_default()|=local[name];}
                        }
                    }
                    if !fallthrough{return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});}
                    *env=joined;
                    // If only some paths return, throw, crash, or jump,
                    // later statements are control-dependent on choosing a
                    // surviving path.
                    control|=condition_selection;
                    if arm_exits{control|=predicates|continuing_control;}
                }
                Statement::While{condition,block}|Statement::DoWhile{condition,block}=>{
                    let post_test=matches!(&statement.elem,Statement::DoWhile{..});
                    let mut head=env.clone();
                    let mut loop_control=control;
                    let mut loop_returns=0;
                    let mut loop_return_control=0;
                    let mut loop_may_return=false;
                    let mut loop_throws=None;
                    let mut loop_may_crash=false;
                    let mut exits:Option<SummaryExit>=None;
                    let mut converged=false;
                    for _ in 0..MAX_SUMMARY_LOOP_ITERATIONS{
                        self.loop_iterations+=1;
                        let mut predicate=loop_control;
                        let mut test_selection=0u32;
                        if !post_test{
                            let outcome=self.expression(p,&condition.elem,&head,loop_control,depth,0,calls)?;
                            if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(env));}
                            loop_may_crash|=outcome.crash;
                            if !outcome.normal{
                                returns|=loop_returns;return_control|=loop_return_control;may_return|=loop_may_return;
                                if let Some(throw)=loop_throws{SummaryThrow::merge(&mut throws,throw,None);}
                                may_crash|=loop_may_crash;
                                return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                            }
                            predicate|=outcome.value|outcome.selection;
                            test_selection=outcome.selection;
                        }
                        if !post_test{
                            SummaryExit::merge(&mut exits,SummaryExit{values:head.clone(),control:test_selection});
                        }
                        let mut local=head.clone();
                        let branch=self.block_summary(p,block,&mut local,depth,nesting+1,predicate,true,statements,calls)?;
                        loop_returns|=branch.returns;
                        loop_return_control|=branch.return_control;
                        loop_may_return|=branch.may_return;
                        loop_may_crash|=branch.may_crash;
                        if let Some(throw)=branch.throws{SummaryThrow::merge(&mut loop_throws,throw,Some(env));}
                        if let Some(exit)=branch.breaks{
                            // A conditional break chooses an exit rather than
                            // a future iteration. Keep its selection evidence.
                            let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                            exit.join_bindings(&mut values,true);
                            SummaryExit::merge(&mut exits,SummaryExit{values,control:exit.control});
                        }
                        let mut back=None;
                        if branch.falls_through{
                            let values=head.keys().map(|name|(name.clone(),local[name])).collect();
                            SummaryExit::merge(&mut back,SummaryExit{values,control:branch.control});
                        }
                        if let Some(exit)=branch.continues{
                            let mut values=head.keys().map(|name|(name.clone(),0)).collect();
                            exit.join_bindings(&mut values,true);
                            SummaryExit::merge(&mut back,SummaryExit{values,control:exit.control});
                        }
                        let mut next=head.clone();
                        let mut next_control=loop_control;
                        if let Some(mut back)=back{
                            let mut keep_back=true;
                            if post_test{
                                let outcome=self.expression(p,&condition.elem,&back.values,back.control,depth,0,calls)?;
                                if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut loop_throws,throw,Some(env));}
                                loop_may_crash|=outcome.crash;
                                if outcome.normal{
                                    back.control|=outcome.value|outcome.selection;
                                    // A do-while normal exit must pass through
                                    // the body at least once, unlike while.
                                    SummaryExit::merge(&mut exits,SummaryExit{values:back.values.clone(),control:outcome.selection});
                                }else{
                                    keep_back=false;
                                }
                            }
                            if keep_back{
                                back.join_bindings(&mut next,false);
                                next_control|=back.control;
                            }
                        }
                        if next==head&&next_control==loop_control{
                            converged=true;
                            let exit_selection=exits.as_ref().map_or(0,|exit|exit.control);
                            if loop_may_return||loop_throws.is_some()||loop_may_crash{control|=predicate|loop_control|exit_selection;}
                            break;
                        }
                        head=next;loop_control=next_control;
                    }
                    if !converged{
                        self.limits.insert("loop_fixed_point");return Err("loop_fixed_point");
                    }
                    returns|=loop_returns;return_control|=loop_return_control;may_return|=loop_may_return;
                    if let Some(throw)=loop_throws{SummaryThrow::merge(&mut throws,throw,None);}
                    may_crash|=loop_may_crash;
                    if let Some(exit)=exits{
                        // Project away body locals. Break/continue states
                        // have already included conservative selection bits.
                        let mut joined=env.keys().map(|name|(name.clone(),0)).collect();
                        exit.join_bindings(&mut joined,false);
                        *env=joined;
                    }else{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                    // No termination, trip-count or constant-condition proof.
                }
                Statement::ForInfinite{block}=>{
                    let branch=self.for_loop_summary(p,None,None,None,block,env,depth,nesting,control,statements,calls)?;
                    returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;control=branch.control;may_crash|=branch.may_crash;
                    if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,None);}
                    if !branch.falls_through{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                }
                Statement::ForLoop{init,test,inc,block}=>{
                    let branch=self.for_loop_summary(p,init.as_deref(),test.as_deref(),inc.as_deref(),block,
                        env,depth,nesting,control,statements,calls)?;
                    returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;control=branch.control;may_crash|=branch.may_crash;
                    if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,None);}
                    if !branch.falls_through{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                }
                Statement::ForList(s)=>{
                    let inputs:Vec<&Expression>=s.in_list.iter().collect();
                    let branch=self.iterator_loop_summary(p,&inputs,&[(s.name.as_str(),s.var_type.is_some())],
                        &s.block,env,depth,nesting,control,statements,calls)?;
                    returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;control=branch.control;may_crash|=branch.may_crash;
                    if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,None);}
                    if !branch.falls_through{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                }
                Statement::ForKeyValue(s)=>{
                    let inputs:Vec<&Expression>=s.in_list.iter().collect();
                    let branch=self.iterator_loop_summary(p,&inputs,
                        &[(s.key.as_str(),s.var_type.is_some()),(s.value.as_str(),s.var_type.is_some())],
                        &s.block,env,depth,nesting,control,statements,calls)?;
                    returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;control=branch.control;may_crash|=branch.may_crash;
                    if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,None);}
                    if !branch.falls_through{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                }
                Statement::ForRange(s)=>{
                    let mut inputs=vec![&s.start,&s.end];
                    if let Some(step)=&s.step{inputs.push(step);}
                    let branch=self.iterator_loop_summary(p,&inputs,&[(s.name.as_str(),s.var_type.is_some())],
                        &s.block,env,depth,nesting,control,statements,calls)?;
                    returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;control=branch.control;may_crash|=branch.may_crash;
                    if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,None);}
                    if !branch.falls_through{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                }
                Statement::Switch{input,cases,default}=>{
                    // DM syntax is an ordered if/else-if chain without
                    // fallthrough. A switch is not a break/continue target:
                    // unlabeled jumps keep targeting the enclosing loop.
                    let input_outcome=self.expression(p,input,env,control,depth,0,calls)?;
                    if let Some(throw)=input_outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,Some(env));}
                    may_crash|=input_outcome.crash;
                    if !input_outcome.normal{
                        return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                    }
                    let input_mask=input_outcome.value|input_outcome.selection;
                    let mut joined=BTreeMap::<String,u32>::new();
                    let mut fallthrough=false;let mut arm_exits=false;
                    let mut predicates=control|input_mask;
                    let mut continuing_control=control;
                    let mut condition_selection=input_outcome.selection;
                    let mut case_aborted=false;
                    'cases: for (case_list,block) in cases.iter(){
                        let mut case_mask=0u32;
                        for case in &case_list.elem{
                            match case{
                                Case::Exact(e)=>{
                                    let outcome=self.expression(p,e,env,predicates,depth,0,calls)?;
                                    if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,Some(env));}
                                    may_crash|=outcome.crash;
                                    if !outcome.normal{case_aborted=true;arm_exits=true;break 'cases;}
                                    condition_selection|=outcome.selection;
                                    case_mask|=outcome.value|outcome.selection;
                                },
                                Case::Range(a,b)=>{
                                    let first=self.expression(p,a,env,predicates,depth,0,calls)?;
                                    if let Some(throw)=first.throws.clone(){SummaryThrow::merge(&mut throws,throw,Some(env));}
                                    may_crash|=first.crash;
                                    if !first.normal{case_aborted=true;arm_exits=true;break 'cases;}
                                    let second=self.expression(p,b,env,predicates|first.selection,depth,0,calls)?;
                                    if let Some(throw)=second.throws.clone(){SummaryThrow::merge(&mut throws,throw,Some(env));}
                                    may_crash|=second.crash;
                                    if !second.normal{case_aborted=true;arm_exits=true;break 'cases;}
                                    condition_selection|=first.selection|second.selection;
                                    case_mask|=first.value|second.value|first.selection|second.selection;
                                }
                            }
                        }
                        predicates|=case_mask;
                        let mut local=env.clone();
                        let branch=self.block_summary(p,block,&mut local,depth,nesting+1,predicates,in_loop,statements,calls)?;
                        returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;may_crash|=branch.may_crash;
                        arm_exits|=branch.may_return||branch.may_crash||branch.throws.is_some()||
                            branch.breaks.is_some()||branch.continues.is_some()||!branch.falls_through;
                        if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,Some(env));}
                        if let Some(exit)=branch.breaks{SummaryExit::merge(&mut breaks,exit);}
                        if let Some(exit)=branch.continues{SummaryExit::merge(&mut continues,exit);}
                        if branch.falls_through{
                            fallthrough=true;continuing_control|=branch.control;
                            for name in env.keys(){*joined.entry(name.clone()).or_default()|=local[name];}
                        }
                    }
                    if !case_aborted{
                        let mut local=env.clone();
                        let branch=if let Some(block)=default{
                            self.block_summary(p,block,&mut local,depth,nesting+1,predicates,in_loop,statements,calls)?
                        }else{SummaryBlock{returns:0,return_control:0,falls_through:true,may_return:false,control:predicates,breaks:None,continues:None,throws:None,may_crash:false}};
                        returns|=branch.returns;return_control|=branch.return_control;may_return|=branch.may_return;may_crash|=branch.may_crash;
                        arm_exits|=branch.may_return||branch.may_crash||branch.throws.is_some()||
                            branch.breaks.is_some()||branch.continues.is_some()||!branch.falls_through;
                        if let Some(throw)=branch.throws{SummaryThrow::merge(&mut throws,throw,Some(env));}
                        if let Some(exit)=branch.breaks{SummaryExit::merge(&mut breaks,exit);}
                        if let Some(exit)=branch.continues{SummaryExit::merge(&mut continues,exit);}
                        if branch.falls_through{
                            fallthrough=true;continuing_control|=branch.control;
                            for name in env.keys(){*joined.entry(name.clone()).or_default()|=local[name];}
                        }
                    }
                    if !fallthrough{return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});}
                    *env=joined;
                    control|=condition_selection;
                    if arm_exits{control|=predicates|continuing_control;}
                }
                Statement::TryCatch{try_block,catch_params,catch_block}=>{
                    if catch_params.len()>1{return Err("multiple_catch_parameters");}
                    let mut catch_name=None;
                    if let Some(param)=catch_params.first(){
                        let Some((name,_))=param.as_slice().split_last()else{return Err("unsupported_catch_parameter");};
                        if name.as_str().is_empty(){return Err("unsupported_catch_parameter");}
                        if matches!(name.as_str(),"src"|"usr"|"args"|"arglist"){return Err("ambiguous_local");}
                        catch_name=Some(name.to_string());
                    }
                    let outer=env.clone();
                    let mut try_env=env.clone();
                    let try_branch=self.block_summary(p,try_block,&mut try_env,depth,nesting+1,control,in_loop,statements,calls)?;
                    returns|=try_branch.returns;return_control|=try_branch.return_control;may_return|=try_branch.may_return;may_crash|=try_branch.may_crash;
                    let try_jump=try_branch.breaks.is_some()||try_branch.continues.is_some();
                    if let Some(exit)=try_branch.breaks{SummaryExit::merge(&mut breaks,exit);}
                    if let Some(exit)=try_branch.continues{SummaryExit::merge(&mut continues,exit);}
                    if let Some(mut throw)=try_branch.throws{
                        // The catch environment is the outer-visible state at
                        // explicit throw sites, with the thrown value's mask
                        // bound to the catch-scoped parameter. Try-block locals
                        // do not leak into catch.
                        throw.values.retain(|name,_|outer.contains_key(name));
                        for name in outer.keys(){throw.values.entry(name.clone()).or_insert(outer[name]);}
                        let saved_shadow=catch_name.as_ref().and_then(|name|throw.values.get(name).copied().map(|value|(name.clone(),value)));
                        let mut catch_env=throw.values.clone();
                        if let Some(name)=&catch_name{
                            if !catch_env.contains_key(name)&&catch_env.len()>=MAX_SUMMARY_LOCALS{
                                return Err("local_capacity");
                            }
                            catch_env.insert(name.clone(),throw.value);
                        }
                        let catch_control=control|throw.control;
                        let catch_branch=self.block_summary(p,catch_block,&mut catch_env,depth,nesting+1,catch_control,in_loop,statements,calls)?;
                        returns|=catch_branch.returns;return_control|=catch_branch.return_control;may_return|=catch_branch.may_return;may_crash|=catch_branch.may_crash;
                        let catch_jump=catch_branch.breaks.is_some()||catch_branch.continues.is_some();
                        let catch_throws=catch_branch.throws.is_some();
                        if let Some(mut exit)=catch_branch.breaks{
                            if let Some((name,value))=&saved_shadow{exit.values.insert(name.clone(),*value);}
                            else if let Some(name)=&catch_name{exit.values.remove(name);}
                            SummaryExit::merge(&mut breaks,exit);
                        }
                        if let Some(mut exit)=catch_branch.continues{
                            if let Some((name,value))=&saved_shadow{exit.values.insert(name.clone(),*value);}
                            else if let Some(name)=&catch_name{exit.values.remove(name);}
                            SummaryExit::merge(&mut continues,exit);
                        }
                        if let Some(mut exit)=catch_branch.throws{
                            if let Some((name,value))=&saved_shadow{exit.values.insert(name.clone(),*value);}
                            SummaryThrow::merge(&mut throws,exit,Some(&outer));
                        }
                        if let Some((name,value))=saved_shadow{catch_env.insert(name,value);}
                        else if let Some(name)=&catch_name{catch_env.remove(name);}
                        let try_continues=try_branch.falls_through;
                        let catch_continues=catch_branch.falls_through;
                        let fallthrough=try_continues||catch_continues;
                        let partial_exit=try_branch.may_return||try_branch.may_crash||try_jump||
                            catch_branch.may_return||catch_branch.may_crash||catch_jump||catch_throws;
                        if !fallthrough{
                            return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                        }
                        let mut joined=BTreeMap::new();
                        for name in outer.keys(){
                            let mut value=0u32;
                            if try_continues{value|=try_env.get(name).copied().unwrap_or(0);}
                            if catch_continues{value|=catch_env.get(name).copied().unwrap_or(0);}
                            joined.insert(name.clone(),value);
                        }
                        *env=joined;
                        // Normal try and catch fallthroughs both reach the
                        // continuation, so only a path that terminates or
                        // propagates out makes later statements control-
                        // dependent on the branch selection.
                        if partial_exit{control|=try_branch.control|catch_branch.control|throw.control;}
                    }else{
                        // Under explicit-throw coverage a catch clause is
                        // entered only by a throw in its try block. The catch
                        // body is unreachable when no explicit throw exists;
                        // implicit runtime exceptions are outside this model.
                        if !try_branch.falls_through{
                            return Ok(SummaryBlock{returns,return_control,falls_through:false,may_return,control,breaks,continues,throws,may_crash});
                        }
                        let mut joined=BTreeMap::new();
                        for name in outer.keys(){
                            joined.insert(name.clone(),try_env.get(name).copied().unwrap_or(0));
                        }
                        *env=joined;
                        if try_branch.may_return||try_branch.may_crash||try_jump{
                            control|=try_branch.control;
                        }
                    }
                }
                Statement::Spawn{..}=>return Err("async_spawn"),
                Statement::Label{..}|Statement::Break(Some(_))|Statement::Continue(Some(_))=>return Err("labeled_control_flow"),
                Statement::Goto(_)=>return Err("goto"),
                _=>return Err("unsupported_statement"),
            }
        }
        Ok(SummaryBlock{returns,return_control,falls_through:true,may_return,control,breaks,continues,throws,may_crash})
    }
    fn expression(&mut self,p:ProcRef<'a>,e:&Expression,env:&BTreeMap<String,u32>,control:u32,depth:usize,nesting:usize,calls:&mut BTreeSet<Key>)->Result<ExprOutcome,&'static str>{
        if nesting>=64||self.work>=MAX_SUMMARY_EXPR{
            self.limits.insert("expression_budget");return Err("expression_budget");
        }
        self.work+=1;
        match e{
            Expression::BinaryOp{op,lhs,rhs}=>{
                let a=self.expression(p,lhs,env,control,depth,nesting+1,calls)?;
                let short_circuit=matches!(op,AstBinaryOp::And|AstBinaryOp::Or);
                let b_control=if short_circuit{control|a.selection|a.value}else{control|a.selection};
                let b=self.expression(p,rhs,env,b_control,depth,nesting+1,calls)?;
                let mut throws=a.throws.clone();
                let mut crash=a.crash;
                let mut selection=a.selection;
                let (normal,value);
                if short_circuit{
                    // The right operand is evaluated only when the left
                    // operand does not short-circuit. The left value may
                    // select between normal completion and the right
                    // operand's exception/crash paths.
                    normal=a.normal;
                    if a.normal{
                        if let Some(throw)=b.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                        crash|=b.crash;
                        selection|=b.selection;
                        if !b.unconditionally_normal(){selection|=a.value;}
                    }
                    value=if normal{a.value|if b.normal{b.value}else{0}}else{0};
                }else{
                    normal=a.normal&&b.normal;
                    if a.normal{
                        if let Some(throw)=b.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                        crash|=b.crash;
                        selection|=b.selection;
                    }
                    value=if normal{a.value|b.value}else{0};
                }
                Ok(ExprOutcome{value,normal,throws,crash,selection})
            }
            Expression::TernaryOp{cond,if_,else_}=>{
                let condition=self.expression(p,cond,env,control,depth,nesting+1,calls)?;
                let branch_control=control|condition.selection|condition.value;
                let left=self.expression(p,if_,env,branch_control,depth,nesting+1,calls)?;
                let right=self.expression(p,else_,env,branch_control,depth,nesting+1,calls)?;
                let mut throws=condition.throws.clone();
                let mut crash=condition.crash;
                let mut selection=condition.selection;
                if condition.normal{
                    if let Some(throw)=left.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                    if let Some(throw)=right.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                    crash|=left.crash|right.crash;
                    if left.normal{selection|=left.selection;}
                    if right.normal{selection|=right.selection;}
                    if !(left.unconditionally_normal()&&right.unconditionally_normal()){
                        selection|=condition.value;
                    }
                }
                let normal=condition.normal&&(left.normal||right.normal);
                let value=if normal{
                    condition.value|(if left.normal{left.value}else{0})|(if right.normal{right.value}else{0})
                }else{0};
                Ok(ExprOutcome{value,normal,throws,crash,selection})
            }
            Expression::Base{term,follow}=>{
                if !follow.iter().all(|f|matches!(&f.elem,Follow::Unary(UnaryOp::Neg|UnaryOp::Not|UnaryOp::BitNot))){
                    return Err("indirect_expression");
                }
                match &term.elem{
                    Term::Ident(n)=>env.get(n.as_str()).copied().map(ExprOutcome::pure).ok_or("external_or_unknown_read"),
                    Term::Null|Term::Int(_)|Term::Float(_)|Term::String(_)|Term::Resource(_)=>Ok(ExprOutcome::pure(0)),
                    Term::Expr(inner)=>self.expression(p,inner,env,control,depth,nesting+1,calls),
                    Term::Call(name,args)|Term::GlobalCall(name,args)=>{
                        if name.as_str()=="arglist"{return Err("expanded_arguments");}
                        let target=if matches!(&term.elem,Term::GlobalCall(..)){
                            self.tree.root().get_proc(name)
                        }else{
                            p.ty().get_proc(name).or_else(||self.tree.root().get_proc(name))
                        }.ok_or("unresolved_call")?;
                        // Only the same exact global resolution as the
                        // call graph is accepted. No virtual dispatch guess.
                        if !target.ty().is_root(){return Err("virtual_target");}
                        let key=Key::of(target);
                        calls.insert(key);
                        if args.len()!=target.get().parameters.len()||args.len()>MAX_BOUNDARY_ARGS{
                            return Err("nonexact_argument_arity");
                        }
                        let mut outcomes=Vec::with_capacity(args.len());
                        let mut args_control=control;
                        for arg in args.iter(){
                            // All argument expressions must be supported,
                            // even if the callee never reads a parameter.
                            let outcome=self.expression(p,arg,env,args_control,depth,nesting+1,calls)?;
                            if outcomes.iter().all(|prior:&ExprOutcome|prior.normal){
                                args_control|=outcome.selection;
                            }
                            outcomes.push(outcome);
                        }
                        let summary=self.visit(target,depth+1)?;
                        let mut masks=Vec::with_capacity(outcomes.len());
                        let mut args_normal=true;
                        let mut args_selection=0u32;
                        let mut throws:Option<SummaryThrow>=None;
                        let mut crash=false;
                        let mut selection=0u32;
                        for outcome in &outcomes{
                            masks.push(outcome.value);
                            if args_normal{
                                if let Some(throw)=outcome.throws.clone(){SummaryThrow::merge(&mut throws,throw,None);}
                                crash|=outcome.crash;
                                selection|=outcome.selection;
                                args_selection|=outcome.selection;
                                args_normal=outcome.normal;
                            }
                        }
                        let map_mask=|mask:u32|{
                            let mut result=0u32;
                            for (i,arg_mask) in masks.iter().enumerate(){
                                if mask&(1u32<<i)!=0{result|=*arg_mask;}
                            }
                            result
                        };
                        if args_normal{
                            if summary.throw{
                                let mapped_throw_control=map_mask(summary.throw_control_mask);
                                let throw_control=control|args_selection|mapped_throw_control;
                                SummaryThrow::merge(&mut throws,SummaryThrow{values:env.clone(),control:throw_control,value:map_mask(summary.throw_mask)},None);
                                selection|=mapped_throw_control;
                            }
                            if summary.normal&&!summary.unconditionally_complete(){
                                selection|=map_mask(summary.return_control_mask);
                            }
                            crash|=summary.crash;
                            Ok(ExprOutcome{value:map_mask(summary.return_mask),normal:summary.normal,throws,crash,selection})
                        }else{
                            Ok(ExprOutcome{value:0,normal:false,throws,crash,selection})
                        }
                    }
                    _=>Err("opaque_term"),
                }
            }
            _=>Err("unsupported_expression"),
        }
    }
}
fn procedure_summary(ctx:&dm::Context,tree:&ObjectTree,p:ProcRef,offset:usize,limit:usize)->Result<Value,String>{
    let key=Key::of(p);
    let mut analysis=SummaryAnalysis{tree,memo:BTreeMap::new(),active:BTreeSet::new(),work:0,hits:0,loop_iterations:0,recursive:false,replay:false,recursion_rounds:0,limits:BTreeSet::new(),missing:BTreeSet::new()};
    let _=analysis.visit(p,0);
    analysis.converge();
    let components=analysis.recursive_components();
    let root=analysis.memo.get(&key).ok_or("Missing root summary")?;
    let mut root_value=root.value(&key);
    root_value["recursiveComponent"]=json!(components.iter().position(|members|members.contains(&key)));
    let ast_channels=root.result.ok().map(|channels|json!({
        "normal":channels.normal,"returnMask":channels.return_mask,"returnControlMask":channels.return_control_mask,
        "throw":channels.throw,"throwMask":channels.throw_mask,"throwSelectionMask":channels.throw_control_mask,
        "crash":channels.crash
    }));
    let cfg_subset=super::control_flow::summary_subset(p);
    let cfg_channels=cfg_subset.ok().map(|channels|json!({
        "normal":channels.normal,"returnMask":channels.return_mask,"returnControlMask":channels.return_control_mask,
        "throw":channels.throw,"throwMask":channels.throw_mask,"throwSelectionMask":channels.throw_control_mask,
        "crash":channels.crash
    }));
    let cfg_differential=match (root.result,cfg_subset){
        (Ok(ast),Ok(cfg))=>{
            let equal=ast.normal==cfg.normal&&ast.return_mask==cfg.return_mask&&
                ast.return_control_mask==cfg.return_control_mask&&
                ast.throw==cfg.throw&&ast.throw_mask==cfg.throw_mask&&
                ast.throw_control_mask==cfg.throw_control_mask&&ast.crash==cfg.crash;
            json!({"status":if equal{"equivalent"}else{"mismatch"},"subset":"structured_scalar_v1",
                "ast":ast_channels,"cfg":cfg_channels,
                "classification":if equal{None}else{Some("needs_review")}})
        }
        (Ok(_),Err(reason))=>json!({"status":"unsupported_subset","subset":"structured_scalar_v1",
            "reason":reason,"ast":ast_channels}),
        (Err(ast_reason),Ok(_))=>json!({"status":"unsupported_ast","subset":"structured_scalar_v1",
            "reason":ast_reason,"cfg":cfg_channels}),
        (Err(ast_reason),Err(reason))=>json!({"status":"unsupported_subset","subset":"structured_scalar_v1",
            "reason":reason,"astReason":ast_reason}),
    };
    root_value["cfgDifferential"]=cfg_differential;
    let rows=analysis.memo.iter().map(|(key,value)|{
        let mut row=value.value(key);
        row["recursiveComponent"]=json!(components.iter().position(|members|members.contains(key)));
        if let Some(target)=find(tree,key){row["location"]=loc(ctx,target.get().location);}
        row
    }).collect();
    Ok(json!({"procedure":key.value(),"summary":root_value,"summaries":page(rows,offset,limit),
        "complete":false,"memoHits":analysis.hits,"expressionWork":analysis.work,"loopIterations":analysis.loop_iterations,"recursionRounds":analysis.recursion_rounds,
        "recursiveComponents":components.iter().map(|members|members.iter().map(Key::value).collect::<Vec<_>>()).collect::<Vec<_>>(),
        "terminationProven":false,"limitsReached":analysis.limits,
        "maxProcedures":MAX_SUMMARY_PROCS,"maxCallDepth":MAX_SUMMARY_DEPTH,"maxStatementsPerProcedure":MAX_SUMMARY_STMTS,
        "maxLocalSlots":MAX_SUMMARY_LOCALS,"maxExpressions":MAX_SUMMARY_EXPR,"maxBlockDepth":MAX_SUMMARY_BLOCK_DEPTH,"maxLoopIterations":MAX_SUMMARY_LOOP_ITERATIONS,"maxRecursionRounds":MAX_SUMMARY_RECURSION_ROUNDS,
        "coverage":"Interprocedural syntactic may-dependency summaries on explicit parameters. Normal-return masks propagate through exactly resolved global calls with full positional arity; uncaught explicit throws propagate as thrown-value parameter dependencies through nested calls, try/catch binding, rethrows and exactly resolved cycles, while normal-return, explicit-throw and uncatchable CRASH channels stay separate. completionChannels reports observed/not_observed normalReturn, explicitThrow and crash channels plus an always-unmodeled unknownExceptional channel for implicit runtime exceptions, dynamic dispatch and unmodeled effects; unsupported summaries expose null channel masks instead of assuming no exception. Supports locals, if/else joins, ordered non-fallthrough DM-syntax switch case/default joins, bounded while/do-while and structured for-loop fixed points (infinite, C-style init/test/increment, list/key-value/range iterators) with unlabeled break/continue, compound assignments, scalar increments, early returns, bare call statements, explicit throw/try-catch joins with catch-scoped parameters and thrown-value masks, scalar expressions and exactly resolved global calls. Includes predicate dependencies conservatively. Recursive exact-global-call SCCs use bounded synchronous monotone summary rounds across all channels. Parameter indices are may-dependency masks, not runtime proof; an empty mask or not_observed channel does not establish absence or termination. Rejects labeled jumps/goto, C-like switch syntax, multiple catch parameters, virtual/dynamic dispatch, defaults/omitted arguments, named arguments, implicit return and nonlocal writes/reads. Loop termination, exact iteration counts, alias analysis, purity, operator/runtime side effects and implicit expression/call exceptions are not proven or modeled. Per-query memo only; no purity or runtime guarantee."}))
}
fn find<'a>(tree:&'a ObjectTree,key:&Key)->Option<ProcRef<'a>>{
    tree.find(&key.owner)?.iter_self_procs().find(|p|p.name()==key.name && p.index()==key.index)
}

#[derive(Clone, Copy)]
struct Incoming {
    source: usize,
    location: dm::Location,
    kind: &'static str,
    resolution: &'static str,
    receiver: Option<usize>,
}

const MAX_INDEX_SITES: usize = 2_000_000;
const MAX_INDEX_PROCS: usize = 500_000;
#[derive(Default)]
pub(super) struct ReverseIndex {
    sources: Vec<Key>,
    receiver_types: Vec<String>,
    exact_sites: usize,
    static_candidate_sites: usize,
    unresolved_sites: usize,
    typed_member_sites: usize,
    build_elapsed_ms: u64,
    resolved: BTreeMap<Key, Vec<Incoming>>,
    unresolved: BTreeMap<String, Vec<Incoming>>,
    scanned: usize,
    site_count: usize,
    builds: u64,
    hits: u64,
    ready: bool,
}
impl ReverseIndex {
    fn ensure(&mut self, tree:&ObjectTree)->Result<(),String> {
        if self.ready {self.hits+=1;return Ok(());}
        // Publish only a complete index. A capacity failure must not look like
        // a project with no references.
        let start=std::time::Instant::now();
        let mut next=Self::default();
        let mut receiver_ids=BTreeMap::<String,usize>::new();
        for t in tree.iter_types(){for p in t.iter_self_procs(){
            next.scanned+=1;
            if next.scanned>MAX_INDEX_PROCS {return Err("Reverse call index procedure capacity exceeded".into());}
            let calls=sites(tree,p);
            if calls.is_empty(){continue;}
            let source=next.sources.len();
            next.sources.push(Key::of(p));
            for s in calls {
                next.site_count+=1;
                if next.site_count>MAX_INDEX_SITES{return Err("Reverse call index site capacity exceeded".into());}
                match s.resolution {
                    "exact"=>next.exact_sites+=1,
                    "static_candidate"=>next.static_candidate_sites+=1,
                    _=>next.unresolved_sites+=1,
                }
                if s.kind=="member" && s.target.is_some() && s.receiver_type.is_some(){next.typed_member_sites+=1;}
                let receiver=s.receiver_type.map(|name|{
                    *receiver_ids.entry(name.clone()).or_insert_with(||{
                        let id=next.receiver_types.len();next.receiver_types.push(name);id
                    })
                });
                let incoming=Incoming{source,location:s.location,kind:s.kind,resolution:s.resolution,receiver};
                if let Some(target)=s.target {next.resolved.entry(target).or_default().push(incoming);}
                else {next.unresolved.entry(s.name).or_default().push(incoming);}
            }
        }}
        next.build_elapsed_ms=start.elapsed().as_millis().min(u64::MAX as u128) as u64;
        next.ready=true;
        next.builds=self.builds+1;
        *self=next;
        Ok(())
    }
    fn stats(&self)->Value {
        json!({"ready":self.ready,"builds":self.builds,"hits":self.hits,"scannedProcedures":self.scanned,
            "callSites":self.site_count,"resolvedTargets":self.resolved.len(),"unresolvedNames":self.unresolved.len(),
            "maxSites":MAX_INDEX_SITES,"maxProcedures":MAX_INDEX_PROCS,
            "exactSites":self.exact_sites,"staticCandidateSites":self.static_candidate_sites,"unresolvedSites":self.unresolved_sites,
            "typedMemberSites":self.typed_member_sites,"receiverTypes":self.receiver_types.len(),"buildElapsedMs":self.build_elapsed_ms})
    }
    fn resolved(&self,key:&Key)->&[Incoming] {
        self.resolved.get(key).map(Vec::as_slice).unwrap_or(&[])
    }
    fn unresolved(&self,name:&str)->&[Incoming] {
        self.unresolved.get(name).map(Vec::as_slice).unwrap_or(&[])
    }
    fn incoming_value(&self,ctx:&dm::Context,site:&Incoming,name:&str,target:Option<&Key>)->Value {
        json!({"source":self.sources[site.source].value(),"location":loc(ctx,site.location),"name":name,
            "kind":site.kind,"resolution":site.resolution,"target":target.map(Key::value),"receiverType":site.receiver.map(|i|&self.receiver_types[i])})
    }
    // Revisit only a bounded set of callers of the verified declaration.
    // The reverse index holds call identities, not argument ASTs.
    pub(super) fn parameter_rename_calls(&mut self,ctx:&dm::Context,tree:&ObjectTree,scope:&Value)->Value{
        const MAX_CALLERS:usize=64;
        let unavailable=|reason:&str|json!({"status":"unsupported","reason":reason,"complete":false,"items":[]});
        let (Some(owner),Some(proc_name),Some(index),Some(old),Some(new))=(scope["owner"].as_str(),scope["procedure"].as_str(),
            scope["definitionIndex"].as_u64(),scope["oldName"].as_str(),scope["newName"].as_str())else{
            return unavailable("No verified parameter declaration.");
        };
        let key=Key{owner:if owner=="/"{String::new()}else{owner.to_owned()},name:proc_name.to_owned(),index:index as usize};
        if let Err(e)=self.ensure(tree){return unavailable(&e);}
        let incoming=self.resolved(&key);
        let mut caller_ids=BTreeSet::new();
        let mut limited=false;
        for site in incoming.iter().take(100_000){
            if !caller_ids.contains(&site.source)&&caller_ids.len()>=MAX_CALLERS{limited=true;break;}
            caller_ids.insert(site.source);
        }
        limited|=incoming.len()>100_000;
        let mut rows=Vec::new();let mut total=0usize;let mut scanned=0usize;let mut opaque=0usize;let mut bytes=0usize;
        for id in caller_ids{
            let source=&self.sources[id];
            let Some(p)=find(tree,source)else{limited=true;continue;};
            let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,accesses:None,flow:None,
                boundaries:Some(BoundaryCollector::default()),scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
            for param in p.get().parameters.iter(){
                v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());v.bind(&param.name,Some(&param.var_type));
            }
            if let Some(code)=&p.get().code{v.block(code);}
            let b=v.boundaries.take().expect("boundary collector");
            limited|=b.truncated;
            for (site,details) in b.rows{
                if site.target.as_ref()!=Some(&key){continue;}
                scanned+=1;
                if details["mappingStatus"]!="positional_candidate"{opaque+=1;}
                limited|=details["argumentsTruncated"].as_bool().unwrap_or(false);
                let Some(args)=details["arguments"].as_array()else{continue;};
                for arg in args{
                    let label=&arg["namedLabel"];
                    let Some(name)=label["name"].as_str()else{continue;};
                    if name!=old&&name!=new{continue;}
                    total+=1;
                    let row=json!({"call":site.value(ctx,source),"argumentIndex":arg["index"],"label":label,
                        "reason":if name==old{"old_parameter_label"}else{"proposed_parameter_label"},"blocking":false});
                    let size=row.to_string().len();
                    if rows.len()<100&&bytes+size<=40_000{bytes+=size;rows.push(row);}
                }
            }
        }
        json!({"status":if total>0{"review_required"}else if limited{"incomplete"}else{"no_named_labels_observed"},
            "complete":false,"total":total,"omitted":total-rows.len(),"items":rows,"scanLimited":limited,
            "indexedIncomingSites":incoming.len(),"scannedCallSites":scanned,"nonPositionalSites":opaque,
            "unresolvedSameNameSites":self.unresolved(proc_name).len(),
            "coverage":"Bounded reinspection of indexed callers with this static target. Bare identifier assignment labels are syntactic candidates, never edits. Virtual dispatch alternatives, dynamic calls, expanded arguments, macro locations and complete binding changes are not proven."})
    }
    // Same-name definitions on the actual ancestor/descendant chain.
    // Sibling overrides reachable through a shared ancestor are not yet
    // expanded into a coordinated signature migration.
    fn signature_family(&self,ctx:&dm::Context,tree:&ObjectTree,p:ProcRef<'_>,order:&[usize],arity_changed:bool)->Value{
        const MAX_TYPES:usize=100_000;
        const MAX_STEPS:usize=2_000_000;
        const MAX_DEFINITIONS:usize=4096;
        let key=Key::of(p);
        let declaring=p.ty();
        let mut ancestors=BTreeSet::new();
        let mut current=declaring.parent_type();
        let mut limited=false;
        for _ in 0..128{
            let Some(t)=current else{break;};
            if !ancestors.insert(t.path.clone()){limited=true;break;}
            current=t.parent_type();
        }
        limited|=current.is_some();
        let mut rows=Vec::new();let mut total=0usize;let mut bytes=0usize;
        let mut types=0usize;let mut steps=0usize;let mut definitions=0usize;
        let mut compatible=0usize;let mut incoming=0usize;
        'types: for ty in tree.iter_types(){
            if types>=MAX_TYPES{limited=true;break;}
            types+=1;
            if declaring.is_root()&&!ty.is_root(){continue;}
            if !ty.procs.contains_key(p.name()){continue;}
            let relation=if ty.path==declaring.path{"same_owner"}
                else if ancestors.contains(&ty.path)&&!ty.is_root(){"ancestor"}
                else{
                    let mut cursor=ty.parent_type();let mut descendant=false;
                    for _ in 0..128{
                        let Some(t)=cursor else{break;};
                        if steps>=MAX_STEPS{limited=true;break 'types;}
                        steps+=1;
                        if t.path==declaring.path{descendant=true;cursor=None;break;}
                        cursor=t.parent_type();
                    }
                    limited|=cursor.is_some();
                    if !descendant{continue;}
                    "descendant"
                };
            for other in ty.iter_self_procs().filter(|v|v.name()==p.name()){
                if definitions>=MAX_DEFINITIONS{limited=true;break 'types;}
                definitions+=1;
                let other_key=Key::of(other);
                if other_key==key{continue;}
                let params=&other.get().parameters;
                let same_arity=params.len()==p.get().parameters.len()&&!other.is_varargs()&&!p.is_varargs();
                let same_names=same_arity&&params.iter().zip(p.get().parameters.iter()).all(|(a,b)|a.name==b.name);
                let same_shape=same_names&&params.iter().zip(p.get().parameters.iter()).all(|(a,b)|
                    a.var_type.type_path==b.var_type.type_path&&a.default.is_some()==b.default.is_some()&&a.in_list.is_some()==b.in_list.is_some());
                if same_shape{compatible+=1;}
                total+=1;
                let callers=self.resolved(&other_key).len();incoming+=callers;
                let row=json!({"procedure":other_key.value(),"location":loc(ctx,other.get().location),"relation":relation,
                    "parameterCount":params.len(),"varargs":other.is_varargs(),"sameArity":same_arity,"sameParameterNames":same_names,
                    "sameParameterShape":same_shape,"candidateOrder":if same_shape&&!arity_changed{Some(order)}else{None},
                    "parameters":params.iter().take(MAX_BOUNDARY_ARGS).map(|v|json!({"name":v.name.as_str(),"hasDefault":v.default.is_some(),
                        "hasInputConstraint":v.in_list.is_some(),"typePath":v.var_type.type_path.iter().map(|n|n.to_string()).collect::<Vec<_>>()})).collect::<Vec<_>>(),
                    "indexedIncomingSites":callers,"requiresReview":true});
                let size=row.to_string().len();
                if rows.len()<100&&bytes+size<=40_000{bytes+=size;rows.push(row);}
            }
        }
        json!({"status":if total>0{"review_required"}else if limited{"incomplete"}else{"no_related_definitions_observed"},
            "total":total,"sameParameterShape":compatible,"indexedIncomingSites":incoming,"omitted":total-rows.len(),
            "items":rows,"typesInspected":types,"inheritanceSteps":steps,"definitionsInspected":definitions,"scanLimited":limited,
            "complete":false,"coverage":"Same-owner definitions and actual ancestor/descendant same-name procedures. Matching names, types and default/constraint presence are shape evidence only, not expression equivalence. Sibling branches, runtime dispatch and coordinated edits are not covered."})
    }
    // Read-only permutation impact: never reorder expressions automatically.
    // Evaluation order, defaults, implicit forwarding and dispatch require
    // separate semantic proof before an editable plan can be produced.
    fn signature_change(&mut self,ctx:&dm::Context,tree:&ObjectTree,p:ProcRef<'_>,q:&Value,offset:usize,limit:usize)->Result<Value,String>{
        const MAX_CALLERS:usize=64;
        let key=Key::of(p);
        let params=&p.get().parameters;
        if params.len()>MAX_BOUNDARY_ARGS{return Err("Signature parameter capacity exceeded".into());}
        let input:Value=serde_json::from_str(q["code"].as_str().ok_or("Missing signature request")?).map_err(|_|"Invalid signature request")?;
        let slots=input["newOrder"].as_array().ok_or("Expected parameter index array")?;
        let additions=input["addedParameters"].as_array().ok_or("Expected added parameter names")?;
        if slots.len()>MAX_BOUNDARY_ARGS||additions.len()>MAX_BOUNDARY_ARGS{return Err("Signature capacity exceeded".into());}
        let mut new_index=vec![usize::MAX;params.len()];
        let mut order=Vec::<usize>::new();let mut added=Vec::new();let mut added_names=BTreeSet::new();
        let mut names=additions.iter();
        for (i,slot) in slots.iter().enumerate(){
            let index=slot.as_i64().ok_or("Invalid parameter index")?;
            if index==-1{
                let name=names.next().and_then(Value::as_str).ok_or("Missing added parameter name")?;
                if name.is_empty()||name.len()>128||!name.bytes().enumerate().all(|(j,b)|b==b'_'||b.is_ascii_alphabetic()||(j>0&&b.is_ascii_digit()))
                    ||params.iter().any(|v|v.name.as_str()==name)||!added_names.insert(name){
                    return Err("Added parameter names must be distinct ASCII identifiers not matching original parameters".into());
                }
                added.push(json!({"newIndex":i,"name":name,"requiresValuePolicy":true}));
            }else{
                let old=usize::try_from(index).map_err(|_|"Invalid parameter index")?;
                if old>=params.len()||new_index[old]!=usize::MAX{return Err("Original parameter indices must be valid and unique".into());}
                new_index[old]=i;order.push(old);
            }
        }
        if names.next().is_some(){return Err("Unused added parameter name".into());}
        let removed:Vec<_>=new_index.iter().enumerate().filter_map(|(i,&n)|(n==usize::MAX).then_some(i)).collect();
        let arity_changed=!added.is_empty()||!removed.is_empty();
        let changed=arity_changed||order.iter().enumerate().any(|(i,&old)|i!=old);
        let projected_index=|i:usize|(new_index[i]!=usize::MAX).then_some(new_index[i]);
        let signature:Vec<_>=params.iter().enumerate().map(|(i,v)|json!({
            "oldIndex":i,"newIndex":projected_index(i),"name":v.name.as_str(),"location":loc(ctx,v.location),
            "typePath":v.var_type.type_path.iter().map(|s|s.to_string()).collect::<Vec<_>>(),
            "hasDefault":v.default.is_some(),"hasInputConstraint":v.in_list.is_some()
        })).collect();
        let unique_names=params.iter().map(|v|v.name.as_str()).collect::<BTreeSet<_>>().len()==params.len();
        let mut dependency_rows=Vec::new();let mut forward_changes=0usize;let mut opaque_expressions=0usize;let mut removed_dependencies=0usize;
        for (i,param) in params.iter().enumerate(){
            if projected_index(i).is_none(){continue;}
            for (kind,expression) in [("default",param.default.as_ref()),("input_constraint",param.in_list.as_ref())]{
                let Some(e)=expression else{continue;};
                let (labels,opaque,truncated)=expression_inputs(e,param.location);
                // Only an exact bare parameter label is a dependency
                // candidate; qualified slots and other names are opaque
                // with respect to the parameter environment.
                let mut dependencies=Vec::new();let mut other_inputs=Vec::new();
                for label in &labels{
                    let matches:Vec<_>=params.iter().enumerate().filter(|(_,v)|v.name.as_str()==label.as_str()).map(|(j,_)|j).collect();
                    if matches.len()!=1{other_inputs.push(label);continue;}
                    let j=matches[0];
                    let was_prior=j<i;
                    let deleted=projected_index(j).is_none();
                    let remains_prior=!deleted&&new_index[j]<new_index[i];
                    let forward=!deleted&&was_prior&&!remains_prior;
                    if forward{forward_changes+=1;}
                    if deleted{removed_dependencies+=1;}
                    dependencies.push(json!({"parameterIndex":j,"name":label,"oldIndex":j,"newIndex":projected_index(j),
                        "wasPrior":was_prior,"remainsPrior":remains_prior,"newForwardDependency":forward,"removedDependency":deleted}));
                }
                let needs_review=opaque||truncated||!other_inputs.is_empty();
                if needs_review{opaque_expressions+=1;}
                dependency_rows.push(json!({"parameterIndex":i,"parameterName":param.name.as_str(),"expressionKind":kind,
                    "dependencies":dependencies,"otherInputs":other_inputs,"opaque":opaque,"inputsTruncated":truncated,
                    "requiresReview":needs_review||dependencies.iter().any(|d|d["newForwardDependency"]==true||d["removedDependency"]==true)}));
            }
        }
        let dependency_evidence=json!({"expressionsInspected":dependency_rows.len(),"newForwardDependencies":forward_changes,
            "opaqueOrUnknownExpressions":opaque_expressions,"removedDependencies":removed_dependencies,"items":dependency_rows,"complete":false,
            "coverage":"Bounded syntactic parameter-name dependencies in defaults and input constraints. No evaluation, semantic binding, side effect or proof of parameter availability."});
        // Body access evidence is syntax-only: shadowed locals and macro
        // positions are not proven to refer to the removed declaration.
        let mut removal_rows=Vec::new();let mut removal_total=0usize;let mut removal_truncated=false;
        if changed{
            let mut v=Visitor{tree,type_paths:None,proc:p,sites:Vec::new(),resource_literals:None,flow:None,boundaries:None,
                accesses:Some(AccessCollector{file:Some(p.get().location.file),..Default::default()}),scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
            for param in params.iter(){v.bind(&param.name,Some(&param.var_type));}
            if let Some(code)=&p.get().code{v.block(code);}
            let access=v.accesses.take().expect("access collector");
            removal_truncated=access.truncated;
            let watched=removed.iter().map(|&i|(params[i].name.as_str(),"removed_parameter_use_candidate"))
                .chain(added_names.iter().map(|&n|(n,"added_parameter_capture_candidate")))
                .chain([("args","implicit_argument_list_candidate"),("arglist","implicit_argument_list_candidate")]);
            let mut bytes=0usize;
            for (name,reason) in watched{
                let Some(sites)=access.sites.get(name)else{continue;};
                for ((location,field),mode) in sites{
                    if *field{continue;}
                    removal_total+=1;
                    let row=json!({"name":name,"reason":reason,"location":loc(ctx,*location),"access":mode});
                    let size=row.to_string().len();
                    if removal_rows.len()<100&&bytes+size<=40_000{bytes+=size;removal_rows.push(row);}
                }
            }
        }
        let body_evidence=json!({"total":removal_total,"omitted":removal_total-removal_rows.len(),"items":removal_rows,
            "scanLimited":removal_truncated,"complete":false,"coverage":"Same-file AST unqualified name access evidence in the selected procedure body. No binding proof, shadow exclusion, macro expansion or implicit forwarding guarantee."});
        self.ensure(tree)?;
        let family=self.signature_family(ctx,tree,p,&order,arity_changed);
        let incoming=self.resolved(&key);
        let mut caller_ids=BTreeSet::new();
        let mut limited=incoming.len()>100_000;
        for site in incoming.iter().take(100_000){
            if !caller_ids.contains(&site.source)&&caller_ids.len()>=MAX_CALLERS{limited=true;break;}
            caller_ids.insert(site.source);
        }
        let mut rows=Vec::new();let mut total=0usize;let mut bytes=0usize;let mut output_limited=false;
        let mut status_counts=BTreeMap::<&str,usize>::new();
        let mut effect_risk_sites=0usize;let mut inversion_sites=0usize;
        for id in caller_ids{
            let source=&self.sources[id];
            let Some(caller)=find(tree,source)else{limited=true;continue;};
            let mut v=Visitor{tree,type_paths:None,proc:caller,sites:Vec::new(),resource_literals:None,accesses:None,flow:None,
                boundaries:Some(BoundaryCollector::default()),scopes:vec![BTreeMap::new()],binding_probe:None,async_depth:0};
            for param in caller.get().parameters.iter(){
                v.opt(param.default.as_ref());v.opt(param.in_list.as_ref());v.bind(&param.name,Some(&param.var_type));
            }
            if let Some(code)=&caller.get().code{v.block(code);}
            let b=v.boundaries.take().expect("boundary collector");
            limited|=b.truncated;
            for (site,details) in b.rows{
                if site.target.as_ref()!=Some(&key){continue;}
                let args=details["arguments"].as_array().expect("boundary arguments");
                let truncated=details["argumentsTruncated"]==true;
                let mapping=details["mappingStatus"].as_str().unwrap_or("");
                let mut named_indices=BTreeSet::new();
                let all_named=!args.is_empty()&&args.iter().all(|arg|{
                    let Some(indices)=arg["namedLabel"]["parameterIndices"].as_array()else{return false;};
                    indices.len()==1&&indices[0].as_u64().is_some_and(|i|named_indices.insert(i))
                });
                let mut projected=Vec::new();
                let mut holes=false;
                let mut moved=false;
                let mut dropped=Vec::new();
                let mut supplied=BTreeSet::new();
                let status=if !changed{"unchanged_signature"}
                    else if p.is_varargs()||!unique_names||truncated||matches!(mapping,"capacity"|"unmodeled_arguments"|"implicit_arguments"|"extra_arguments"){"unsupported_arguments"}
                    else if all_named&&site.resolution=="exact"{
                        for (i,arg) in args.iter().enumerate(){
                            let old=arg["namedLabel"]["parameterIndices"][0].as_u64().unwrap() as usize;
                            if let Some(slot)=projected_index(old){supplied.insert(slot);}
                            else{dropped.push(json!({"oldArgumentIndex":i,"oldParameterIndex":old,"effects":arg["effects"]}));}
                        }
                        if arity_changed{"named_arity_change_review"}else{"named_labels_unchanged_review"}
                    }
                    else if mapping=="positional_candidate"||(arity_changed&&args.len()<=params.len()&&args.iter().all(|a|a["namedLabel"].is_null())){
                        for (i,arg) in args.iter().enumerate(){
                            if let Some(slot)=projected_index(i){projected.push((slot,i));supplied.insert(slot);}
                            else{dropped.push(json!({"oldArgumentIndex":i,"oldParameterIndex":i,"effects":arg["effects"]}));}
                        }
                        projected.sort_unstable();
                        holes=projected.iter().enumerate().any(|(i,(slot,_))|i!=*slot);
                        moved=projected.windows(2).any(|w|w[0].1>w[1].1);
                        if arity_changed{"positional_arity_change_review"}
                        else if holes{"omitted_argument_gap_review"}
                        else if moved{"argument_order_review"}
                        else{"positional_slots_unchanged_review"}
                    }else{"opaque_or_mixed_arguments"};
                let effects=argument_order_evidence(args,&new_index,changed,!truncated&&!p.is_varargs()&&unique_names&&
                    !matches!(mapping,"capacity"|"unmodeled_arguments"|"implicit_arguments"|"extra_arguments"));
                if effects["riskyPairs"].as_u64().unwrap_or(0)>0{effect_risk_sites+=1;}
                if effects["invertedPairs"].as_u64().unwrap_or(0)>0{inversion_sites+=1;}
                *status_counts.entry(status).or_default()+=1;
                let at=total;total+=1;
                if at<offset||rows.len()>=limit||output_limited{continue;}
                let row=json!({"call":site.value(ctx,source),"status":status,"boundary":details,
                    "positionalProjection":if changed&&(mapping=="positional_candidate"||status=="positional_arity_change_review"){Some(projected.iter().map(|(slot,old)|json!({"newSlot":slot,"oldArgumentIndex":old})).collect::<Vec<_>>())}else{None},
                    "arityEvidence":if arity_changed{Some(json!({"droppedArguments":dropped,"newParameterSlots":added.iter().map(|a|a["newIndex"].clone()).collect::<Vec<_>>(),
                        "providedRetainedSlots":supplied,"mappingCandidate":matches!(status,"positional_arity_change_review"|"named_arity_change_review"),
                        "requiresExplicitValuePolicy":!added.is_empty()}))}else{None},
                    "argumentOrderChanges":moved,"omittedSlotGap":holes,"requiresDispatchReview":site.resolution!="exact",
                    "argumentOrderEvidence":effects,
                    "automaticEdit":false});
                let size=row.to_string().len();
                if bytes+size>80_000{output_limited=true;continue;}
                bytes+=size;rows.push(row);
            }
        }
        let virtual_calls=self.virtual_callers(ctx,tree,&key,0,1);
        let start=offset.min(total);let end=start+rows.len();
        Ok(json!({"status":"review_required","procedure":key.value(),"declarationLocation":loc(ctx,p.get().location),"parameters":signature,
            "newOrder":slots,"orderChanged":changed,"arityChanged":arity_changed,"varargs":p.is_varargs(),"hasBody":p.get().code.is_some(),
            "addedParameters":added,"removedParameterIndices":removed,"bodyNameEvidence":body_evidence,
            "hasDefaultsOrConstraints":params.iter().any(|v|v.default.is_some()||v.in_list.is_some()),
            "uniqueParameterNames":unique_names,"signatureFamily":family,"parameterDependencies":dependency_evidence,
            "indexedIncomingSites":incoming.len(),
            "unresolvedSameNameSites":self.unresolved(&key.name).len(),
            "virtualCandidateSites":virtual_calls["total"],"virtualScanTruncated":virtual_calls["scanTruncated"],
            "scanLimited":limited,"statusCounts":status_counts,
            "argumentEffectSummary":{"inversionSites":inversion_sites,"reviewSites":effect_risk_sites,"complete":false},
            "calls":{"total":total,"offset":start,"nextOffset":if end<total&&end>start{Some(end)}else{None},
                "oversizedItem":end==start&&start<total,"items":rows},
            "complete":false,"writesPerformed":false,"safeToApply":false,
            "coverage":"Bounded static incoming call inventory and candidate positional permutation. Named labels are syntactic evidence only. Default evaluation, argument side effects, overrides, virtual alternatives, args/arglist and dynamic calls require review. No source ranges or automatic edits."}))
    }
    fn callers(&self,ctx:&dm::Context,key:&Key,include_unresolved:bool,offset:usize,limit:usize)->Value {
        let resolved=self.resolved(key);
        let unresolved=if include_unresolved{self.unresolved(&key.name)}else{&[]};
        let total=resolved.len()+unresolved.len();
        let start=offset.min(total);
        let mut bytes=0;
        let items:Vec<_>=resolved.iter().map(|s|(s,Some(key))).chain(unresolved.iter().map(|s|(s,None)))
            .skip(start).take(limit)
            .map(|(s,target)|self.incoming_value(ctx,s,&key.name,target))
            .take_while(|v|{bytes+=v.to_string().len();bytes<=100_000}).collect();
        let end=start+items.len();
        json!({"total":total,"offset":start,"nextOffset":if end<total && end>start{Some(end)}else{None},
            "oversizedItem":end==start && start<total,"items":items})
    }
    // Do not materialize all virtual edges in the reverse index: a common
    // base proc can have thousands of overrides. Resolve them on demand.
    fn virtual_groups<'a>(&'a self,tree:&ObjectTree,key:&Key)->Vec<(&'a Key,&'a [Incoming])>{
        let Some(ty)=tree.find(&key.owner)else{return Vec::new();};
        if ty.is_root()||ty.get_proc(&key.name).is_none_or(|p|Key::of(p)!=*key){return Vec::new();}
        let mut ancestors=BTreeSet::new();
        let mut current=ty.parent_type();
        let mut targets=BTreeSet::new();
        while let Some(t)=current{
            if t.is_root()||!ancestors.insert(t.path.clone())||ancestors.len()>128{break;}
            if let Some(p)=t.get_proc(&key.name){
                let k=Key::of(p);
                if k!=*key&&!k.owner.is_empty(){targets.insert(k);}
            }
            current=t.parent_type();
        }
        targets.into_iter().filter_map(|k|self.resolved.get_key_value(&k).map(|(key,sites)|(key,sites.as_slice()))).collect()
    }
    fn can_dispatch(&self,tree:&ObjectTree,site:&Incoming,target:&Key)->bool{
        if site.resolution!="static_candidate"||!matches!(site.kind,"unqualified"|"src"|"member"){return false;}
        let Some(receiver)=site.receiver.and_then(|id|tree.find(&self.receiver_types[id]))else{return false;};
        let Some(mut t)=tree.find(&target.owner)else{return false;};
        // Actual semantic parents, not lexical paths. Only strict ancestors
        // can contribute additional virtual targets.
        for _ in 0..128{
            let Some(parent)=t.parent_type()else{return false;};
            if parent.is_root(){return false;}
            if parent.path==receiver.path{return true;}
            t=parent;
        }
        false
    }
    fn virtual_value(&self,ctx:&dm::Context,site:&Incoming,static_key:&Key,target:&Key)->Value{
        let mut v=self.incoming_value(ctx,site,&target.name,Some(target));
        v["resolution"]=json!("virtual_candidate");
        v["staticTarget"]=static_key.value();
        v
    }
    fn virtual_callers(&self,ctx:&dm::Context,tree:&ObjectTree,key:&Key,offset:usize,limit:usize)->Value{
        let groups=self.virtual_groups(tree,key);
        let mut total=0usize;
        let mut items=Vec::new();
        let mut examined=0usize;
        let mut bytes=0usize;
        let mut capped=false;
        let mut output_capped=false;
        'groups: for (static_key,sites) in groups{
            for site in sites{
                if examined>=200_000{capped=true;break 'groups;}
                examined+=1;
                if !self.can_dispatch(tree,site,key){continue;}
                let i=total;total+=1;
                if i<offset||items.len()>=limit||output_capped{continue;}
                let v=self.virtual_value(ctx,site,static_key,key);
                bytes+=v.to_string().len();
                if bytes>100_000{output_capped=true;continue;}
                items.push(v);
            }
        }
        let start=offset.min(total);
        let end=start+items.len();
        json!({"total":total,"totalIsLowerBound":capped,"offset":start,
            "nextOffset":if end<total&&end>start{Some(end)}else{None},
            "oversizedItem":end==start&&start<total,"items":items,"examinedSites":examined,"scanTruncated":capped})
    }
    fn impact(&self,ctx:&dm::Context,tree:&ObjectTree,key:&Key,depth:usize,max_nodes:usize,include_static:bool,include_virtual:bool)->Value {
        let include_virtual=include_virtual&&include_static;
        let mut queue=VecDeque::from([(key.clone(),0usize,"exact")]);
        let mut seen=BTreeSet::from([key.clone()]);
        let mut affected=Vec::new();
        let mut truncated=false;
        let mut examined=0usize;
        let mut depth_boundary=false;
        'walk: while let Some((target,d,path_resolution))=queue.pop_front(){
            let groups=if include_virtual{self.virtual_groups(tree,&target)}else{Vec::new()};
            let direct=self.resolved(&target).iter().map(|s|(s,None));
            let virtual_sites=groups.iter().flat_map(|(k,sites)|sites.iter().map(move |s|(s,Some(*k))));
            for (site,static_key) in direct.chain(virtual_sites){
                if examined>=100_000{truncated=true;break 'walk;}
                examined+=1;
                if !include_static&&site.resolution!="exact"{continue;}
                if static_key.is_some()&&!self.can_dispatch(tree,site,&target){continue;}
                let source=&self.sources[site.source];
                if seen.contains(source){continue;}
                if d>=depth{depth_boundary=true;continue;}
                if affected.len()>=max_nodes{truncated=true;break 'walk;}
                seen.insert(source.clone());
                let resolution=if static_key.is_some()||path_resolution=="virtual_candidate"{"virtual_candidate"}
                    else if site.resolution=="exact"&&path_resolution=="exact"{"exact"}else{"static_candidate"};
                let via=if let Some(k)=static_key{self.virtual_value(ctx,site,k,&target)}
                    else{self.incoming_value(ctx,site,&target.name,Some(&target))};
                affected.push(json!({"procedure":source.value(),"distance":d+1,"witnessResolution":resolution,"via":via}));
                queue.push_back((source.clone(),d+1,resolution));
            }
        }
        let direct=self.resolved(key);
        json!({"affected":affected,"directExactSites":direct.iter().filter(|s|s.resolution=="exact").count(),
            "directStaticCandidateSites":direct.iter().filter(|s|s.resolution=="static_candidate").count(),
            "unresolvedSameNameSites":self.unresolved(&key.name).len(),
            "depth":depth,"maxAffected":max_nodes,"includesStaticCandidates":include_static,"includesVirtualCandidates":include_virtual,
            "examinedEdges":examined,"truncated":truncated,"depthBoundary":depth_boundary,
            "interpretation":"Potential source-level dependents; one shortest witness per definition. Unresolved name matches are counted, never traversed. Virtual candidates are possible dispatch edges, not observed runtime calls."})
    }

}

fn dispatch_targets(ctx:&dm::Context,tree:&ObjectTree,ty:TypeRef<'_>,name:&str,offset:usize,limit:usize)->Value{
    let mut groups=BTreeMap::<Key,(usize,dm::Location)>::new();
    let mut types=0usize;
    for t in tree.iter_types(){
        if ty.is_root()&&!t.is_root(){continue;}
        let mut current=Some(t);
        let mut belongs=false;
        for _ in 0..128{
            let Some(a)=current else{break;};
            if a.path==ty.path{belongs=true;break;}
            current=a.parent_type();
        }
        if !belongs{continue;}
        types+=1;
        if let Some(p)=t.get_proc(name){
            groups.entry(Key::of(p)).and_modify(|g|g.0+=1).or_insert((1,p.get().location));
        }
    }
    let static_key=ty.get_proc(name).map(Key::of);
    let items=groups.into_iter().map(|(key,(count,location))|json!({
        "target":key.value(),"location":loc(ctx,location),"receiverTypeCount":count,
        "resolution":if Some(&key)==static_key.as_ref(){"static_candidate"}else{"virtual_candidate"}
    })).collect();
    json!({"receiverType":if ty.is_root(){"/"}else{ty.path.as_str()},"name":name,
        "staticTarget":static_key.as_ref().map(Key::value),"receiverTypesExamined":types,
        "targets":page(items,offset,limit),
        "coverage":"Class hierarchy analysis of parsed types, including uninstantiated types. No allocation/flow sensitivity or runtime execution."})
}

pub(super) fn query(ctx:&dm::Context,tree:&ObjectTree,q:&Value,offset:usize,limit:usize,reverse:&mut ReverseIndex)->Result<Value,String>{
    let path=q["path"].as_str().ok_or("Missing path")?;
    let name=q["name"].as_str().ok_or("Missing procedure name")?;
    let ty=tree.find(if path=="/"{""}else{path}).ok_or("Unknown type")?;
    if q["method"].as_str()==Some("dispatch_targets"){return Ok(dispatch_targets(ctx,tree,ty,name,offset,limit));}
    let proc=if let Some(index)=q["definitionIndex"].as_u64(){
        ty.iter_self_procs().find(|p|p.name()==name && p.index() as u64==index)
    }else{ty.get_proc(name)}.ok_or("Unknown procedure or definition index")?;
    let key=Key::of(proc);
    let coverage="AST calls and parameter expressions; declared receiver types, field chains and explicit return type paths are static candidates. No flow-sensitive inference, list element inference, dynamic colon resolution, runtime observation, implicit operator calls or callback registration";
    let result=match q["method"].as_str().unwrap_or("") {
        "control_flow"=>super::control_flow::query(ctx,proc,offset,limit)?,
        "dominators"=>super::control_flow::dominators(ctx,proc,offset,limit)?,
        "reaching_definitions"|"ssa"=>{
            let input:Value=serde_json::from_str(q["code"].as_str().ok_or("Missing variable selector")?).map_err(|_|"Invalid variable selector")?;
            let name=input["variable"].as_str().ok_or("Missing variable name")?;
            let binding=input["bindingNodeId"].as_u64().map(|v|v as usize);
            super::control_flow::reaching(ctx,proc,name,binding,offset,limit,q["method"].as_str()==Some("ssa"))?
        },
        "data_flow"=>data_flow(ctx,tree,proc,offset,limit),
        "interprocedural_flow"=>interprocedural(ctx,tree,proc,offset,limit),
        "procedure_summary"=>procedure_summary(ctx,tree,proc,offset,limit)?,
        "signature_change"=>reverse.signature_change(ctx,tree,proc,q,offset,limit)?,
        "callees"=>json!({"procedure":key.value(),"coverage":coverage,"calls":page(sites(tree,proc).iter().map(|s|s.value(ctx,&key)).collect(),offset,limit)}),
        "callers"=>{
            reverse.ensure(tree)?;
            let include_unresolved=q["direct"].as_bool().unwrap_or(false);
            let mut result=json!({"procedure":key.value(),"coverage":coverage,"scannedProcedures":reverse.scanned,
                "includesUnresolvedNameMatches":include_unresolved,"index":reverse.stats(),
                "calls":reverse.callers(ctx,&key,include_unresolved,offset,limit)});
            if q["includeVirtual"].as_bool().unwrap_or(false){result["virtualCalls"]=reverse.virtual_callers(ctx,tree,&key,offset,limit);}
            result
        }
        "virtual_callers"=>{
            reverse.ensure(tree)?;
            json!({"procedure":key.value(),"index":reverse.stats(),"virtualCalls":reverse.virtual_callers(ctx,tree,&key,offset,limit),
                "coverage":"Additional possible callers via declared receiver types and actual inheritance. Excludes direct static targets, explicit parent calls, constructors and unresolved dynamic calls."})
        }
        "impact"=>{
            reverse.ensure(tree)?;
            let depth=q["depth"].as_u64().unwrap_or(2).clamp(1,5) as usize;
            let include_static=q["direct"].as_bool().unwrap_or(false);
            json!({"procedure":key.value(),"coverage":coverage,"index":reverse.stats(),
                "impact":reverse.impact(ctx,tree,&key,depth,limit.min(50),include_static,q["includeVirtual"].as_bool().unwrap_or(false))})
        }
        "callgraph"=>{
            let depth=q["depth"].as_u64().unwrap_or(2).clamp(1,5) as usize;
            let max_nodes=q["limit"].as_u64().unwrap_or(30).clamp(1,50) as usize;
            let mut queue=VecDeque::from([(key.clone(),0usize)]);
            let mut seen=BTreeSet::from([key.clone()]);
            let mut nodes=Vec::new();let mut edges=Vec::new();let mut truncated=false;
            while let Some((source,d))=queue.pop_front(){
                nodes.push(source.value());
                if d>=depth{continue;}
                let Some(p)=find(tree,&source)else{continue;};
                for s in sites(tree,p){
                    if edges.len()>=200{truncated=true;break;}
                    if let Some(target)=&s.target{
                        if !seen.contains(target){
                            if seen.len()>=max_nodes{truncated=true;}else{seen.insert(target.clone());queue.push_back((target.clone(),d+1));}
                        }
                    }
                    edges.push(s.value(ctx,&source));
                }
            }
            json!({"procedure":key.value(),"coverage":coverage,"depth":depth,"nodes":nodes,"edges":edges,"truncated":truncated})
        }
        _=>return Err("Unknown call query".into())
    };
    Ok(result)
}
