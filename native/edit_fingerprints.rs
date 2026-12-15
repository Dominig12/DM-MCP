// SPDX-License-Identifier: GPL-3.0-or-later
use dreammaker as dm;
use dm::objtree::ObjectTree;
use dm::preprocessor::DefineHistory;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::fmt::{self, Write};
use std::path::Path;

const MAX_PROCEDURES: usize = 500_000;
const MAX_MACRO_INTERVALS: usize = 250_000;
const MAX_DETAIL_ROWS: usize = 16_384;
const MAX_DETAIL_BYTES: usize = 512 * 1024;
const MAX_EXPORT: usize = 4 * 1024 * 1024;
const MAX_HASH_BYTES: usize = 1536 * 1024 * 1024;

#[derive(Default)]
struct Hash(Sha256);

impl Hash {
    fn record(&mut self, value: impl fmt::Debug, remaining: &mut usize) -> Result<(), &'static str> {
        writeln!(DigestWriter(&mut self.0, remaining), "{value:?}").map_err(|_| "fingerprint_byte_limit")
    }

    fn finish(self) -> String {
        format!("{:x}", self.0.finalize())
    }
}

// Use the pinned AST's Debug representation as an analyzer-versioned input.
// Stream it into the digest so large procedures never require a second AST
// or a temporary string proportional to the expanded body.
struct DigestWriter<'a>(&'a mut Sha256, &'a mut usize);

impl Write for DigestWriter<'_> {
    fn write_str(&mut self, text: &str) -> fmt::Result {
        *self.1 = self.1.checked_sub(text.len()).ok_or(fmt::Error)?;
        self.0.update(text.as_bytes());
        Ok(())
    }
}

pub(super) fn observe(ctx: &dm::Context, tree: &ObjectTree, history: &DefineHistory, q: &Value) -> Value {
    match fingerprints(ctx, tree, history, q) {
        Ok(result) if result.to_string().len() <= MAX_EXPORT => result,
        Ok(_) => json!({"status":"fingerprint_export_limit"}),
        Err(reason) => json!({"status":reason}),
    }
}

fn path_set(files: &[Value], max: usize) -> Result<HashSet<String>, &'static str> {
    if files.len() > max { return Err("fingerprint_file_limit"); }
    files.iter().map(|file| file.as_str().map(|file| super::preprocessor_index::path_key(Path::new(file)))
        .ok_or("invalid_fingerprint_file")).collect()
}

