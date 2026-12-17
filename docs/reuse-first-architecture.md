# ADR: DM-MCP reuse-first semantic architecture

Decision: 2026-12-17. Status: accepted direction; DreamChecker cut CI-verified on `5107d12`, Petgraph cut CI-verified on `6874ee4` (Core #186 and BlueMoon #173). Third cut CI-verified on `496020f` (Core #187 and BlueMoon #174). Fourth cut `b72008d` CI-verified (Core #188 and BlueMoon #175). Fifth cut CI-verified on `5c9bc8d` (Core #189 and BlueMoon #176). Sixth cut `acd0466` CI-verified (Core #190 and BlueMoon #177). Seventh cut implemented pending CI. Supersedes the custom compiler-framework expansion in the earlier master prompt and static-analysis-solver.md.

## Product goal

Provide AI agents compact, current, reliable DM context with fewer calls/tokens and faster edit-feedback loops. Do not build a Roslyn replacement. No compatibility requirement before 1.0. Keep DreamMaker/DreamDaemon authoritative. BlueMoon is a fixture, not a core dependency.

## Responsibilities and adoption policy

| Component | Responsibility | Decision |
| --- | --- | --- |
| .NET MCP host | MCP API, revisions, IPC, permissions, transactions, recovery, runtime/build, context orchestration | Keep |
| SpacemanDMM dreammaker | Parsing, preprocessor, annotations, Object Tree, type/member lookup | Keep pinned a3889854c71b9a259a64092d8937fef60666e668 |
| DreamChecker (same checkout) | Existing DM-specific call/type-expression/argument/violation analysis and diagnostics | Reuse via small pinned source adapter; shared lazy pass |
| dmm-tools | Maps/resources | Keep existing bounded adapter |
| DM-MCP semantic adapter | Canonical IDs, source locations, revision/coverage contracts, unresolved syntax inventory, bounded statement CFG, source-origin and write safety | Keep only necessary logic; upstream facts alone never authorize writes |
| Petgraph | Dominators, traversal and other generic graph algorithms | Adopted: pinned 0.6.5 replaces CFG DFS/postorder and immediate dominators; SCC only where actually needed |
| SPARTA | Abstract domains and fixed points | Optional; Rust API maturity, resource limits and payoff must justify adoption; no new interpreter merely to use library |
| Salsa | Incremental derived query dependency tracking | Candidate after edit-time profiling; cannot make upstream Object Tree incrementally editable |
| Datafrog | Relational/fixed-point fact propagation | Optional for measured dependency workloads, not a second query engine by default |
| Analyssa | Generic SSA/analysis framework | Research only; binary-oriented lowering and API stability may cost more than reuse |
| OpenDream | Comparative DM semantics, compiler/runtime fixtures | Reference only; do not replace BYOND authority or add second production backend |
| Cranelift | Compiler IR/CFG | Not planned without specific measurable need |

Links: [DreamChecker pinned source](https://github.com/SpaceManiac/SpacemanDMM/blob/a3889854c71b9a259a64092d8937fef60666e668/crates/dreamchecker/src/lib.rs), [petgraph](https://github.com/petgraph/petgraph), [SPARTA](https://github.com/facebook/SPARTA), [Salsa](https://github.com/salsa-rs/salsa), [Datafrog](https://github.com/rust-lang/datafrog), [analyssa](https://docs.rs/crate/analyssa/latest), [OpenDream](https://github.com/OpenDreamProject/OpenDream).

## First breaking cut

Remove the bespoke transitive parameter-mask/exception solver and experimental linear/structured CFG differential solver entirely. Do not maintain dual implementations. Retain the graph IR needed by CFG/dominance/reaching definitions/SSA and remove unused expression/statement copies. The existing procedure summary tool now has a new DreamChecker evidence contract; previous return/throw parameter masks, recursive channel summaries and cfgDifferential are not available. This is a deliberate functionality reduction in favor of useful upstream evidence, NOT equivalent analysis.

The build script checks exact anchors against the pinned source, retains the existing upstream public run/run_cli APIs, and adds a child module copied from native/dreamchecker_export.rs. The existing upstream analysis pass produces diagnostics and moves its call, type-expression and recorded violation maps into Facts; no second traversal. The retained semantic worker holds Facts lazily, bounded query pages and effects are returned; whole-project first-use checker cost and retained map memory must be measured. A new worker/revision gets new facts. No additional cargo dependencies or license change. Both worker sources and the upstream patch remain distributed with GPL corresponding source.

Never claim that the upstream call tree is exhaustive or exact runtime dispatch. `exact_static` means the upstream `is_exact` flag; `virtual_candidate` means a non-exact selected target (including unscoped calls, even in a root procedure), not an enumerated override set. Return-type entries are annotations/type expressions, not whole-procedure inferred runtime types. Recorded direct violations are positive evidence, not a proof of absence/purity or complete side-effect summaries. New-context flags are upstream observations, not scheduler or cross-domain exception guarantees. Unknown operations remain possible. Existing syntax-based navigation/references/dependencies and refactoring safety paths are retained pending measured, equivalence-tested replacements; do not silently substitute linter facts into write receipts.

## Second breaking cut: Petgraph

Replace bespoke reachability, reverse postorder and Cooper-Harvey-Kennedy immediate-dominator implementation with the pinned Petgraph library. The adapter projects existing node IDs/edges into one bounded directed graph per query. SSA uses the same library-backed dominance projection, while DM-specific flow construction, reachable predecessor/frontier projection, single-binding transfer semantics and worklist budgets remain. No parallel legacy graph algorithm. The independent set-intersection dominance oracle and SSA-vs-reaching-definitions tests are retained, with backend assertions added.

Petgraph 0.6.5 and fixedbitset 0.4.2 are exact registry versions with checksums; reuse the existing locked indexmap rather than changing the upstream revision. The versions are selected for the minimal dependency footprint, not claimed latest. Both are MIT OR Apache-2.0, with notices shipped by the build. Graph admission is capped at 4,096 nodes and 16,384 edges. Frontier work/entries retain the 4,000,000/131,072 ceilings. Petgraph does not expose a cancellation or iteration hook for simple_fast, so the former internal dominance work counter is removed; the graph caps plus host query timeout/discard govern that library call. Do not treat frontierWork as total solver work. This changes the pre-1.0 diagnostic contract and may change traversal-local SSA numbering, not the modeled dominance relation. Verify deterministic pages and the independent oracle in CI.

## Third cut: one source for outgoing semantic graphs

`dm_get_call_graph` now consumes the same retained DreamChecker fact map as `dm_get_procedure_summary` and diagnostics; the old recursive AST-walk graph query is deleted. Bounded BFS is orchestration over upstream facts, not another call resolver. Shared edge projection includes source identity, target, receiver, static dispatch classification, new-context/inherited-receiver flags and builtin evidence. Builtins are edges only (unless explicitly selected as the root), without source SymbolId. Limits: depth 1–5, 50 nodes, 200 edges and 100,000 aggregate item bytes; depth boundary and truncated are distinct. Unknown/dynamic targets may be absent. At this third-cut checkpoint, the source-aware reverse index still served caller/impact, source references and write-safety evidence. The fourth cut below replaces its public graph role; `dm_get_callees` remains syntactic inventory. Do not silently use the upstream selected-target graph for authorization. Tests compare graph root edges to summary, check exact source IDs, recursion, node/depth limits, cache reuse and revision checks.

## Fourth cut: incoming graph and change impact from the same facts

Public `dm_get_callers`, `dm_get_virtual_callers` and `dm_get_change_impact` now consume a lazy reverse projection of the retained DreamChecker call tree. Source/ordinal handles point into existing facts; deterministic ordering, 2M observed-site and 500K procedure caps, and no AST traversal for normal graph queries. The previous AST-based impact BFS is deleted. Hierarchy expansion uses observed non-exact edges and bounded actual-parent walks; it is not complete runtime dispatch. Limits are explicit (128 ancestors, 100K examined sites, 50 affected nodes, 100K affected-item bytes). Unresolved/dynamic calls may be missing; old unresolved impact counts are intentionally removed rather than fabricated.

The old reverse index is now a **source-evidence index**, retained for native references, signature/parameter checks and explicit `includeUnresolved` requests. Its internal method is renamed `syntax_callers`; the public caller response adds a separate `syntaxCalls` and `syntaxIndex` only when requested. It must not be used as an automatic fallback for semantic graphs and upstream graph facts must not authorize writes. `dm_get_callees` remains source syntax inventory. Public virtual and syntax-reference virtual pages can differ by design. No new external dependency. Tests verify inverse edges against the outgoing summary, deterministic pages, bounded cycles, revision rejection, hierarchy candidates, and separate syntax evidence.

## Fifth cut: retire compiler-only data-flow machinery

Remove the standalone `dm_get_ssa` and `dm_get_reaching_definitions` tools, their entire local fixed-point/SSA engine, selected-binding visibility tracking, expression-effect interpretation and binding-selector contracts. No legacy fallback, no experimental substitute solver. Keep the existing statement CFG, Petgraph immediate dominance and independent dominance oracle, structural lexical/goto evidence, lightweight AST assignment inventory, one-hop argument evidence, DreamChecker graphs, native references and write-safety mechanisms. Former RD/SSA fixtures now exercise CFG and dominance; only retired-contract assertions are removed. This is a deliberate capability reduction, not semantic equivalence to another library. Reintroduce specialized data-flow only for a demonstrated agent workflow need, preferably through a ready framework.

The practical replacement is the expanded `dm_get_procedure_summary`: selected source location/body range, parameter names/type paths/default-presence (32 parameters/16 KB item budget), parent target, existing DreamChecker facts, and optional first incoming caller page (`includeCallers: true`) using the same retained checker pass/reverse projection. Later caller pages remain in `dm_get_callers`. This reduces context acquisition calls without adding a tool. 116 registered tools, eight groups. No new dependency. Preserved syntax/reference/refactoring proofs are intentionally independent of the upstream graph.

## Sixth cut: standard response cache and one syntactic call contract

Use Microsoft.Extensions.Caching.Memory 10.0.0, aligned with the host's .NET 10 dependency family, behind one small typed adapter for both response caches. Retire duplicated dictionary admission, character accounting and clear-on-pressure eviction code. Independent LSP/native cache instances retain their worker lifetimes. SizeLimit is 2M charged character units, each entry at least 15,625 units (128 entries maximum); reject a key+value over 1M characters. Library admission/compaction is best effort, not a guarantee of hit ratio or OS memory limit. Telemetry names change to cacheChargedChars/graphCacheChargedChars and cacheBackend. Keep existing revision checks, worker drops, gates, reference-shard receipts and persistent cache safety; no Salsa or incremental Object Tree claim.

Retire dm_get_interprocedural_flow. Its useful syntactic argument metadata moves to dm_get_callees(includeArguments: true). Delete the remaining direct scalar return dependency solver, including computation during signature/parameter review. Preserve all argument mapping, named-label, effect, literal and omission evidence used by refactoring. No fallback legacy tool. 115 tools across eight groups. Regression coverage keeps named/opaque/implicit/positional argument cases and all write safety tests; add library cache bounds and repeat equivalence.

## Seventh cut: one graph projection and fewer compiler-only contracts

Retire standalone dm_get_data_flow, including its visitor overlay, event collector and assignment/return projection. Keep the bounded expression-input helper used by argument and signature review, and all variable read/write, binding, type-move and source reference evidence. No equivalent public data-flow replacement is claimed. Consolidate dm_get_dominators into dm_get_control_flow(includeDominance: true); one structural graph build and one node page, enriched with immediate dominator, predecessors, children and frontier using existing Petgraph. Keep independent dominance oracle and node-page equivalence tests. Consolidate dm_get_virtual_callers into dm_get_callers(includeVirtual: true); the virtual candidate page and impact semantics are unchanged. 112 public tools in eight groups. No new dependencies, no legacy aliases. Update active documentation; historical cut descriptions remain history.

## Next batches

1. DreamChecker cut at 5107d12 passed Core #185 on Windows/Linux and BlueMoon #172 including real BYOND. Petgraph `6874ee4` passed Core #186 on Windows/Linux and BlueMoon #173. Third cut `496020f` passed Core #187 on Windows/Linux and BlueMoon #174. Fourth cut `b72008d` passed Core #188 on Windows/Linux and BlueMoon #175. Fifth and sixth cuts passed all CI; verify seventh cut on its exact SHA. Fix build/test defects, not by weakening safety assertions. Measure cold/warm checker time, RSS, calls and JSON bytes.
2. Run identical agent tasks with/without DM-MCP and measure outcome, input/output tokens (when available), calls, context bytes, latency and correct changes. Prioritize a compact inspect/impact context operation and edit-time latency over compiler completeness.
3. Compare DreamChecker call/type evidence with the existing resolver. Replace redundant *read-only* implementations outright where coverage is useful and conservative; retain only required unresolved/source-origin evidence. Expose upstream type/assumption information if needed rather than duplicating DM-specific rules.
4. Petgraph now owns the generic CFG traversal and dominance functions; extend its use only where it deletes real duplication. Evaluate SPARTA/Datafrog only for measured unsolved workloads. Evaluate Salsa on measured derived queries; keep full-parse fallback and do not claim incremental Object Tree parsing.
5. Freeze public contracts for RC, audit write/process/file surfaces, run real client and clean installation/update on Windows/Linux, and record BlueMoon edit-time benchmark. Do not require full language/compiler parity or publish 1.0 without approval.

The latest fully verified baseline is `acd0466` (Core #190 and BlueMoon #177). No local build or CI success is claimed for the seventh cut.

## Repository intelligence priority

See [repository-intelligence.md](repository-intelligence.md). Shift from speculative compiler capabilities to broad exploration, compact context and measured agent workflows. General repo tools stay in the host and do not start semantic workers. Semantic table projection belongs to the existing native Object Tree; no duplicate DM parser.
