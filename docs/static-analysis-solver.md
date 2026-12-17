# Shared static-analysis solver and interprocedural exception channels

Date: 2026-12-17. Scope: audit of the current CFG and procedure-summary implementations, the bounded solver foundation added in this batch, and the staged path toward one reusable analysis engine. This document records implementation boundaries rather than claiming a finished unified solver.

## Current architecture audit

There are two analysis engines today:

1. **Statement-level CFG (`native/control_flow.rs`)**. `Builder` creates deterministic procedure-local nodes and typed edges for entry/exit/unknown, expressions/declarations, structured loops, switches, labels, resolved same-block gotos and explicit try/catch/throw/CRASH regions. It enforces 4,096 nodes, nesting depth 128 and explicit unsupported constructs. Existing queries build this CFG and run separate algorithms: dominance uses Cooper-Harvey-Kennedy with work/frontier budgets; reaching definitions and SSA pruning previously used hand-written queues inside their query functions. The CFG does not model expression-level short circuiting, implicit runtime exceptions, calls as exceptional edges, scheduling, or spawn bodies.
2. **Structured procedure summaries (`native/call_analysis.rs`)**. A demand-driven recursive AST walker maintains lexical parameter/local masks, structured branches/loops/switches/try-catch state, predicate dependencies and a query-local memo. Recursive exact-global-call SCCs are solved by bounded synchronous monotone rounds. Before this batch it modeled only intra-procedural explicit throws and treated calls purely as normal-return value dependencies. It rejects labeled jumps/goto, multiple catch parameters, virtual/dynamic dispatch, defaults/omitted arguments, named arguments, implicit return and nonlocal writes/reads.

The duplicate traversal is a real maintenance risk: loop fixed points, switch ordering, lexical shadowing, predicate tainting, throw/catch environment joins and budget accounting are implemented twice with different IR and output contracts. The structured walker is nevertheless currently the only engine with expression dependency masks, catch-binding state, recursive summary convergence and cross-procedure exception channels.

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