fn fingerprints(ctx: &dm::Context, tree: &ObjectTree, history: &DefineHistory, q: &Value) -> Result<Value, &'static str> {
    let selected = path_set(q["files"].as_array().ok_or("missing_fingerprint_files")?, 8)?;
    let scope = q["bodyFiles"].as_array().map(|files| path_set(files, 72)).transpose()?;
    let mut budget = MAX_HASH_BYTES;
    let mut paths = HashMap::new();
    let mut declaration = Hash::default();
    let mut path_count = 0;
    let mut failed = false;
    ctx.files().for_each(|path| {
        if failed { return; }
        // Location values inside the upstream projections use FileId.
        // Include the ordered registry and spelling in their digest domain.
        failed = declaration.record(path, &mut budget).is_err();
        path_count += 1;
        if let Some(id) = ctx.files().get_id(path) {
            if path.extension().is_some_and(|ext| ext.eq_ignore_ascii_case("dm")) {
                paths.insert(id, super::preprocessor_index::path_key(path));
            }
        }
    });
    if failed { return Err("fingerprint_byte_limit"); }
    declaration.record(("files", path_count), &mut budget)?;

    // DefineHistory::finalize gives unterminated definitions a synthetic
    // end column in randomized name order. Group by name and preserve each
    // name's interval iteration order, which also preserves shadow stacks.
    let mut macros = BTreeMap::new();
    for (i, (span, (name, define))) in history.iter().enumerate() {
        if i >= MAX_MACRO_INTERVALS { return Err("fingerprint_macro_limit"); }
        macros.entry(name.as_str()).or_insert_with(Vec::new).push((span, define));
    }
    let mut preprocessor = Hash::default();
    for (name, definitions) in macros {
        for (span, define) in definitions {
            let end = (span.end.file != dm::FileId::UNKNOWN || span.end.line != u32::MAX).then_some(span.end);
            preprocessor.record((name, span.start, end, define), &mut budget)?;
        }
    }
    let mut proc_count = 0;
    for ty in tree.iter_types() {
        let parent = ty.parent_type().map(|parent| parent.get().path.as_str());
        declaration.record(("type", &ty.path, parent, ty.location), &mut budget)?;
        for (name, field) in &ty.vars {
            let declared = field.declaration.as_ref().map(|d| (d.location, &d.var_type));
            declaration.record(("field", name.as_str(), declared, field.value.location,
                &field.value.expression, &field.value.constant), &mut budget)?;
        }
        for (name, group) in &ty.procs {
            let declared = group.declaration.as_ref().map(|d| (d.location, d.kind, &d.return_type, d.flags));
            declaration.record(("procedure", name.as_str(), declared), &mut budget)?;
            for (index, proc) in group.value.iter().enumerate() {
                proc_count += 1;
                if proc_count > MAX_PROCEDURES { return Err("fingerprint_procedure_limit"); }
                declaration.record((index, proc.location, &proc.parameters), &mut budget)?;
            }
        }
    }

    let declarations = declaration.finish();
    let preprocessor = preprocessor.finish();
    let changed = if q["expectedDeclarations"].as_str().is_some_and(|expected| expected != declarations) {
        Some("declaration_changed")
    } else if q["expectedPreprocessor"].as_str().is_some_and(|expected| expected != preprocessor) {
        Some("preprocessor_changed")
    } else {
        None
    };
    if let Some(reason) = changed {
        return Ok(json!({"status":reason,"version":1,"declarations":declarations,"preprocessor":preprocessor}));
    }

    let mut bodies: BTreeMap<&str, Hash> = paths.values()
        .filter(|file| scope.as_ref().is_none_or(|scope| scope.contains(*file)))
        .map(|file| (file.as_str(), Hash::default())).collect();
    let mut procedures = Vec::new();
    let mut all_bodies = Hash::default();
    let mut detail_bytes = 0;
    let mut detail_truncated = false;
    for ty in tree.iter_types() {
        for (name, group) in &ty.procs {
            for (index, proc) in group.value.iter().enumerate() {
                let Some(file) = paths.get(&proc.location.file) else { continue; };
                let Some(file_digest) = bodies.get_mut(file.as_str()) else { continue; };
                let mut digest = Hash::default();
                digest.record((&proc.body_range, &proc.code), &mut budget)?;
                let body = digest.finish();
                let definition = (&ty.path, name.as_str(), index, &body);
                all_bodies.record(definition, &mut budget)?;
                file_digest.record(definition, &mut budget)?;
                if !detail_truncated && selected.contains(file) {
                    if procedures.len() >= MAX_DETAIL_ROWS || ty.path.len() + name.len() > 16_000 {
                        detail_truncated = true;
                    } else {
                        let row = json!({"file":file,"symbolId":super::position_index::proc_id(&ty.path,name.as_str(),index),
                            "fingerprint":body});
                        detail_bytes += row.to_string().len() + 1;
                        if detail_bytes > MAX_DETAIL_BYTES {
                            detail_truncated = true;
                        } else {
                            procedures.push(row);
                        }
                    }
                }
            }
        }
    }
    let file_rows = bodies.into_iter().map(|(file, digest)| json!([file,digest.finish()])).collect::<Vec<_>>();
    Ok(json!({"status":"observed","version":1,"declarations":declarations,"implementations":all_bodies.finish(),
        "implementationScope":if scope.is_some(){"selected_and_changed"}else{"project"},
        "preprocessor":preprocessor,"files":file_rows,"procedures":procedures,"proceduresTruncated":detail_truncated,
        "hashedBytes":MAX_HASH_BYTES-budget}))
}
