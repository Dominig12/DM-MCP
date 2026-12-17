# Spawn and asynchronous execution semantics (first slice)

**Current contract note:** custom summary refusal and completion masks described below were retired by the [reuse-first cut](reuse-first-architecture.md). DreamChecker summary evidence now exposes upstream new-context call flags; CFG spawn remains opaque. Real BYOND fixture observations remain relevant.

Date: 2026-12-17. This note records local experiments with real BYOND 516.1688 (Windows, pinned DreamMaker/DreamDaemon used by `tests/runtime.py --real`) and the conservative first static-analysis slice. It distinguishes observed runtime behavior from what the analyzer currently models; it is not a scheduler model.

## Real BYOND observations

Fixture: `tests/fixtures/spawn_semantics.dm`. The experiment fixture logs `[world.time]` markers from parent and spawned blocks and is exercised by `tests/runtime.py --real` through `spawn_semantics_verified()`; the logged probes remain in the fixture for manual investigation.

| Probe | Observed behavior (BYOND 516.1688) |
| --- | --- |
| `spawn(0)` ordering | Parent continued immediately (`ORDER:after_spawn0`, `ORDER:after_spawn5` logged before `ORDER:spawn0` at time 0). The spawned body ran after the current proc yielded/completed (`spawn0` at time 0 after the parent's `sleep(10)` call yielded; `spawn(5)` at time 5). |
| Positive delay | `spawn(5)` body logged at world time 5 while parent logged continuation immediately; parent was not blocked while waiting. |
| Delay expression | `spawn(spawn_delay_probe)` with a global value of 5 ran at time 5 even though parent set the global to 0 immediately after the spawn statement. A local `d = 0` changed to 7 after `spawn(d)` still caused the child to observe its captured `d = 0`. Delay expressions are evaluated synchronously in the parent context at the spawn statement. |
| Scalar capture | Local scalar `x` captured `1`; child changed its copy to `5`, while parent later changing its copy to `7` kept `7`; child saw the snapshot, not later parent changes. Parent scalar writes do not enter the child and child scalar writes do not update the parent. |
| Object/list references | Parent `list(1)` passed by reference: child `items += 2` was visible to parent (`items.len == 2`) after yielding, while scalar `x` remained independent. Object/field/global mutations can therefore be asynchronous shared effects. |
| Return in child | `return 42` inside `spawn(0)` ended only the spawned block; the unreachable child tail did not run and parent continuation/return was unaffected. |
| Nested spawn | An inner `spawn(0)` inside an outer spawned block logged after the outer block's before/after markers, showing that each spawn creates another asynchronous boundary rather than inline execution. |
| Throw caught in child | `try`/`throw` inside a spawned block was caught by the catch clause inside that spawned block. |
| Throw/try-catch around spawn | An uncaught throw inside a spawned block placed inside a surrounding `try`/`catch` was observed by the surrounding catch (`outer_catch e=escaped/boom/inner`) at the same tick as `child_before_throw`, before the parent's subsequent sleep completed. The parent's after-try code had already logged before the child threw. This dynamic cross-context exception observation is real and must not be claimed absent; the exact context/resumption details need further isolated probes before a CFG exception channel is modeled. |
| Suspension | Parent `sleep(1/3)` allowed spawned bodies to run and interleave; `sleep` in a spawned body did not block parent continuation. No exclusive-execution or exact-interleaving guarantee is modeled. |

Compiler-rejection probes for cross-domain `break`/`continue`/`goto`, parent throw cancellation of already scheduled children, and additional suspend-point cases remain follow-up work before modeling those interactions as supported.

## First conservative static-analysis slice

- `native/call_analysis.rs` call sites (`Site`) and data-flow events (`FlowSite`) now include `"async": true|false`. A spawn delay expression is visited at the current synchronous depth; the spawned block is visited with async depth + 1, so calls, assignments, initializers and returns inside the child are tagged `async: true` while the delay expression remains synchronous. Existing call/impact/reverse-index consumers still see child sites, now with explicit async metadata; no ordering or capture is inferred.
- `native/control_flow.rs` keeps `spawn` as an unsupported opaque construct with `unsupportedConstructs: ["spawn"]`, `allStatementKindsModeled: false`, `schedulingModeled: false`, and a spawn node marked `asyncBoundary: true`. The delay expression's effect on a selected binding is recorded conservatively on the parent-domain spawn node; the spawned body is still excluded and the node retains explicit `unmodeled` and `possible_next` edges. Reachability/dominance/RD/SSA continue to treat this as unsupported/unknown rather than serializing the child into parent flow.
- `SummaryAnalysis` rejects any procedure containing a spawn statement with the explicit reason `async_spawn`; child returns, throws, crashes and scalar writes never enter parent channels. Unsupported completion channels remain null rather than claiming no effect.
- `tests/navigation.py` adds `spawn_inventory_probe` assertions for synchronous delay call vs async body call tags, async child flow events, spawn CFG metadata, and explicit `async_spawn` summary refusal. `tests/fixtures/spawn_semantics.dm` adds `spawn_semantics_verified()` to the real BYOND `runtime.py --real` gate so the observed capture/delay/return/nested/catch behavior is checked on BYOND-capable CI.

## Deferred work

The full execution-domain CFG refactor (per-domain entry/exit/unknown sentinels, isolated child CFG, per-domain dominance, delay metadata, async links) and mixed-domain reaching definitions/SSA remain open. Until capture and exception propagation are modeled explicitly, parent-domain analyses must stay conservative/unsupported in the presence of spawn. Cross-domain jump/return/throw behavior, parent-throw cancellation of scheduled children, object capture aliasing, effect summaries, and suspend-point modeling should be added only with additional real BYOND fixtures and explicit unknown edges where semantics remain unproven.
