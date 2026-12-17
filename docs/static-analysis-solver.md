# Shared static-analysis solver and interprocedural exception channels

**Historical design, superseded:** [reuse-first architecture](reuse-first-architecture.md) retires the custom procedure-summary engines and expression IR. The fifth reuse-first cut also retires the RD/SSA worklist and its binding/effect overlay; CFG/Petgraph dominance remain. do not continue the migration plan below. This file records previous implementation evidence, not the current public summary contract.

Date: 2026-12-17. Scope: audit of the current CFG and procedure-summary implementations, the bounded solver foundation added in this batch, and the staged path toward one reusable analysis engine. This document records implementation boundaries rather than claiming a finished unified solver.

## Current architecture audit

There are two analysis engines today:

1. **Statement-level CFG (`native/control_flow.rs`)**. `Builder` creates deterministic procedure-local nodes and typed edges for entry/exit/unknown, expressions/declarations, structured loops, switches, labels, resolved same-block gotos and explicit try/catch/throw/CRASH regions. It enforces 4,096 nodes, nesting depth 128 and explicit unsupported constructs. Existing queries build this CFG and run separate algorithms: dominance uses Cooper-Harvey-Kennedy with work/frontier budgets; reaching definitions and SSA pruning previously used hand-written queues inside their query functions. The CFG does not model expression-level short circuiting, implicit runtime exceptions, calls as exceptional edges, scheduling, or spawn bodies.
2. **Structured procedure summaries (`native/call_analysis.rs`)**. A demand-driven recursive AST walker maintains lexical parameter/local masks, structured branches/loops/switches/try-catch state, predicate dependencies and a query-local memo. Recursive exact-global-call SCCs are solved by bounded synchronous monotone rounds. Before this batch it modeled only intra-procedural explicit throws and treated calls purely as normal-return value dependencies. It rejects labeled jumps/goto, multiple catch parameters, virtual/dynamic dispatch, defaults/omitted arguments, named arguments, implicit return and nonlocal writes/reads.

The duplicate traversal is a real maintenance risk: loop fixed points, switch ordering, lexical shadowing, predicate tainting, throw/catch environment joins and budget accounting are implemented twice with different IR and output contracts. The structured walker is nevertheless currently the only engine with expression dependency masks, catch-binding state, recursive summary convergence and cross-procedure exception channels.

## Unified semantic IR extraction and independent review fixes (2026-12-17)

The first shared semantic IR slice now lives in `native/semantic_ir.rs`. CFG construction and its consumers no longer own private node/edge/effect/statement copies: the shared IR carries deterministic node IDs, typed edge categories, lexical block IDs, procedure identity, execution-domain records and linear statement/expression slots. `ProcedureIr` is built from the CFG builder with the canonical version-1 procedure SymbolId and explicit parameter list; the first domain is `synchronous_root` (id 0, parentId null, entry/exit/unknown sentinel IDs, launchNode null). `dm_get_control_flow`, `dm_get_dominators`, `dm_get_reaching_definitions` and `dm_get_ssa` consume `ProcedureIr` and expose `semanticIrVersion: 1`; CFG nodes expose `domainId: 0` and `lexicalScopeId`. C-style for initializer/condition/increment/body nodes, iterator binding/header/body scopes and catch binding/body scopes have distinct synthetic lexical blocks; iterator input expressions remain in the enclosing scope. Spawn execution domains and expression-level CFG nodes are still not implemented, so `schedulingModeled` remains false and spawn bodies remain opaque.

