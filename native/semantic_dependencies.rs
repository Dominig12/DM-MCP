// SPDX-License-Identifier: GPL-3.0-or-later
use super::position_index::{field_id, proc_id, type_id};
use super::preprocessor_index::path_key;
use dreammaker as dm;
use dm::objtree::{ObjectTree, TypeRef};
use serde_json::{Value, json};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::path::Path;

const MAX_PROJECT_EDGES: usize = 32_768;
const MAX_PROJECT_BYTES: usize = 4 * 1024 * 1024;
const MAX_REFERENCE_BYTES: usize = 512 * 1024;
const MAX_WORK: usize = 1_000_000;

#[derive(Eq, Ord, PartialEq, PartialOrd)]
struct Edge {
    dependent: String,
    provider: String,
    kind: &'static str,
    dependent_symbol: Option<String>,
    provider_symbol: String,
}

impl Edge {
    fn value(&self) -> Value {
        json!({"dependent":self.dependent,"provider":self.provider,"kind":self.kind,
            "dependentSymbol":self.dependent_symbol,"providerSymbol":self.provider_symbol})
    }
}

pub(super) struct Dependencies<'a> {
    ctx: &'a dm::Context,
    edges: BTreeSet<Edge>,
    paths: HashMap<dm::FileId, String>,
    bytes: usize,
    max_bytes: usize,
    work: usize,
    truncated: bool,
    unresolved_calls: usize,
}

impl<'a> Dependencies<'a> {
    fn new(ctx: &'a dm::Context, max_bytes: usize) -> Self {
        Self {ctx, edges: BTreeSet::new(), paths: HashMap::new(), bytes: 0, max_bytes,
            work: 0, truncated: false, unresolved_calls: 0}
    }

    fn path(&mut self, location: dm::Location) -> Option<&str> {
        if location.is_builtins() || location.file == dm::FileId::UNKNOWN {
            return None;
        }
        Some(self.paths.entry(location.file)
            .or_insert_with(|| path_key(&self.ctx.file_path(location.file))).as_str())
    }

    pub(super) fn step(&mut self) -> bool {
        self.work += 1;
        self.truncated |= self.work > MAX_WORK;
        !self.truncated
    }

    pub(super) fn add(&mut self, dependent: dm::Location, provider: dm::Location, kind: &'static str,
        dependent_symbol: Option<String>, provider_symbol: String) {
        let Some(dependent) = self.path(dependent).map(str::to_owned) else { return; };
        let Some(provider) = self.path(provider).map(str::to_owned) else { return; };
        self.add_paths(dependent, provider, kind, dependent_symbol, provider_symbol);
    }

    fn add_paths(&mut self, dependent: String, provider: String, kind: &'static str,
        dependent_symbol: Option<String>, provider_symbol: String) {
        // Same-file symbol relationships are useful to symbol queries, even
        // though they cannot expand invalidation to another file.
        let edge = Edge {dependent, provider, kind, dependent_symbol, provider_symbol};
        if self.truncated || self.edges.contains(&edge) { return; }
        let bytes = edge.value().to_string().len() + 1;
        if self.edges.len() == MAX_PROJECT_EDGES || self.bytes + bytes > self.max_bytes {
            self.truncated = true;
            return;
        }
        self.bytes += bytes;
        self.edges.insert(edge);
    }

    pub(super) fn unresolved_call(&mut self) {
        self.unresolved_calls += 1;
    }

    fn value(&self) -> Value {
        json!({"edges":self.edges.iter().map(Edge::value).collect::<Vec<_>>(),
            "truncated":self.truncated,"unresolvedCalls":self.unresolved_calls})
    }
}

// Scope relationships come from the finished ObjectTree. The source of a
// member can differ from the source of the type header that established it.
pub(super) fn project(ctx: &dm::Context, tree: &ObjectTree, files: &[Value]) -> Result<Value, String> {
    if files.is_empty() || files.len() > 8 { return Err("Select one to eight dependency files".into()); }
    let selected = files.iter().map(|file| file.as_str().map(|file| path_key(Path::new(file)))
        .ok_or("Expected dependency file path")).collect::<Result<HashSet<_>, _>>()?;
    let mut index = Dependencies::new(ctx, MAX_PROJECT_BYTES);
    'types: for ty in tree.iter_types() {
        if !index.step() { break; }
        if let Some(parent) = ty.parent_type_without_root() {
            index.add(ty.location, parent.location, "inheritance",
                Some(type_id(&ty.path)), type_id(&parent.path));
        }
        for (name, field) in &ty.vars {
            if !index.step() { break 'types; }
            let source = field.value.location;
            if source.is_builtins() || source.file == dm::FileId::UNKNOWN { continue; }
            if let Some((parent, value)) = ty.parent_type_without_root()
                .and_then(|parent| super::position_index::resolve_var(parent, name.as_str())) {
                if !value.is_builtins() {
                    if let Some(target) = field_id(ctx, parent, name.as_str(), value) {
                        index.add(source, value, "field_override", field_id(ctx, ty, name.as_str(), source), target);
                    }
                }
            }
            if !ty.is_root() && source.file != ty.location.file {
                index.add(source, ty.location, "member_owner", field_id(ctx, ty, name.as_str(), source), type_id(&ty.path));
            }
        }
        for proc in ty.iter_self_procs() {
            if !index.step() { break 'types; }
            let source = proc.location;
            let symbol = proc_id(&ty.path, proc.name(), proc.index());
            if let Some(parent) = proc.parent_proc() {
                let parent_id = proc_id(&parent.ty().path, parent.name(), parent.index());
                index.add(source, parent.location, "procedure_override", Some(symbol.clone()),
                    parent_id.clone());
                if parent.ty() != ty {
                    // A change to an observed override can affect callers
                    // that depend on the ancestor's potential dispatch set.
                    index.add(parent.location, source, "dispatch_override_candidate", Some(parent_id), symbol.clone());
                }
            }
            if !ty.is_root() && source.file != ty.location.file {
                index.add(source, ty.location, "member_owner", Some(symbol), type_id(&ty.path));
            }
            if index.path(source).is_some_and(|path| selected.contains(path)) {
                super::call_analysis::dependency_sites(tree, proc, &mut index);
            }
        }
    }
    Ok(index.value())
}

// Observe the identities already resolved by the shard. Local and parameter
// uses stay inside the source file; they remain available in the shard rows.
pub(super) fn references<'a>(ctx: &dm::Context, tree: &ObjectTree, source: &Path,
    symbols: impl Iterator<Item = &'a String>) -> Value {
    let dependent = path_key(source);
    let mut index = Dependencies::new(ctx, MAX_REFERENCE_BYTES);
    for symbol in symbols {
        if !index.step() { break; }
        let Ok(parts) = serde_json::from_str::<Value>(symbol) else { continue; };
        let provider = match parts[1].as_str() {
            Some("type") => {
                let path = parts[2].as_str().unwrap_or("");
                tree.find(if path == "/" { "" } else { path })
                    .and_then(|ty: TypeRef<'_>| index.path(ty.location)).map(str::to_owned)
            }
            Some("var") => parts[3].as_str().map(|file| path_key(Path::new(file))),
            Some("var_effective") => parts[4].as_str().map(|file| path_key(Path::new(file))),
            _ => None,
        };
        if let Some(provider) = provider {
            index.add_paths(dependent.clone(), provider, "resolved_reference", None, symbol.clone());
        }
    }
    index.value()
}
