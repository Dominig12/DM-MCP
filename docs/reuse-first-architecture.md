# ADR: DM-MCP reuse-first semantic architecture

Decision: 2026-12-17. Status: accepted direction; first breaking replacement implemented, CI pending. Supersedes the custom compiler-framework expansion in the earlier master prompt and static-analysis-solver.md.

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
| Petgraph | Dominators, SCC, traversal and other generic graph algorithms | First generic candidate; use to replace actual maintained code or as differential oracle if bounded behavior and dependency lock permit |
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

## Next batches

1. Run Core Windows/Linux and pinned BlueMoon on the integrated SHA. Fix build/test defects, not by weakening safety assertions. Test first-use summary vs diagnostics reuse, paging, revision rejection, unresolved and builtin cases; measure cold/warm checker time, RSS, calls and JSON bytes.
2. Run identical agent tasks with/without DM-MCP and measure outcome, input/output tokens (when available), calls, context bytes, latency and correct changes. Prioritize a compact inspect/impact context operation and edit-time latency over compiler completeness.
3. Compare DreamChecker call/type evidence with the existing resolver. Replace redundant *read-only* implementations outright where coverage is useful and conservative; retain only required unresolved/source-origin evidence. Expose upstream type/assumption information if needed rather than duplicating DM-specific rules.
4. Evaluate Petgraph against current bounded graph code; require actual deletion/simplification, stable deterministic results, resource budgets, pinned dependencies/license compatibility and CI. Evaluate SPARTA/Datafrog only for measured unsolved workloads. Evaluate Salsa on measured derived queries; keep full-parse fallback and do not claim incremental Object Tree parsing.
5. Freeze public contracts for RC, audit write/process/file surfaces, run real client and clean installation/update on Windows/Linux, and record BlueMoon edit-time benchmark. Do not require full language/compiler parity or publish 1.0 without approval.

The latest verified pre-cut release is v0.1.184 at 8209afd. This decision does not assert local build or CI success for the new implementation.
