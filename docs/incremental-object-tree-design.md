# Incremental Object Tree feasibility and experiment (P0-2)

Date: 2026-12-16. Pinned SpacemanDMM revision: `a3889854c71b9a259a64092d8937fef60666e668`. This document separates three mechanisms that must not be conflated:

1. retained native worker/pinned observation (avoids repeated fresh parses for related queries);
2. restoration of derived reference shards (reuses bounded rows after a fresh full parse and equivalent inputs);
3. a genuinely incremental Object Tree (would update unchanged tree structure from a changed file without reparsing/replacing the full tree).

Only (1) and (2) are implemented today. This document defines the feasibility boundary and a concrete experiment for (3).

## Pinned upstream facts

- `dreammaker::ObjectTree` owns private `types: Vec<Type>`, a `by_path: BTreeMap<String, TypeIndex>` and `redirected_parent_types: Vec<TypeIndex>`; public access is read-oriented. `ObjectTreeBuilder` is the mutable build path used by `Parser` before `finish` evaluates constants, resolves parents/redirects, and publishes the tree.
- `Parser::parse_object_tree*` consumes the full preprocessor token stream, registers builtins, parses types/procedures and finalizes the tree. There is no pinned API to replace one file's declarations/procedure bodies and rebind all affected `TypeIndex`, `ProcRef`, constant, parent and annotation data.
- `DefineHistory::branch_at_file(file, context)` creates a preprocessor seeded from historical macro state at the start of one file. `Parser::parse_annotations_only` can then fill a fresh `AnnotationTree` for that file. DM-MCP already uses this in `PositionIndex::load` for bounded on-demand source annotations; it does not update the resident `ObjectTree`.
- `ObjectTree::drop_code` can discard procedure bodies, but it does not provide incremental reattachment or invalidation of declaration/constant/inheritance state.

Therefore a one-file annotation reparse is useful for navigation/reference evidence, but it is not an incremental Object Tree. Claiming incremental parsing requires an upstream or fork-supported tree update operation with explicit invalidation and semantic-equivalence checks.

## Experiment A: measure the existing derived path (no upstream change)

On both the fixture and the clean pinned BlueMoon checkout, record the following in separate cases:

1. **Fresh**: new worker, full DME parse, reference query.
2. **Retained**: same worker, repeated query and expected-fingerprint pagination.
3. **Annotation branch**: full DME parse once, then `branch_at_file` + `parse_annotations_only` for one changed file and a navigation/reference query using that annotation tree.
4. **Selective shard restore**: fresh full parse plus verified shard restoration after one procedure-body edit.

For each case record wall time, `nativeSemanticWorkerStarts`, parse/startup phase time, annotation branch time, reference shard builds/hits, peak working set, cache/bundle bytes, and exact output comparison against a clean rebuild. Do not count annotation reparse time as tree parsing speedup. Acceptance gate for automatic reuse is still: equivalent complete inputs or an explicit conservative fallback, no stale rows, and measured saved work.

Existing commands:

```powershell
python tests/benchmark_observations.py dist/app/dm-mcp.exe --runs 3 --output dist/observation-benchmark.json
python tests/benchmark_incremental.py dist/app/dm-mcp.exe --runs 3 --output dist/benchmark-incremental.json
python tests/benchmark_annotation_branch.py dist/app/dm-mcp.exe --runs 3 --output dist/annotation-branch-fixture.json
```

The annotation benchmark also accepts `--root`, `--dme`, `--type-path` and `--file` for a read-only project checkout. Native position responses expose `lastAnnotationLoad` (`cacheHit`, `branchMs`, `totalLoads`) for the load performed by the worker query that produced the response; values are advisory timing diagnostics, and a host graph-cache hit returns the original response metrics rather than a new measurement.

BlueMoon uses `tests/bluemoon.py` (`--native-navigation`, `--reference-cache`) and `tests/benchmark_annotation_branch.py --root <clean-checkout> --dme tgstation.dme --type-path /datum/controller/subsystem`; `benchmark_incremental.py` currently uses its generated edit fixture, and `benchmark_observations.py --root` covers pinned observation. Keep fixture and pinned-project measurements separate.

## Experiment B: worker-side derived overlay prototype (bounded, no upstream API change)

Prototype only in a diagnostic branch and keep production fallback to the clean parse:

1. Keep the pinned full parse as the canonical tree.
2. When the edit set is one `.dm` file and declaration/preprocessor fingerprints are unchanged, run `branch_at_file` annotations for that file and rebuild only its reference/call-site rows in a temporary side buffer.
3. Compare every affected query (navigation, callers/callees, references, diagnostics) against a fresh full parse on the existing edit matrix (procedure body, declaration, signature, macro, inheritance, bulk files).
4. Reject the overlay on any declaration, preprocessor, parent/constant, unsupported construct, truncated scan, or missing input-coverage condition.

This can reduce repeated annotation/reference work, but it still starts from a fresh full Object Tree. It must be labeled derived annotation reuse, not incremental Object Tree parsing.

## Experiment C: upstream incremental tree spike (required for genuine incremental parsing)

A minimal upstream spike must add an internal edit transaction rather than mutating `types` ad hoc:

- Input: changed file ID/path, old/new source bytes, observed declaration/procedure definition order and preprocessor history.
- Operation: parse one file in an isolated context, validate affected incoming includes/macros and declaration/parent changes, then apply a transaction to the existing `ObjectTreeBuilder`-equivalent state.
- Invalidation: update `by_path`, lexical `children`, `parent_type`/`redirected_parent_types`, procedure groups/indices and all dependent constant/override state. If any dependent declaration or parent chain changes, either rebuild the closed affected dependency set or fall back to a full parse.
- Compatibility: stable SymbolIds must remain path/index-based; source locations and `ProcRef.index()` must be deterministic; procedure/source ranges and annotation file IDs must match a clean parse. Constant evaluation and builtins must be rerun on the affected closure.
- Bounds: reject edits whose affected closure exceeds a configured budget; expose `incremental`, `fallback_reason`, `reparsed_files`, `reused_types`, `reused_procs` and revision evidence.
- Acceptance: byte-for-byte semantic projections (type/member/procedure inventory, parents, constants, call/reference rows, diagnostics) equal a clean parse for positive, negative and boundary edits, including CRLF/LF, include changes, macro redefinition, duplicate declaration, reparenting and deletion.

Decision gate: implement genuine incremental parsing only if the spike demonstrates a stable internal update contract and measurable savings with clean equivalence. Until then, the host continues to invalidate and fully reparse, while bounded annotation branching and verified reference-shard restoration remain explicitly labeled as derived reuse.