`semantic_ir::summarize_structured_subset` is the first CFG-based procedure-summary solver. It walks the synchronous CFG from entry, follows acyclic sequential edges, and computes conservative parameter-dependency masks for straight-line declarations, plain scalar assignments, acyclic structured `if`/`else` branch joins, lexical locals and explicit returns over scalar expressions (unioning referenced parameter masks, including both operands/branches of `&&`/`||`/ternary). Each conditional arm is solved independently from the shared outer environment; only pre-existing bindings survive the join, so branch-local declarations stay scoped, while shadowed parameters remain rejected as ambiguous. It rejects loops/switch/calls/throw/crash/varargs/labeled jumps and unsupported statements rather than approximating them. The path solver still uses a flat string-name environment for this restricted subset and does not yet consume lexical block IDs as binding identities; that is a deliberate migration limitation until declaration slots/version IDs are introduced. Extraction and traversal are bounded: shared 8,192-node expression work, depth-64 expression bounds and a separate 8,192-node CFG visit budget prevent eager copies or path explosion from bypassing the summary limits; the subset mirrors the 16-parameter, 64-local and 64-statement limits. `dm_get_procedure_summary` adds a root-only `cfgDifferential` diagnostic (`subset: "structured_scalar_v1"`) comparing normalized AST and CFG channel snapshots (`normal`, `returnMask`, `returnControlMask`, `throw`, `throwMask`, `throwSelectionMask`, `crash`). Statuses are `equivalent`, `mismatch`, `unsupported_subset` (structured reason and optional `astReason`) and `unsupported_ast`; `cfg` channels are included only when the subset actually succeeded. The structured AST engine remains the default summary provider until equivalence is demonstrated on the broader construct set.

Two independent read-only reviews of the prior delivered baseline and the IR slice found concrete defects; all confirmed defects were fixed with regression fixtures in `tests/navigation.py`:

- Expression extraction is now budgeted and depth-bounded, including for CFG consumers that do not request a summary; varargs, local capacity and statement capacity are aligned with the structured contract, and lexical scope IDs cover for/iterator/catch bindings rather than inheriting the enclosing block.
- Structured summary expression evaluation now preserves left-to-right ordering across operands, arguments and nested calls, models short-circuit `&&`/`||` completion/throw selection conservatively, and tracks callee normal-completion selection separately from return-value masks so always-completing calls do not overtaint callers.
- Fault-selected `if` conditions, `switch` inputs/case expressions and aborted switch cases taint surviving continuations; testless `for` loops retain conditional-break selectors; ternary condition selection flows through `throw` expressions; do-while post-test crash selection is retained on normal exits.
- Unsupported summary JSON now uses one `explicitThrow` shape with `selectionParameterIndices: null`, and the MCP tool description/docs no longer claim cross-procedure throw propagation is unmodeled.

Remaining migration steps are still open: move the full structured construct set (branches, loops, switch ordering, predicate taint, catch joins, recursive convergence, call-exception edges) onto the shared CFG/IR solver with normalized projection equivalence before changing the default summary engine; add typed call-exception edges and lexical binding identities/SSA in the shared IR; only then layer async execution domains, type refinement and effect summaries on the same solver. The linear subset comparison is evidence for the extraction path, not runtime proof or completion of the unified solver.

## Implemented in this batch

### Bounded reusable worklist foundation

`native/control_flow.rs` now owns two generic monotone worklist solvers over `Builder` CFG nodes:

- `solve_forward_monotone` for forward union problems (reachability/seen nodes, deterministic FIFO processing, explicit step budget, closure-owned join and transfer);
- `solve_backward_monotone` for backward problems (seeded order, successor join, predecessor requeue, explicit step budget).

Reaching definitions now uses the forward solver and SSA's backward liveness uses the backward solver. Transfer semantics remain in the caller closures, so analysis-specific budgets and kill/gen behavior are unchanged; only scheduling and fixed-point iteration are shared. Both responses expose `solver: "monotone-worklist-v1"`. Existing CFG/dominance/reaching/SSA regression expectations continue to pass without weakening. Dominance remains a separate CHK implementation because it is not a union data-flow problem.

### Interprocedural exception summaries

`SummaryAnalysis` now carries separate completion channels through exact global calls:

- normal-return dependency mask and observed normal path;
- uncaught explicit-throw dependency mask and observed throw path;
- uncatchable CRASH/non-normal exit possibility;
- an explicitly unmodeled unknown-exceptional channel (implicit runtime errors, dynamic dispatch and unmodeled effects are never claimed absent).

Call expression evaluation propagates argument-expression exceptions, callee explicit throws mapped through caller argument masks, callee CRASH and normal-completion information. Throws are merged into the nearest modeled try/catch with catch-scoped binding and environment joins, rethrows, nested search, and escaping procedure channels. Exactly resolved recursive SCCs apply the same bounded monotone rounds to all channels; callers of recursive components converge with them. Unsupported/dynamic/virtual calls propagate `unsupported` with null dependency indices instead of being assumed harmless. A callee with no observed normal path does not contribute normal continuation; CRASH is never routed into a catch and suppresses continuation. Pure recursive/error-terminating procedures now report analyzed channel statuses while `terminationProven` stays false; a missing explicit final return with fallthrough remains rejected as `no_explicit_final_return`.

The JSON summary retains `returnParameterIndices`, adds `throwParameterIndices`, and exposes `completionChannels` with `normalReturn`, `explicitThrow`, `crash` and `unknownExceptional`. Status values are `observed`, `not_observed` or `unsupported`; `unknownExceptional` stays `unmodeled`. `observed`/`not_observed` describe modeled structured paths and are not runtime termination or absence proofs; empty parameter-index arrays are may-dependency masks only.

Independent coverage:

- `tests/navigation.py` adds fixtures and assertions for constant/value throws, catch binding, conditional throw/catch joins, catch rethrow and propagation, nested calls and nested catch/rethrow, direct throw to an uncaught channel, mutual recursive exception SCCs, CRASH bypassing a caller catch, dynamic dispatch remaining unsupported, and existing summary equivalence/pagination/boundary cases.
- `tests/fixtures/interprocedural_exceptions.dm` is a real BYOND fixture compiled and executed by `tests/runtime.py --real` on BYOND-capable CI/local environments. Its world startup verifies cross-procedure catch values, catch constants, conditional throw/fallback, caught rethrow propagation and nested rethrow against DreamMaker/DreamDaemon behavior.

## Architecture decision: staged CFG solver, not a big-bang rewrite

The next step is not to replace the structured walker in one commit. Its supported behavior spans lexical scopes, loop predicate tainting, catch environment restoration, recursive mask convergence and budget ordering that would all need equivalence evidence on a CFG IR first. The chosen path is:

1. Keep the generic worklist foundation and add an explicit reusable IR extraction view from `Builder` (typed edges, lexical region/block IDs, binding identities, statement/expression slots, exception regions and completion edge categories).
2. Port the remaining CFG consumers (dominance verification and SSA projections) to compare normalized projections against the existing outputs; keep deterministic node ordering and budgets identical.
3. Build a CFG-based summary solver for the structured construct subset without labels/goto, initially producing the same normal/throw/crash channels in a diagnostic comparison mode. Require exact agreement on existing summary fixtures and the new BYOND exception fixtures before switching the default engine.
4. Add typed call-exception edges parameterized by resolved callee summaries (explicit throw to nearest catch/exit, CRASH to non-catchable exit, unknown exceptional edges) and use lexical binding identities/SSA for local values rather than recreating masks per statement.
5. Only after equivalence is demonstrated, layer async spawn domains, type refinement and effect summaries on the same solver, and retire duplicate structured traversal paths rather than maintaining parallel semantics indefinitely.

The planned internal IR model keeps: entry/normal-exit/unknown-exit separation, explicit throw edges targeted at the correct catch region, crash edges that are not catchable, unknown exceptional edges for unmodeled calls/branches, lexical scope/declaration identity, definition/use locations, control-dependence facts and optional asynchronous execution-domain IDs. Unsupported shapes remain explicit unknown edges with structured reasons; no CFG reachability result is presented as runtime proof.
