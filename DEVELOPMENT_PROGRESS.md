# Development progress

## Unified semantic IR extraction, CFG linear-summary differential and second review fixes — 2026-12-17

LOCALLY_VERIFIED (CI pending): extract the first shared semantic IR view from the CFG builder into `native/semantic_ir.rs` and use it across CFG/dominance/reaching-definitions/SSA responses. `ProcedureIr` carries canonical version-1 procedure identity, parameters/varargs state, a root `synchronous_root` execution domain (`id`, `parentId`, `kind`, entry/exit/unknown sentinel IDs, `launchNode`), lexical blocks, typed nodes/edges, effects and linear statement/expression slots. CFG responses expose `semanticIrVersion: 1`, `executionDomains`, `lexicalBlockCount`, and per-node `domainId: 0`/`lexicalScopeId`; dominance/RD/SSA expose `semanticIrVersion: 1` while preserving existing node IDs, solver metadata, budgets and fields. For/iterator/catch headers and bindings now receive distinct synthetic lexical-scope IDs instead of inheriting the enclosing block, while iterator input expressions remain in the enclosing scope.

Add the first CFG-based procedure-summary solver (`summarize_linear_subset`, subset `linear_scalar_v1`) and root-only `cfgDifferential` comparison in `dm_get_procedure_summary`. It solves straight-line declarations, plain scalar assignments and one explicit return from CFG nodes with the structured engine's conservative scalar-expression masks, and reports `equivalent`, `mismatch`, `unsupported_subset` (structured `reason` plus optional `astReason`) or `unsupported_ast`; normalized `ast`/`cfg` snapshots include `returnControlMask`. A `cfg` snapshot appears only when the subset accepted the procedure. The subset uses bounded extraction (8,192 expression-work units, depth 64), aligned 16-parameter/64-local/64-statement budgets, variable-step nonlinearity checks and explicit `varargs` rejection; unsupported constructs never produce `cfg` channels. The structured AST engine remains the default summary provider.

Two read-only independent reviews (one of the prior delivered summary baseline, one of the new IR slice) found confirmed defects; all were fixed with regression fixtures in `tests/navigation.py` and no assertions were weakened:

1. Expression extraction previously recursed without work/depth bounds for every CFG consumer; it is now bounded and depth-limited. Varargs, 16/17-parameter boundaries, local/statement capacity and deep expressions return explicit unsupported reasons and statuses matching the structured contract rather than spurious `unsupported_ast` cfg masks.
2. `lexicalScopeId` previously reported loop/iterator/catch bindings in the enclosing block. C-style for headers/bodies, iterator bindings/headers/bodies and catch bindings/bodies now have distinct scopes; navigation asserts the semantic relationships, including the enclosing iterator-input scope.
3. Structured summary expression evaluation now treats short-circuit `&&`/`||` completion and throw selection conservatively, preserves left-to-right ordering of operands, arguments and callee-throw control, propagates fault-selected condition/case selection, ternary throw selection and do-while post-test crash selection, and does not overtaint callers through always-completing callees (`returnControlMask` is internal to differential diagnostics).
4. Fault-selected `if` conditions and `switch` inputs/case expressions taint surviving continuations even when all arms fall through; aborting a switch after an earlier falling-through arm retains the earlier arm's selector guard; testless `for` loops retain conditional-break selectors and testless-loop overwrite behavior remains unchanged.
5. Unsupported summary `explicitThrow` JSON now consistently includes `selectionParameterIndices: null`; MCP tool description and README claims about cross-procedure throw propagation and summary selection semantics were corrected.

Local validation (Windows 11, Python 3.12.9, rebuilt pinned Rust/SpacemanDMM worker with Rust 1.95.0, .NET Release single-file host): `.NET` host build 0 warnings/0 errors, `NativeJsonFrames.Tests`, all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`), `tests/benchmark_observations.py --runs 3 --output dist/observation-benchmark-ir.json`, and real BYOND 516.1688 `tests/runtime.py dist/app/dm-mcp.exe --real` ("Runtime lifecycle passed native BYOND") passed. BlueMoon compatibility was not run locally. CI and release status for this exact batch are pending integration; the latest CI-verified baseline below remains `a3fe34a`.

## Review-driven summary soundness fixes and UX clarification — 2026-12-17

CI_VERIFIED at `a3fe34a` (Core CI #182 50063928752, BlueMoon #169 50063928827; release v0.1.182): independent review of the recent summary/worklist batches found and reproduced seven concrete edge cases; all were fixed with regression fixtures in `tests/navigation.py`:

1. Interprocedural throw selection dependencies were lost. `SummaryChannels` now carries `throw_control_mask` from the throw site's control selections, and call outcomes merge mapped callee throw control into caller flow/catch control; `completionChannels.explicitThrow.selectionParameterIndices` exposes those selection dependencies. `inter_propagate` now correctly reports return mask `[0,2]` rather than under-approximating `[2]`, and `fix_callee_throw`/`fix_catch_callee`/`fix_rethrow_callee` assert throw-vs-normal selection masks.
2. Non-normal iterator inputs no longer leak unreachable continuation: `ForList`, `ForKeyValue` and `ForRange` honor `falls_through: false`; `fix_iter_throw`/`fix_iter_crash` report only throw/crash with `normalReturn: not_observed`.
3. Ternary normal-return masks again include the condition dependency (`fix_ternary` returns `[0,1,2]`), and ternary branch throws are evaluated with `control | condition.value` so catch-path selection dependencies are retained (`fix_ternary_throw` returns `[0,1]`).
4. Recursive convergence can discover callees that become reachable after a recursive summary gains a normal path: replay records missing callees, expands the memo map with bounded discovery, and reruns monotone rounds. `fix_rec_a`/`fix_throw_after` now analyze successfully instead of failing with `summary_graph_incomplete`.
5. Loop exit selection control is retained when a `do/while` post-test or `for` increment does not complete normally: `fix_do_crash` and `fix_for_crash` include the conditional-break parameter in normal return masks while reporting crash.
6. Non-normal switch case expressions now merge throw/crash channels and abort remaining case/default normal matching instead of returning the artificial `nonnormal_case_expression` unsupported reason; `fix_switch_case` reports throw-only behavior.
7. Semantic `Workspace.GraphCore` validates that a native response frame is a JSON object before inspecting envelope properties, so valid non-object roots (`[]`/`null`) use the same discard/retry path as malformed frames. `ResponseFaultStream` gained the `nonobject` corruption mode and navigation covers it through both real semantic and resource workers.

Also clarified agent-facing UX from an independent tool audit: `dm_prepare_rename_patch` is explicitly documented as self-contained (it runs its own bounded preview internally; do not call `dm_prepare_rename` first unless only preview output is needed), with the same clarification in README and the `dm_prepare_rename` description. No tool count/contract shape was added.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0; rebuilt pinned native worker with Rust 1.95.0 and single-file host): `.NET Release` build 0 warnings/0 errors, `NativeJsonFrames.Tests`, all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`), `tests/benchmark_observations.py --runs 3`, and real BYOND 516.1688 `tests/runtime.py dist/app/dm-mcp.exe --real` passed. Core CI #182 and BlueMoon #169 passed for the exact integrated SHA, including Windows/Linux and pinned BlueMoon real BYOND runtime checks.

## Conservative spawn async metadata, real BYOND fixture and RC acceptance matrix — 2026-12-17

CI_VERIFIED at `e56770b` (Core CI 50060559832 #181, BlueMoon 50060559924 #168; release v0.1.181): first conservative spawn slice based on real BYOND 516.1688 experiments (`docs/spawn-semantics.md`, `tests/fixtures/spawn_semantics.dm` wired through `tests/runtime.py --real`). Real observations cover parent-before-child ordering, synchronous delay-expression evaluation, scalar snapshot vs shared list references, child-local return, nested spawn, child try/catch and surrounding-catch observation of uncaught child throws. Call/data-flow inventories expose `async` tags (delay expression synchronous, spawned body async), CFG spawn nodes expose `asyncBoundary: true` / `schedulingModeled: false` and record parent delay-expression effect while keeping the child body opaque, and procedure summaries reject spawn explicitly with `async_spawn` and null channel masks. Added `docs/release-candidate-acceptance.md` with the verifiable 1.0 readiness matrix (criteria, evidence, remaining defects/limits, release gates), linked from NEXT_STEPS. Navigation asserts async delay/body call tags, async child flow events, spawn CFG metadata and summary refusal; local validation included all six suites, NativeJsonFrames, observation benchmark, real BYOND runtime and rebuilt worker.

## Interprocedural exception summaries and monotone CFG worklist — 2026-12-17

CI_VERIFIED at `645e5dc` (Core CI 50055760819 #180, BlueMoon 50055760845 #167; release v0.1.180): extend native procedure summaries to propagate explicit exceptions, CRASH and normal-completion information across exactly resolved global calls, and extract the first reusable bounded worklist solver for existing CFG analyses. The internal summary contract now carries `SummaryChannels` (`normal`, `return_mask`, `throw`, `throw_mask`, `crash`) per procedure. Expression outcomes propagate argument failures, callee throws mapped through caller argument masks, callee CRASH and normal-completion state; bare call expression statements are supported; callers route explicit throws to the nearest modeled catch with catch-scoped binding, restore shadowed bindings, propagate rethrows/escape channels through nested calls and mutual/direct recursive SCC fixed points monotonically across all channels, never route CRASH into catch, and suppress continuation after a callee with no observed normal path. Unsupported/dynamic/virtual calls propagate `unsupported` with null channel masks instead of being assumed exception-free. Procedure summaries retain `returnParameterIndices`, add `throwParameterIndices`, and expose `completionChannels` with `normalReturn`, `explicitThrow`, `crash` statuses (`observed`/`not_observed`/`unsupported`) plus always-unmodeled `unknownExceptional` (`possible: true`). `terminationProven` stays false; `not_observed`/empty masks are modeled-path evidence, not runtime termination or absence proof. A procedure with fallthrough and no explicit final return remains rejected as `no_explicit_final_return`; throw-only, crash-only and non-returning recursive procedures are analyzed with explicit channel statuses.

`native/control_flow.rs` now provides generic bounded monotone forward and backward worklist solvers over `Builder` CFG nodes with deterministic FIFO ordering, deduplication, reachability and step budgets. Reaching definitions uses the forward solver and SSA backward liveness uses the backward solver; responses expose `solver: "monotone-worklist-v1"`. Existing CFG/dominance/reaching/SSA regression masks and budgets are preserved; dominance remains a separate CHK implementation. `docs/static-analysis-solver.md` records the architecture audit, this solver foundation and a staged CFG-IR/summary equivalence migration plan instead of a big-bang rewrite.

Regression coverage in `tests/navigation.py` now adds value/constant throws, catch binding, conditional throw/catch joins, catch rethrow/propagation, nested calls and nested catch/rethrow, uncaught channel propagation, mutual recursive exception SCCs, CRASH bypassing a caller catch, dynamic-call refusal and existing summary compatibility/pagination checks. `tests/fixtures/interprocedural_exceptions.dm` is a real BYOND fixture wired into `tests/runtime.py --real`; it checks cross-procedure catch values, catch constants, conditional throw/fallback, caught rethrow propagation and nested rethrow against real DreamMaker/DreamDaemon behavior. README procedure-summary semantics and limitations were rewritten to match the new channels and solver metadata.

CI follow-up: Core CI #179 on `55d18b9` failed the MCP integration step on Windows and Linux (job timing and local reproduction matched the fixed-delay-free concurrency admission probe racing before the held request acquired its slot; local navigation had reproduced the same assertion once). The concurrency test now waits for the operator-only hang signal marker, written after the held request has acquired both admission and workspace gate, before probing rejection, and polls real tool calls for slot release instead of sleeps. Navigation passed repeatedly after this fix. BlueMoon #166 on `55d18b9` passed; both Core CI #180 and BlueMoon #167 for `645e5dc` passed, with Windows/Linux build, IPC regression, all six suites, observation equivalence, packaging and release, plus pinned BlueMoon semantic/navigation/observation, native compile and real DreamDaemon lifecycle (including the real BYOND exception fixture).

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0; Rust/SpacemanDMM worker rebuilt with pinned 1.95.0): `.NET Release` build previously 0 warnings/0 errors, `NativeJsonFrames.Tests`, all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`), `tests/benchmark_observations.py --runs 3` passed with the rebuilt native worker. Real BYOND 516.1688 verification via `tests/runtime.py dist/app/dm-mcp.exe --real` passed ("Runtime lifecycle passed native BYOND"), including the new exception fixture in the compiled probe/world startup. Local Windows verification used the existing BYOND console `dm.exe` shim as DreamMaker and installed DreamDaemon; BlueMoon compatibility was not run locally. Remaining analysis limitations: implicit runtime exceptions, dynamic dispatch, type refinement, alias/purity proofs, side-effect summaries, spawn/async semantics and general CFG-sensitive summary equivalence are still out of scope; docs/static-analysis-solver.md lists the staged next steps.

## Worker initialization recovery, resource envelopes and gate-wait timeouts — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): close the remaining P0-4 Stage 0 checks and unify native worker response validation. Both native workers now use the same newline-delimited JSON envelope (`{ready:true}` for initialization, `{result:...}` for success, `{error:...}` for native query errors). The Rust resource helper wraps successful results accordingly and `Workspace.ResourceCore` validates the object/result envelope, unwraps the result for existing resource consumers, and treats a missing or non-object result as a transient worker failure instead of returning an unexpected object as successful map data. Direct resource-worker callers in isolated map/type-move trials use `GraphSession.ResultOrError` so they keep the same contract.

Worker initialization failures are now handled with the same bounded recovery as subsequent queries. `GraphSession.Initialize` validates a boolean `ready` flag and rejects malformed/missing initialization frames as transient `InvalidDataException` rather than leaking `KeyNotFoundException`; semantic and resource initialization failures discard the worker and retry once. `graphStarts` and `resourceStarts` count actual process starts, including workers whose initialization fails, and a second initialization failure returns structured `workerRecoveryAttempted: true` JSON before a later request starts a fresh worker. Operator-only corruption hooks accept `mode[:count]` (count 1–8), and a new `DM_MCP_TEST_CORRUPT_NATIVE_WORKER_INITIALIZATIONS` hook exercises initialization corruption at the real worker stdout boundary.

Workspace-gate wait timeouts are now distinct from active-query timeouts for both semantic and resource queries. If the timeout expires before `gate.WaitAsync` acquires the workspace gate, the host returns structured JSON with `timedOut: true`, `gateWaitTimedOut: true`, `workerTimedOut: false` and the current revision without discarding the live worker or starting a query. A timeout after acquiring the gate still discards the affected worker and returns `workerTimedOut: true`, `gateWaitTimedOut: false`; caller cancellation still propagates. `tests/navigation.py` uses the operator-only `DM_MCP_TEST_HANG_SIGNAL_FILE` marker to wait deterministically for a gate-holding hung query before issuing semantic and resource gate-wait timeouts, and replaces the fixed sleeps in the call-tool concurrency test with real probe calls that observe rejection and later slot release.

Regression coverage in `tests/navigation.py` now exercises malformed/oversized/truncated/result-less corruption through real semantic and resource worker stdout, transparent retry for each case, retry exhaustion (`mode:2`) with structured errors and subsequent fresh-worker recovery for both kinds, initialization corruption transparent retry/exhaustion for both kinds, semantic/resource gate-wait timeouts that keep the active worker alive, and deterministic concurrency-slot release. The new resource envelope also passes existing map, type-move transaction and validation workflows.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): rebuilt pinned native workers with Rust 1.95.0, .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host and native tools. CI validation is pending integration. Explicit remaining limits are recorded in `NEXT_STEPS.md`: Linux kernel containment covers native workers only (not LSP/DAP adapters, managed runtime or controlled external commands), the host has documented per-frame/file/page/cache/analysis budgets but no cgroup/rlimit/global disk or process-count quota for external tools, SDK-side non-tool request buffering beyond the input-line ceiling remains, and uninterruptible kernel waits are outside bounded host cancellation.

## End-to-end corrupted native worker response injection — 2026-12-17

CI_VERIFIED at `647d5d2` (Core CI 50041597691, BlueMoon 50041597756; release v0.1.178): add an operator-only response fault hook (`DM_MCP_TEST_CORRUPT_NATIVE_WORKER_RESPONSES`, unavailable through MCP, default off) to `GraphSession` that wraps the real native semantic worker's stdout stream and corrupts its first protocol response in a fresh host. Supported modes are `malformed` (invalid JSON object), `oversized` (an unterminated frame beyond the 32 MiB ceiling), `truncated` (a partial JSON value without a response terminator) and `missing_result` (a valid JSON frame omitting the protocol `result` object). Unsupported configured values throw instead of silently disabling injection.

`tests/navigation.py` starts a fresh host per mode and runs the first native symbol search against the real worker process. Each case must transparently recover: the tool returns a native result containing `long_origin_probe` with no error object, `dm_index_status` reports `graphStarts == 2` and `graphDirty == false`, and `dm_get_performance` still reports a live semantic worker with a positive working set. This proves the host discards the worker whose real stdout was corrupted and retries on a freshly initialized replacement rather than resynchronizing or returning partial results from the damaged worker. The injection mutates the host-side stream around a real worker process; it does not alter Rust worker internals or assert recovery from arbitrary kernel-level corruption.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host; all four corruption modes recovered in navigation. Core CI passed Windows/Linux build, IPC regression, all six suites, observation equivalence, packaging and release; pinned BlueMoon compatibility passed semantic/navigation/observation, native compile and real DreamDaemon lifecycle for the exact integrated SHA.

## Windows job containment extended to host-owned child processes — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): generalize the containment helper to `ProcessContainment` and assign every host-owned child process on Windows to the same per-host `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` job object. In addition to native semantic/resource workers, the job now contains LSP language server sessions, DAP debug adapters, managed DreamDaemon runtime processes and controlled external processes started by the build/test runner. If the MCP Host terminates for any reason on Windows, the kernel closes the job handle and terminates these children, including suspended processes. Linux native workers retain `PR_SET_PDEATHSIG=SIGKILL` via `DM_MCP_PARENT_PID`; non-Windows external runtime/adapter children still depend on their own stdin-EOF behavior and are not claimed as kernel-contained.

`tests/runtime.py` adds a Windows forced-host-termination regression: after normal stop/restart lifecycle checks it starts a managed controlled runtime, confirms the running PID, force-kills the MCP Host process, and requires the runtime child PID to disappear within five seconds (with cleanup fallback only on failed assertion). The existing navigation containment test continues to cover suspended native workers on Windows/Linux.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host; the Windows runtime forced-kill containment assertion passed. CI validation is pending integration. The runtime forced-kill test is deliberately Windows-only; non-Windows forced termination of external runtime/adapter processes remains outside the kernel-containment guarantee.

## Fail-closed NativeJsonFrames poisoning after framing failures — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): make the newline-delimited worker frame transport permanently unusable after any corrupted/truncated/oversized read or failed request write. `NativeJsonFrames` records the first failure reason and subsequent `Read`/`Write` calls throw `InvalidOperationException` instead of resynchronizing to a later frame or writing into a possibly torn output stream. Malformed JSON is poisoned for both single-buffer and accumulated multi-chunk frames; an oversized frame is poisoned; a partial frame at EOF is poisoned while clean EOF remains repeatable `EndOfStreamException`; write exceptions (including mid-write cancellation) poison the stream, while an oversized request rejected before any output write keeps the stream usable. Existing worker retry behavior is unchanged: malformed/oversized/truncated responses still raise their original exception types to the host once, then the worker is discarded and replaced.

Regression coverage extends `tests/NativeJsonFrames.Tests` with malformed inline and chunk-accumulated frames followed by a valid line that must not be read after poisoning, repeated truncated partial EOF rejection, repeated oversized frame rejection, repeatable clean EOF, failed second write poisoning and zero query count, oversized request rejection without poisoning plus successful subsequent small request, and existing cancellation/UTF-8/limit checks.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. CI validation is pending integration. Poisoning affects only a failed `NativeJsonFrames` instance; callers must discard it and create a fresh worker/stream as the host already does on worker failure.

## Zero-queue MCP call-tool concurrency admission — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): bound simultaneous MCP tool invocations before SDK handlers and workspace queues accumulate unbounded tasks. `ToolRequestAdmission` defines a default limit of 8 concurrent call-tool requests configurable with `DM_MCP_MAX_CONCURRENT_TOOL_CALLS` from 1 to 64; invalid startup values are rejected. The call-tool request filter acquires a `SemaphoreSlim` slot with zero wait; when full it immediately returns a `CallToolResult` with `IsError=true` and text containing structured JSON `code: "tool_concurrency_limit"`, `maxConcurrentCalls`, `queued: false` and a recovery note. The slot is always released in `finally` on success, failure, cancellation or shutdown. List/initialize and notification traffic are not counted as tool calls.

Regression coverage: `tests/NativeJsonFrames.Tests` exercises default/configured/invalid concurrency environment resolution and structured rejection JSON. `tests/navigation.py` starts a host with a one-call limit and a hung first diagnostics request, probes until the second call is rejected with the structured limit error, cancels the held request, and verifies a later normal `dm_index_status` succeeds after the slot is released.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. CI validation is pending integration. The limiter bounds concurrently executing call-tool requests and queues none; the SDK/transport can still hold parsed incoming messages beyond the executing window according to its own buffering, and this batch does not claim a global memory quota for all simultaneous client sockets.

## Bounded incoming MCP JSON-RPC line frames — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): `CancellationObservingStream` now enforces a byte ceiling on each incoming stdio MCP JSON-RPC line before the SDK transport can buffer an unbounded request. The default is 8 MiB; `DM_MCP_MAX_MCP_INPUT_FRAME_BYTES` accepts an integer from 1024 to 67108864 and invalid startup values are rejected. Newline resets the per-line counter, read paths count actual bytes across all sync/async overloads, and exceeding the ceiling throws `InvalidDataException` and signals shutdown through the existing cancellation token. No MCP request can configure or bypass this process-environment limit.

Regression coverage: `tests/NativeJsonFrames.Tests` now compiles and tests `CancellationObservingStream` for a valid exact-limit line, multiple valid lines whose total exceeds the limit (newline reset), oversized line rejection plus shutdown signal, EOF shutdown signal, and default/configured/invalid environment limit resolution. `tests/navigation.py` starts a host with a 1024-byte ceiling, confirms a normal `dm_index_status` tool call succeeds, sends a 4096-byte single stdin line, and verifies the host exits promptly with code 0 rather than buffering unbounded input.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. CI validation is pending integration. The limit bounds a single line in the host's stdin stream before SDK buffering; it does not by itself bound the total size of concatenated pipelined requests, response payloads, or outbound tool result JSON beyond existing per-tool page/byte limits.

## Native worker parent-death containment — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): close the remaining P0-4 gap where an OS-suspended native worker could outlive a forcibly terminated MCP Host. On Windows, `NativeWorkerContainment` creates a per-host job object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` and assigns every `GraphSession` worker immediately after process start; the handle remains open for host lifetime so the kernel terminates contained workers when the host exits for any reason. On Linux, `GraphSession` passes its process ID through `DM_MCP_PARENT_PID`; both native worker examples request `PR_SET_PDEATHSIG=SIGKILL` and exit if reparented before registration, so the kernel kills the worker even while it is stopped. Non-Linux builds compile a no-op containment function. The Rust worker was rebuilt locally with the pinned toolchain/checkout; the Linux-only FFI block was also type-checked as a standalone snippet with Rust 1.95.0.

`tests/navigation.py` adds the strongest forced-termination scenario: start a fresh host with a pending long-running diagnostics request, suspend the real native worker PID at OS level, confirm it is still alive, force-kill the MCP Host, and require the suspended worker PID to disappear within five seconds. On Windows the rebuilt single-file host passed this via job-object containment (contained worker disappeared within ~0.15 s in the manual probe and navigation suite); on Linux the same scenario will exercise the parent-death signal when CI runs it.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, rebuilt pinned native worker, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt host/worker. CI validation is pending integration. Linux runtime execution of the parent-death signal and nested-job behavior under unusual host job configurations are not yet independently verified locally; uninterruptible-kernel-wait cleanup and OS resource ceilings remain open.

## Independently suspended native workers and forced host termination — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): strengthen P0-4 test evidence beyond host-side hang hooks. `tests/navigation.py` now has an OS-level `suspend_pid` helper (`NtSuspendProcess` on Windows, `SIGSTOP` on POSIX), process-liveness polling, and verifies that real native worker processes suspended mid-idle are terminated by the bounded timeout path before the structured timeout response is returned. The semantic worker test checks `graphStarts` unchanged, old PID dead, no current worker, and successful recovery with a new worker; the resource worker test uses the operator-only one-second timeout and confirms old PID death, `resourceAlive=false`, no worker and a successful next map query from a new PID. A separate forced-host-kill test starts a request against an active worker, kills the MCP host process directly, and verifies the native worker observes stdin EOF and exits within the bounded deadline instead of lingering as an orphan.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. CI validation is pending integration. These scenarios cover OS-suspended idle workers and forced host kill with active native workers; they do not cover a worker suspended while the host is also force-killed, uninterruptible kernel waits, external process containment/job-object guarantees or OS resource ceilings.

## Client cancellation and shutdown during an in-flight request — 2026-12-17

IMPLEMENTED (LOCALLY_VERIFIED; CI pending): fix P0-4 host shutdown blocking on an in-flight hung MCP tool request. `Program` now uses a cancellation-observing stdin stream with `WithStreamServerTransport`; EOF signals a host shutdown token, and MCP call-tool requests link their per-request cancellation token with that shutdown token through `WithRequestFilters`. `IHostApplicationLifetime.ApplicationStopping` is also linked to the token. This preserves client `notifications/cancelled` behavior while ensuring stdin close cancels a pending query, releases the workspace gate, discards its native worker and lets the host exit promptly rather than waiting for the full query timeout.

Regression in `tests/navigation.py` starts a fresh host with hang ordinal 2 so the first native search initializes a real worker. It then sends a raw `dm_get_diagnostics` request with a long timeout, sends `notifications/cancelled` for its request ID, and asserts via the subsequent status call that the request completed/canceled (`faulted >= 1`, `inFlight == 0`), `graphStarts` stayed 1, `graphDirty=true`, the semantic worker process is absent, and the next native search starts worker 2 successfully. A second fresh host performs a normal first search, sends another long-running diagnostics request, closes MCP stdin, and verifies the process exits with code 0 within 10 seconds instead of hanging indefinitely; before this fix the same probe did not exit within 5 seconds.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. CI validation is pending integration. The shutdown test covers a hung host-side query wait and stdin EOF; it does not prove forced process termination, arbitrary uninterruptible OS calls, or all possible native-worker wedges.

## Bounded worker timeout and cancellation disposal — 2026-12-17

CI_VERIFIED at `2f45d0d` (Core CI 50026096358, BlueMoon 50026096113; release v0.1.169): harden hung-query handling for P0-4. `Workspace.Graph` now catches its own timeout cancellation (not caller cancellation), discards the semantic worker and cache, and returns structured JSON with the current revision, `timedOut: true`, `workerTimedOut: true` and an explicit recovery note instead of surfacing an uncaught cancellation exception. `Workspace.Resource` does the same for its bounded resource timeout. Caller cancellation still propagates while dropping the affected worker. Timeouts are not blindly retried, unlike transport/EOF worker failures.

Operator-only test hooks (`DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES` waits on the query cancellation token without sending a request; `DM_MCP_TEST_RESOURCE_TIMEOUT_SECONDS` bounds the test resource timeout) are unavailable through MCP and default off. Regression in `tests/navigation.py` starts a fresh host with hang ordinal 2, confirms the first native search initializes one worker, invokes `dm_get_diagnostics` with `timeoutSeconds=1`, and asserts: structured semantic timeout with the current revision, `graphStarts` unchanged, `graphDirty=true`, discarded semantic process reported as null, and the next native search starting worker 2 successfully with a different PID. A second fresh host hangs the first resource query with a one-second test timeout; the map call returns structured timeout/workerTimedOut JSON, `resourceStarts` stays 1 with `resourceAlive=false` and no resource process, and the next map call starts worker 2 successfully.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host; navigation includes the semantic/resource timeout disposal scenarios. Core CI passed Windows/Linux build, IPC regression, six suites, observation equivalence, packaging and release; pinned BlueMoon compatibility passed semantic/navigation/observation, native compile and real DreamDaemon lifecycle for the exact integrated SHA. The hang hook simulates a stalled host-side query wait, not an independently wedged native Rust process, and caller-side MCP cancellation delivery/concurrent shutdown are not yet covered by these scenarios.

## Native worker crash recovery and IPC retry — 2026-12-17

CI_VERIFIED at `5b00402` (Core CI 50021945573, BlueMoon 50021945373; release v0.1.167): harden native semantic and resource worker failure handling under P0-4. A read-only `Workspace.Graph` or resource query that loses its worker during IPC write/read (EOF, malformed or oversized frame, broken pipe or missing protocol result) now discards that worker and its cache and retries once with a freshly initialized worker. If the replacement fails as well, both paths return structured JSON with the current revision, `workerRecoveryAttempted: true`, and an explicit recovery note; a later request launches another fresh worker. Cancellation and timeout exceptions are not retried. An already-dead idle worker remains detected by liveness checks and replaced on the next request.

Operator-only test fault injection in `GraphSession` (`DM_MCP_TEST_KILL_NATIVE_WORKER_QUERIES`, unavailable to MCP callers, default 0) terminates the worker before a bounded number of initial Query calls in a host process. Regression coverage:

- `tests/smoke.py` kills a real idle resource-worker PID externally on the running host, confirms the next map query succeeds from a newly started worker with a different PID and incremented `resourceStarts`, and verifies no error/stale map result.
- `tests/navigation.py` kills a real idle native semantic-worker PID externally after a native search, verifies the next search succeeds from a new PID with `graphStarts` incremented and `graphDirty=false`.
- Fault-injected semantic worker death before the first query is retried transparently once: the search succeeds, `graphStarts` records both initialized workers and `graphDirty=false`.
- Two consecutive semantic worker query deaths exhaust the bounded retry: the tool returns structured error JSON with `workerRecoveryAttempted=true` and no thrown MCP error; the following request succeeds from another fresh worker.
- Resource worker query faults are tested with the same bounded sequence: one death retries transparently with incremented `resourceStarts`; two deaths return structured error JSON; the next map query succeeds from a third worker.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed with the rebuilt single-file host. Core CI passed Windows/Linux build, IPC regression, all six suites, observation equivalence, packaging and release; pinned BlueMoon compatibility passed semantic/navigation/observation, native compile and real DreamDaemon lifecycle for the exact integrated SHA. These tests cover bounded automatic restart and structured errors for worker death, not hanging workers, arbitrary partial-write recovery, OS memory limits or all startup/IPC corruption scenarios.

## Real process-death recovery fault injection — 2026-12-17

CI_VERIFIED at `89f56da` (Core CI 50016462937, BlueMoon 50016463072; release v0.1.165): add an operator-only test fault hook in `RefactoringTransaction` (`DM_MCP_TEST_CRASH_AFTER_REFACTOR_WRITES`, unavailable through MCP) that terminates the current host after a configured bounded number of completed persistent-journal file replacements. It is honored only while a persistent journal lease is active, so normal write paths are unchanged. The navigation regression now exercises two real process-death scenarios against the rebuilt single-file host:

1. A two-file `dm_apply_rename_transaction` is interrupted immediately after the first completed move. The test confirms the process exits nonzero, exactly one file has its reviewed after-hash while the second stays at its original hash, and the persisted receipt exists. A newly started host reports `partially_applied` with per-file states, rolls back the one applied file, restores both exact original byte arrays, and discards the receipt.
2. A two-file transaction is fully applied, then the host is terminated immediately after the first restored file during `dm_refactor_rollback`. The next host reports the opposite mixed state with the same rollback ID, an explicit rollback retry restores only the remaining applied file, and both exact originals are verified before discard.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, `tests/benchmark_observations.py --runs 3`, and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed against the rebuilt single-file host; navigation includes both self-terminating fault-injection hosts and subsequent restarts. Core CI repeated the build, IPC regression, six suites, observation equivalence, packaging and release on Windows/Linux, and pinned BlueMoon compatibility passed semantic/navigation/observation, native compile and real DreamDaemon lifecycle for the exact integrated SHA. This proves recovery for abrupt process termination between file moves and during rollback on the tested filesystem; it does not prove power-loss durability, fsync of directory entries, external non-cooperating writer exclusion or atomic multi-file replacement. The hook is never exposed through an MCP argument and defaults off when the environment variable is absent or outside 1..8.

## Fail-closed source origin and structured corrupt recovery journal — 2026-12-17

CI_VERIFIED at `6486a38` (Core CI 49934571315, BlueMoon 49934571264; release v0.1.163): harden the P0-3 refactoring write tier without broadening its supported subset. `RefactoringSourceOrigin` now refuses a write-capable semantic receipt when a bounded native source-origin item reports incomplete coverage (`incomplete`/limited scan, invocation scan limit or annotation diagnostics) even if no overlap was observed. Observed physical macro overlaps and argument overlaps are reported separately (`observed_macro_overlap` / `observed_macro_argument_overlap`), and malformed/missing worker fields return `source_origin_response_invalid` rather than throwing. This applies to rename receipts, Change Signature preparation and type-move preparation through their shared guard. The navigation fixture adds a valid >2048-byte physical line with no annotations; its four-token rename validates semantic consistency on ordinary lines but the origin guard fails closed as `source_origin_incomplete`, the receipt is ineligible, and apply performs no writes.

Persistent recovery hardening: journal parsing wraps wrong JSON value kinds/structural failures consistently as invalid journal errors. `dm_refactor_recovery_status`, `dm_refactor_recovery_discard` and `dm_refactor_rollback` return explicit structured `journal_unreadable_or_corrupt` / `recovery_journal_unreadable_or_corrupt` responses and leave the corrupt file untouched (discard cannot delete it; rollback performs no writes). Regression writes both invalid JSON and a syntactically valid envelope with a non-object payload, verifies all three tools reject without mutation, then removes the corrupt test file and observes an empty journal again. Transaction replacement now revalidates canonical, non-linked source paths immediately before each file move (including broken-link detection), and forward rename consumes its plan/receipt whenever a persistent journal was saved even if zero files moved.

Local validation (Windows 11, Python 3.12.9, .NET SDK 11.0.101 targeting net10.0): .NET Release build, `NativeJsonFrames.Tests`, rebuilt single-file host and all six MCP integration suites (`smoke`, `runtime`, `debug`, `tool_groups`, `snapshots`, `navigation`) passed; `benchmark_observations.py --runs 3` equivalence also passed. Core CI passed Windows/Linux build, IPC regression, all six suites, observation equivalence, packaging and release; pinned BlueMoon compatibility passed semantic/navigation/observation checks, native compile and real DreamDaemon lifecycle for the exact integrated SHA. No native Rust files changed and no build/refactoring authorization defaults were relaxed. Remaining limits: genuine expansion provenance, nested/redefined macro mapping, complete declaration correspondence and OS-level exclusion of non-cooperating writers remain unimplemented; real crash/power-loss fault injection is still open.

## Bracket-containing macro argument parity — 2026-12-17

CI_VERIFIED at `b139c15` (Core CI 49909960496, BlueMoon 49909960562): align the bounded physical macro invocation scanner with pinned SpacemanDMM's preprocessor slot splitting. Argument commas are split only at parenthesis depth zero; `[`/`]` tokens are ordinary argument content rather than virtual grouping delimiters, and accepted bracket-containing invocations now receive the same historical parameter evidence as other parsed slots instead of an unconditional slot-grammar rejection. Quoted, continued, comment, brace, backslash, hash and other unsupported invocation syntax still returns no physical candidates. Regression adds `ORIGIN_BRACKET(a,b,c)` invoked with `([1, 2], 3)` and verifies three physical argument ranges (`[1`, `2]`, `3`) mapped to parameters `a`, `b`, `c` at the exact historical definition. This remains syntax candidate evidence, not an expansion trace.

## Annotation-branch timing and P0-2 BlueMoon capture — 2026-12-16

CI_VERIFIED at `da74dc2` (Core CI 49898274316, BlueMoon 49898274262): add native `lastAnnotationLoad` diagnostics (`cacheHit`, `branchMs`, `totalLoads`) around the bounded one-file `branch_at_file` + `parse_annotations_only` pass and add `tests/benchmark_annotation_branch.py` for fresh-host vs warm-worker semantic equivalence. Local fixture runs (3) matched exactly: median full worker parse 47.9 ms, annotation branch 0.20 ms, warm document RPC 14.1 ms. On the clean pinned BlueMoon checkout `5114c946b581d1d3e13f455f44e52dd680d65fc8`, two warm-disk samples matched exactly: median full parse 13,023.7 ms, annotation branch 22.2 ms for 1,059 annotations, warm document RPC 41.0 ms, fresh document RPC 13,433.4 ms; an earlier cold-disk first parse took 79.5 s and is retained separately. A local `tests/bluemoon.py --reference-cache` run also verified unchanged-revision capture/restore (12,416,863-byte bundle, 265 uses / 151 candidate counts retained, 0 rebuilds after restoration). These are derived annotation/reference reuse measurements, not incremental Object Tree parsing; raw commands and limits are in BENCHMARKS.md and docs/incremental-object-tree-design.md. No new MCP tools.

Local validation passed: .NET Release build, NativeJsonFrames, all six MCP suites, observation equivalence (3 vs 1 native parses), fixture/BlueMoon annotation-branch equivalence, and BlueMoon reference capture/restoration. `tests/navigation.py` also asserts annotation branch miss on first document load and zero-cost cache hit on a later source-origin query in the same file. Core CI and pinned BlueMoon CI both passed; an edit-time BlueMoon selective benchmark remains open.

## Incremental Object Tree feasibility and local revalidation — 2026-12-16

IMPLEMENTED (documentation/measurement batch; no runtime behavior change): add [docs/incremental-object-tree-design.md](docs/incremental-object-tree-design.md), separating retained-worker observation, verified reference-shard restoration, one-file annotation branching (`DefineHistory::branch_at_file` + `Parser::parse_annotations_only`) and genuine incremental Object Tree updates. The document records the pinned upstream mutability constraints and defines bounded experiments with conservative fallback and clean-rebuild equivalence gates; it does not claim incremental parsing exists.

Local Windows revalidation after `938544a` passed three paired incremental runs: all clean-rebuild reference comparisons matched; the procedure-body edit retained one shard and rebuilt one versus two on a clean rebuild, while declaration/signature/macro/inheritance/bulk edits correctly fell back to `rebuild_required`. Medians and exact local setup are recorded in [BENCHMARKS.md](BENCHMARKS.md#local-p0-1-revalidation-938544a-windows); pinned BlueMoon incremental measurements remain pending. No new MCP tools or source writes.

## Unified graph revisions and canonical SymbolIds — 2026-12-16

CI_VERIFIED at `938544a` (Core CI 49889719564, BlueMoon 49889719606): stamp the host workspace `revision` on every successful object Graph response and accept `expectedRevision` in the remaining state-dependent Graph wrappers (preprocessor, type/proc context, dispatch/virtual callers, callees/callers/call graph/change impact, subtypes/overrides). Canonical version-1 SymbolIds now appear consistently in type/proc context, var context/list, document symbols, macro definitions/uses, resource references, call/flow procedure objects, CFG/dominator/RD/SSA procedure objects and runtime procedure resolution/coverage candidates. Builtin-derived, ambiguous or unavailable identities remain explicit `null` rather than receiving guessed IDs. The audit, identity shapes, coverage and remaining gaps are documented in [docs/semantic-identity-audit.md](docs/semantic-identity-audit.md). No new MCP tools.

Local validation passed: .NET Release build, NativeJsonFrames regression, all six MCP integration suites, observation equivalence (3 vs 1 native parses) and the real BYOND 516.1688 runtime lifecycle through the local console shims. Regression coverage in `tests/navigation.py` and `tests/smoke.py` asserts universal revisions, stale-request rejection, stale/wrong `expectedSymbolId` rejection, pagination with expected revisions, cross-tool SymbolId agreement for type/proc/field/macro/resource/call/flow entities, macro definition separation and explicit unknown identities for builtin-derived members. Core CI and pinned BlueMoon CI both passed. No source writes or refactoring authorization changes.

## Conservative same-block goto resolution — 2026-12-16

CI_VERIFIED at `abeced3` (Core CI 49877023660, BlueMoon 49877023533): add forward/backward target edges only for one unique same-name modeled label in the same lexical block, with matching exception-region evidence, no direct declaration statement between jump and label, and no opaque spawn present in the procedure. `gotoEvidence` now reports `status` as `resolved_same_block` or `review_only`, with `resolvedNodeId`, `direction` and a structured `reason`; all other goto shapes keep an explicit unknown edge and `goto` in `unsupportedConstructs`. CFG, dominators/frontiers, reaching definitions and SSA share the same post-build resolution step, so supported jumps produce consistent graph edges and local data-flow results; unsupported shapes still reject RD/SSA and structured procedure summaries continue rejecting every label/goto. No new MCP tools.

Interpretation evidence: BYOND 516.1688 compiler and DreamDaemon probes confirm the unique same-block forward/backward shapes, block-label entry, and that crossing a declaration initializer skips that initializer (the static subset intentionally refuses it). The real fixture now executes same-block backward goto, forward goto to a multi-statement label block, and the declaration-crossing boundary; navigation asserts CFG, dominance oracle, RD and SSA for the supported graphs and explicit unsupported reasons for duplicate, missing, declaration-crossing, nonenclosing, exception-region and spawn cases. Local validation passed: .NET Release build, NativeJsonFrames, smoke/runtime/debug/tool_groups/snapshots/navigation suites, observation equivalence (3 vs 1 native parses), direct BYOND compile + run (0 errors, 0 warnings, `RESULT=1`) and `tests/runtime.py --real` using the local console shims for BYOND 516.1688; installed 516.1688 differs from the CI pin 516.1689. Core CI and pinned BlueMoon CI both passed.

## Review-only goto target inventory — 2026-12-16

CI_VERIFIED at `b8e685d` (Core CI 49869647157, BlueMoon 49869647239): record revision-local lexical block IDs/statement ordinals for label and jump nodes, bounded same-name modeled label candidates (eight per goto), ancestor/descendant/other/same-block relationship, try/catch region-chain equality and same-block direct declaration counts. Opaque spawn bodies are not traversed; flag their presence. No inferred goto edge, no change to reaching definitions/SSA rejection or structured summary behavior. Regression fixtures cover forward/backward, duplicate candidate, declaration crossing, exception regions, descendant/sibling block, opaque spawn, missing candidate, eight-candidate cap and revision-pinned pagination. This is diagnostic evidence, not compiler target resolution. No new MCP tools.

## Enclosing labels and repeated iterator exhaustion — 2026-12-16

IMPLEMENTED (local verification in progress; CI pending): expand label bodies with lexical binding visibility and labelName evidence; labeled break exits the nearest enclosing same-name block, including non-loop blocks and nested loops/switch/try/catch. Labeled continue supports exactly one loop directly inside the label and targets its condition/increment/iterator-next header. Duplicate nested names choose the nearest enclosing label. Nonenclosing targets and other continue-label shapes stay unsupported with explicit unknown edges; goto retains its name without an inferred edge or fallthrough, and spawn remains opaque. Structured summaries reject labeled control flow and goto with distinct reasons and no dependency mask. No new MCP tools.

Independent review found a pre-existing iterator CFG defect: exhaustion could only happen before the first item. The new iterator_next header tests next-item/exhausted on every iteration, while the input expressions are evaluated once; normal backedges and unlabeled/labeled continue reach this header. Regression checks require the post-loop return to observe both the initial value and writes from entered iterations. All label/iterator graphs are checked against the independent dominator/frontier oracle and selected SSA origins against may-reaching definitions, including shadowed locals and unreachable tails.

Semantic evidence: pinned SpacemanDMM a3889854c71b9a259a64092d8937fef60666e668 parser/AST and BYOND [guide sections 18.2–18.3](https://www.byond.com/docs/guide/chap06.html), plus real local compiler/DreamDaemon probes on 516.1688. The local probes verify all seven loop forms, non-loop labeled break, nearest duplicate labels and try-handler unwinding after break/continue. They also show that some nonenclosing targets compile and multiple-direct-loop continue can cycle; those cases remain outside the modeled subset. The installed version differs from CI pin 516.1689. Reusable real-runtime assertions are included in tests/fixtures/control_flow_labels.dm and tests/runtime.py --real. Compiler acceptance alone is not runtime proof; timed-out probes do not establish termination or exact target behavior.

## Current verified checkpoint — 2026-12-16

Code baseline `72b4e9e2a544577599a8f0beaaa98c18f09d2b48`, release [v0.1.154](https://github.com/Dominig12/DM-MCP/releases/tag/v0.1.154). [Core CI #154](https://github.com/Dominig12/DM-MCP/actions/runs/49809081831) and [BlueMoon #148](https://github.com/Dominig12/DM-MCP/actions/runs/49809081602) completed successfully; previous #153/#147 also passed. Windows/Linux native IPC, all six MCP suites, observation equivalence, packaging and publishing passed. Pinned BlueMoon semantic checks, compilation (0 errors, 0 warnings) and real DreamDaemon lifecycle passed. Observation benchmark verified three versus one native parse starts on both core platforms and BlueMoon. 118 tools in eight groups.

This checkpoint supersedes historical "pending CI" labels for functionality included and exercised by these workflows (including switch, for, try/catch, reference cache v4 and restricted refactoring transactions). Historical entries below retain their original observation-time statuses; passing CI is not evidence that every described edge case or unmodeled behavior was exercised. Real DAP initialization is tested; simulated-hook results are not a live game debugger proof. No new local execution performed for this documentation checkpoint. Full incremental parsing, expanded semantic identities, side effects, interprocedural exception handling, comprehensive refactoring/resource/runtime coverage and release stabilization remain open. See [NEXT_STEPS.md](NEXT_STEPS.md) for the active queue and [AGENTS.md](AGENTS.md) for development rules.

## Baseline audit

Work started from clean `main` at `f3c6c21be388654ea255d9c6ab924ab8cc80e8b9`. The two workflows for that revision completed successfully. [Windows/Linux build, integration tests and release](https://github.com/Dominig12/DM-MCP/actions/runs/49644969220) · [BlueMoon compatibility](https://github.com/Dominig12/DM-MCP/actions/runs/49644969364)

The local Windows baseline built with .NET 10 and the repository’s Rust 1.95.0 pin. All six MCP integration suites passed against the packaged native worker and real SpacemanDMM tools. The pinned BlueMoon checkout at `5114c946b581d1d3e13f455f44e52dd680d65fc8` passed native navigation locally. The installed Windows BYOND version is 516.1688, and the pinned BlueMoon CI requires 516.1689.

The audit covered the native position, call, control-flow, preprocessor and Object Tree paths, the workspace and worker lifetime, source observations, reference storage, the 94 MCP tool declarations and both workflows. The original bundle validation rebuilt every selected shard. Its offline planner traced include and macro edges and conservatively flagged unknown dependencies. Native SymbolIds covered position and call tools to different degrees, and several CFG statement forms remained opaque. The first large-project capture reached the existing 8 MiB limit for the preprocessor edge payload. Native exports now intern paths while retaining the same ceiling.

## Delivery status

| Area | Status | Evidence and remaining work |
| --- | --- | --- |
| Baseline | CI_VERIFIED | Both baseline workflows succeeded. Six test suites also passed locally on Windows. |
| Dependency evidence and invalidation planner | LOCALLY_VERIFIED | Version 3 captures source and symbol edges with confidence and bounded coverage. The integration suite checks transitive witnesses, queries by file and SymbolId, and invalidation after edits. |
| Fingerprints | LOCALLY_VERIFIED | Version 3 bundles carry separate declaration, preprocessor history and implementation digests, including per-file and bounded per-procedure evidence. Windows, Linux and a full BlueMoon fingerprint capture verified the format. |
| Persistent reference restoration | LOCALLY_VERIFIED | The fixture and BlueMoon runs restored rows and read them back from the live cache. The fixture checks corrupt coordinates, stale inputs, incompatible schemas and conservative coverage. |
| Selective reuse after edits | LOCALLY_VERIFIED | A fresh parse can retain unaffected reference shards after a DM procedure-body edit. Changed declarations, preprocessor context or incomplete evidence use the clean worker for a fresh reference index. Finer invalidation for declaration changes remains open. |
| Incremental SpacemanDMM parsing | TODO | The pinned API exposes fresh Object Tree parsing and file-local annotation branching. The worker reuses derived rows with matching inputs. An incremental Object Tree would require a separate upstream design. |
| Benchmarks | LOCALLY_VERIFIED | Three paired fixture runs cover cold and warm starts, repeated requests and the DM edit matrix. BlueMoon covers native navigation and one persisted shard. [Results and reproduction steps](BENCHMARKS.md) |
| Semantic core, refactoring, build and test workflow | TODO | Existing tools cover parts of these areas. Unified symbol scopes, validated patch application and the high-level validation workflow remain open. |
| Advanced analysis, runtime, resources, agent workflows and 1.0 | TODO | Track coverage and acceptance criteria in [ROADMAP.md](ROADMAP.md). |

Dependency evidence lives in [the native collector](native/semantic_dependencies.rs) and [the host index](src/DM.Mcp/SemanticDependencyIndex.cs). [The cache store](src/DM.Mcp/ReferenceShardStore.cs) retains version 1 and 2 reading, version 2 planning, and the previous exact row-comparison workflow. The new restore mode is explicit because it relies on the operator-controlled cache and closed reference input coverage. [The integration tests](tests/snapshots.py) cover cross-process restore, historical evidence, changed providers, schema compatibility and corruption.

The new builds passed `snapshots`, `navigation`, `smoke`, `runtime`, `debug` and `tool_groups` on Windows 11 and Ubuntu 24.04 under WSL2. The hosts were built with .NET SDK 10.0.405 and the workers with Rust 1.95.0. An isolated Windows fixture compiled through `dm_compile` on BYOND 516.1688, emitted its startup marker under the managed DreamDaemon, and stopped by its session ID. BlueMoon’s source checkout stayed at the CI pin and was used for read-only native analysis.

The DM edit work passed the same six suites on both platforms. The regression fixture covers edits to captured and uncaptured procedure bodies, annotation-branch includes, and removal of a captured input. The benchmark compares every reference page with a clean rebuild after six edit scenarios. The selective path rebuilt one of two shards after a procedure-body edit. Its full validation and query still took longer than the clean rebuild on the fixture. [DM edit measurements](BENCHMARKS.md#selective-dm-edit-results)

## Host validation workflow

CI_VERIFIED (959a56f; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49663595740), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49663595638)): dm_validate_changes combines bounded journal/history, project-wide diagnostic summary and optional permission-gated compilation. It rejects observed revision drift, queries historical impact before rebuilding the graph, and skips compilation after static errors. Runtime test adapters and a content-bound build artifact identity remain open. No benchmark or CI result is claimed for this stage.

## Build artifact observation

CI_VERIFIED (ca7212a; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49666756858), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49666756835)): opt-in direct compiler source/DMB hash observations and session-local build identity; status checks current contents. No claim of full input provenance or runtime-loaded artifact identity. Added real BYOND integration scenario and no-record check. Project-native pipeline artifact selection remains unsupported.

## Runtime build correlation

CI_VERIFIED (ca7212a; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49666756858), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49666756835)): optional expectedBuildId on managed starts/restarts, guarded by current source and artifact hashes under the build service lock. Session status and incident/semantic reports retain pre-launch evidence, not a proof of loaded bytes. Real BYOND tests cover changed sources/artifacts, wrong path, preserved restart guard and untracked starts. No new tool declarations.

## CI stabilization

CI_VERIFIED (ca7212a; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49666756858), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49666756835)): fix controlled runtime smoke ordering across stdout/stderr and classify observed revision drift during build-artifact inspection as a retryable changed_during_inspection result, including failure detail. Linux failure [49664122027](https://github.com/Dominig12/DM-MCP/actions/runs/49664122027) and real BYOND smoke failure [49665112005](https://github.com/Dominig12/DM-MCP/actions/runs/49665112005). BlueMoon project compilation itself succeeded with 0 errors and 0 warnings. The tests still require exact changed-source and artifact-match assertions; no launch guard is relaxed.

## Configured project test workflow

CI_VERIFIED (ee6a0e1; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49729303327), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49729303382)): separate operator-selected external test-profile configuration, explicit permission, named fixed executable and arguments, bounded process execution, observed revision checks and integration after successful static/build stages. Tests cover success, nonzero exit, timeout, stale revision, unknown profile, permission denial and skipped execution after static errors. No project-specific command is auto-discovered and no test assertion coverage is inferred from exit code.

## Reviewed rename patch planning

CI_VERIFIED (ddf84be; [build/test/release](https://github.com/Dominig12/DM-MCP/actions/runs/49729678983), [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49729679154)): session-local immutable native SymbolId plan, exact-token candidates, explicit edit selection and dry-run validation of original file hashes, ranges and non-overlap with resulting SHA-256 values. No source writes, no automatic application and no complete semantic rename guarantee. Added integration assertions for independently calculated result hash, no writes, wrong plan ID and revision invalidation.

## Authorized single-file rename application

IMPLEMENTED (pending CI): explicit write opt-in, reviewed output hash and partial-coverage acknowledgement; only host-generated selected edits in one file. Rechecks all original hashes, stages same-directory replacement under workspace gate, consumes plan and invalidates revision on success. Tests cover permission denial, wrong output hash, actual bytes and consumed plan. No multi-file transaction, automatic rollback or full semantic safety claim.

## Guarded single-file undo

IMPLEMENTED (pending CI): retain the original bytes of the latest successful single-file application (4 MiB maximum), return a rollback ID, require explicit write permission/acknowledgement and current revision, recheck applied content hash before staged replacement, consume receipt and invalidate index. Integration tests exercise rejection after external edits, exact original byte recovery, consumed receipt and permission denial. Session-local only; persistent recovery and multi-file transactions remain open.

## Persistent single-file recovery receipt

IMPLEMENTED (pending CI): opt-in external write-ahead journal, bounded original bytes and checksum, cooperative workspace lock, explicit status/discard, no silent replacement. Rollback reads the receipt after restart, verifies applied content and retains the receipt until discard. Navigation fixture restarts the host and tests conflict refusal, restored bytes and explicit discard. No multi-file transaction or power-loss durability guarantee.

## Recoverable multi-file rename transactions

IMPLEMENTED (pending CI): schema 2 journal with schema 1 compatibility, mandatory persistent originals for two to eight reviewed files, exact per-file output hash guards, bounded staging and file-by-file replacement, per-file recovery states and guarded partial rollback. Integration tests exercise multi-file success, wrong reviewed hash rejection, simulated mixed state and conflict refusal. Not atomic across files; real interruption and power-loss behavior not verified.

## Member-scope rename conflicts

IMPLEMENTED (pending CI): native exact-name same-kind member conflict evidence anchored to actual declaration owner and inheritance. Same-owner existing member blocks write operations; ancestor/descendant names and old procedure family are review evidence. Bounded scans and explicit unsupported lexical/macro/dynamic scope coverage. Regression tests cover descendant conflict, same-owner procedure collision and refusal to apply a text-valid conflicting plan. No complete rename safety proof.

## Parameter-scope rename conflicts

IMPLEMENTED (pending CI): declaration-anchored same-procedure parameter-name conflict evidence, bounded scan and distinct write refusal. Tests cover a conflicting parameter, a name used only in another procedure, text-valid dry run and blocked application. Local variable scopes and named arguments remain unsupported; no complete lexical safety proof.

## Rename validation contract and CI regression

IMPLEMENTED (pending CI): fix the parameter-conflict regression fixture to query `other.dm`, which contains `boundary_add`. Both Windows and Linux integration runs for `7d2d462` stopped at fixture lookup (`StopIteration`); BlueMoon compatibility passed. Expose plan scope evidence and the hard-blocker flag directly in dry-run/precondition reports without changing text validation status or relaxing write guards. Assertions cover known parameter/member blockers and a nonblocking, incomplete scope report. No complete rename proof claimed.

## Local scope rename review evidence

IMPLEMENTED (pending CI): declaration-anchored local scope ranges, bounded overlap scan, and verified same-procedure parameter shadowing hints. Explicit inferred range ends, scan limits and unsupported states. Local overlap remains review-only; no hard write blocker added for legal shadowing. Fixture covers nested local overlap, same-procedure parameter shadowing and unrelated procedure isolation. Parameter-to-local capture, field capture and post-edit binding equivalence remain open.

## Named argument evidence for parameter refactoring

IMPLEMENTED (pending CI): AST bare-identifier argument labels, candidate parameter indices and bounded reverse-caller reinspection for verified parameter rename targets. Preserve existing opaque argument classification and never generate edits for labels. Tests cover positional versus named calls and original/proposed labels in reverse caller evidence. No complete mapping, virtual dispatch or post-edit binding proof.

## Pre-edit symbol capture evidence

IMPLEMENTED (pending CI): current SymbolId evidence for exact-token unqualified uses in verified local/parameter body scopes. Reports possible capture of existing references and redirection of renamed references to active inner locals. Bounded scans, unresolved counters and explicit incomplete coverage. Tests exercise parameter capture, nested local rebinding, parameter-to-local rebinding and unrelated procedure isolation. No post-edit reparse or automatic writes; capture is review-only.

## Isolated semantic rename probe

IMPLEMENTED (pending CI): opt-in bounded temporary source copy, two sequential native parses, observed input comparison, selected-token binding probes with same-line column adjustment and final original-source hash scan. No workspace source writes or new application authorization. Regression tests exercise a partial field rename with an unresolved/mismatching modified use and verify original bytes. Whole-program equivalence and unchanged-reference/declaration correspondence remain open.

## Projected declaration identity and bounded reference watches

IMPLEMENTED (pending CI): project versioned SymbolIds and same-line declaration columns through selected edits, compare selected tokens to intended identity, and re-probe up to 100 omitted exact plan locations and existing capture candidates. Separate mismatch/unknown/omitted counters and incomplete states. Regression extends partial field rename to require declaration mismatch and omitted-location evidence. No general AST equivalence or mandatory apply gate.

## Semantic apply gate

IMPLEMENTED (pending CI): session-local semantic validation receipt bound to plan, revision, selected edit set, output hashes, source/config manifest, DME and native worker hash. Optional ID on both apply APIs; operator opt-in mandatory policy. Recheck fingerprint under the write gate before journal/replacement, refuse inconsistent or mismatched receipts, invalidate after replacement/new plan/new check. Existing partial mode retained without receipt unless strict policy enabled; rollback unaffected. Regression covers inconsistent and wrong receipts and changed selection, not yet successful strict-mode application. No full equivalence or external writer exclusion.

## Pre-1.0 API policy

Backward compatibility is not a requirement before 1.0.0. Prefer a single coherent contract over legacy compatibility paths. Rename application now always requires a current consistent semantic validation receipt; semantic checking is the default, with text-only inspection still available but unable to authorize writes. Positive one-file and multi-file fixtures exercise the required path, invalid and superseded receipt rejection, and persistent recovery. CI pending.

## Change Signature: parameter permutation impact

IMPLEMENTED (pending CI): revision-checked read-only parameter permutation preview, original and proposed indices, default/constraint presence, bounded reverse caller AST analysis, positional slot projections and named/opaque/omission evidence. Virtual and unresolved counts are explicit; no automatic edits or full safety claim. Regression covers permutation, default gap, positional reorder, named and opaque calls, invalid indices and pagination. Future work: signature family/default dependency analysis and safe source edit planning.

## Change Signature: family and default dependencies

IMPLEMENTED (pending CI): bounded semantic inheritance family scan with same-owner definitions, shape comparison and indexed incoming calls; syntactic parameter dependencies in defaults/input constraints and prior-to-forward risk after permutation. Regression covers explicit non-lexical inheritance, mismatching names, unrelated types, ancestor relation and reordered default dependencies. Candidate orders are not editable plans or equivalence proofs; sibling closure and side effects remain open.

## Change Signature: argument evaluation-order evidence

IMPLEMENTED (pending CI): bounded syntactic effect summaries on arguments, explicit assignments/increments and calls, unknown effects for operators/complex forms, hypothetical positional inversion pairs with read/write overlaps and aggregate risk counts. Named labels excluded from writes; named/mixed calls not projected. Regression covers increment/read conflicts, nested calls, literal reorder and named argument effects. No automatic edits or purity proof.

## Change Signature: arity migration preview

IMPLEMENTED (pending CI): retained-index/added-name request, removed parameter and potential added-name body access evidence, removed default dependencies, dropped argument effects and new slots in candidate direct-call projections. Existing permutation requests remain the same at the MCP level; no compatibility mode. Family candidate orders suppressed for arity changes. Tests cover dropping a mutating argument, named argument removal, explicit new slots, retained default dependency and invalid added names. No inferred defaults, source edit plan or semantic equivalence proof.

## CI regression: field declaration coordinates

Build/test runs 49739765904 and 49740423292 compiled but failed the positive strict rename fixture: a native declaration point at the initializer delimiter yielded one use edit and an omitted declaration. Added unique same-line candidate reconciliation with independent native definition identity and declaration resolution verification, preserving approximate review behavior otherwise. Regression asserts the declaration is included. CI pending. BlueMoon 16a97ef passed.

## Signature source range evidence

CI 276a3a0 passed Windows/Linux integration and BlueMoon (49741438991 / 49741439323). Added optional physical source inspection for declaration and up to 16 call rows: bounded same-line balanced range scanner, count check, independent native procedure identity verification and original file hashes. Regression exercises declaration, literal and nested argument ranges. Also validates added parameter names with the host's reserved-name guard. Pending CI; no edits generated or applied.

## Shared refactoring text staging and signature candidate generation

IMPLEMENTED (pending CI): extracted source reads/hash/UTF-8 exact-range staging into RefactoringText, reused by rename and read-only signature text candidates. Signature text plan reports declaration and literal positional reorder replacements with before/after hashes, incomplete/uncertain sites, and no application authorization. Tests cover two exact replacements, computed output hash, unchanged source and refusal to rewrite effectful calls. Existing rename transaction, semantic receipt and rollback remain in place. Next: shared transaction ownership and signature-specific semantic validation; no signature writes yet.

## Shared refactoring transaction engine

IMPLEMENTED (pending CI): extracted workspace-scoped transaction lock, guarded writes, recovery state/status/discard and rollback into RefactoringTransaction. Rename delegates using mandatory semantic fingerprint verifier, shared plan invalidation event and staged-byte/recovery receipt cross-checks. Existing rename integration tests exercise single-file and multi-file writes, restart recovery and mixed rollback; no unchecked forward-write tool or signature application yet. Linux source range CI b974bda passed; Windows/BlueMoon pending at observation.

## CI repair: shared refactoring staging and transaction

Source-range commit b974bda passed Windows/Linux build and integration tests (49742495139) and BlueMoon compatibility (49742495242). Shared transaction CI 49743184748 failed at C# compilation with CS0136 (shadowed fingerprint local) and CS0266 (object assigned to JsonElement dictionary). Renamed the verified apply fingerprint variable and explicitly serialized signature text-plan output into JsonElement. Recheck required; signature application remains disabled pending the signature-specific semantic validator.

## Isolated signature semantic validation (first subset)

IMPLEMENTED (pending CI): shared SemanticSourceSnapshot capture/fingerprint primitives, signature semanticCheck for verified bare-parameter global permutations and literal exact callers, isolated before/after native queries, projected parameter reference set and call inventory comparison, source/worker recheck. Body name evidence now includes implicit argument-list candidates for permutation requests. Positive and unsupported regression fixtures. No write permission or receipt yet; observed correspondence is not complete semantic equivalence.

## Signature validator CI repair and literal correspondence

75e552c passed both workflows (49743437890 / 49743437974). d93a36c Linux build failed CS4007 at SequenceEqual(await Scan(...)); split the asynchronous snapshot read from comparison. Strengthened signature validation with direct AST integer/float/null literal identities, per-name argument mapping comparisons across parsed copies and parameter declaration location checks. Added assertions for literal identities and preserved literal mapping. Pending CI; no signature application API yet.

## Signature application API (restricted subset)

IMPLEMENTED (pending CI): workspace-scoped latest immutable signature plan and semantic receipt, mandatory isolated probe in preparation, exact whole-plan apply with shared transaction engine, explicit coverage acknowledgement, output hash and final input fingerprint guards. New plans replace previous signature receipts; any source replacement invalidates pending plans. Renamed rollback MCP endpoint to generic dm_refactor_rollback (pre-1.0, no legacy alias). Regression covers replaced plan, wrong receipt/hash, actual application, consumption, persistent recovery and rollback. Linux 1d75b8d passed; Windows/BlueMoon pending at observation. General arity changes, dynamic/virtual calls, complex parameters and nonliteral arguments remain analysis-only.

## Type Move: lexical and inheritance inventory

IMPLEMENTED (pending CI): dm_prepare_type_move read-only native projection, destination collision checks, external actual-parent descendants and direct-vs-transitive dependencies, preserved-parent vs lexical-parent evidence, bounded output and revision paging. Tests exercise moved subtree, explicit reparenting outside the subtree, changed implicit parent candidate, collision and invalid overlapping target. 1d75b8d passed both CI workflows; d8a11ed Linux application/recovery passed at observation. Next: typed declaration/reference and map dependency evidence before physical move planning.

## Type Move: typed declaration dependencies

IMPLEMENTED (pending CI): independent dm_get_type_move_dependencies query, shared path validation, bounded declaration-owned field/parameter/return type path inventory including root/global symbols and internal vs external owners, projected paths, unresolved-target and unavailable-location counts. Tests cover internal field, external field, global field and typed parameters with revision-checked pagination. No source ranges or writes. b227161 Linux CI passed at observation; Windows and BlueMoon pending. Next: local declarations, expressions and map references.

## Type Move: procedure AST references

IMPLEMENTED (pending CI): optional type-path collector in shared AST visitor, independent dm_get_type_move_expressions endpoint, local/loop/catch type declarations and explicit absolute prefab/new references, bounded work/rows and stable pagination. Tests cover typed local, constructor, literal path and projected path. Field initializers, relative/dynamic syntax, maps and physical edit planning remain separate. Previous 417b70a CI still pending at observation.

## Type Move: map dictionary dependencies

IMPLEMENTED (pending CI): added per-map DMM/TGM dictionary inventory of used and unused matching prefabs, weighted placement counts, projected paths, override review indicators, current type resolution and hash/revision paging guards. Regression covers shared dictionary keys, unused prefab, overrides, pagination and stale hash. Reuses resource worker and semantic graph; no map rewrite or full project map discovery. b227161 passed both CI workflows; 417b70a build cancelled, be1a930 running at observation. Next: folded type references inside field initializers and map overrides, then physical edit planning.

## CI repair and folded type initializer dependencies

be1a930 Linux failed native compilation with E0716 (temporary ProcRef owner dropped while borrowed, 49746864497 / 153248708184). Bound the declaring TypeRef to a local before borrowing its path. Added read-only dm_get_type_move_constants: bounded folded field/global constant traversal, nested path/constructor/typed-null evidence, deduplication, unresolved/unavailable/truncation counters and paging. Regression covers direct/list typepath values, deduplication and ignoring string lookalikes. e74038b workflows were pending at observation; combined repair/feature pending CI. Map override values and physical range planning remain outstanding.

## Type Move: physical absolute-path range candidates

IMPLEMENTED (pending CI): TypeMoveSourceRanges optional enrichment for declaration inventory and expression pages; exact bounded source text, native type ID/role confirmation, hash and revision recheck, explicit unsupported roles and bounded probes. Tests cover declaration candidates, exact physical spans and review-only locals. a68fb98 CI was still pending at observation; no write authorization or full declaration reopening/macro proof. Next: broader typed declaration coverage, map overrides and project-wide completeness before transaction planning.

## Type Move: partial text staging

IMPLEMENTED (pending CI): TypeMoveTextPlan aggregates bounded first pages of four inventories under one revision, stages internally verified physical ranges via RefactoringText, coalesces duplicates, rejects collisions/overlaps/stale hashes and reports before/after hashes plus explicit unsupported evidence. Regression independently reconstructs candidate bytes, checks hashes, unchanged source and destination collision refusal. No write permission or semantic receipt. a68fb98 builds still running and 680c0f0 queued at observation. Next: broaden range coverage and map/override inventory, then isolated semantic validation.

## Type Move: isolated structural trial

IMPLEMENTED (pending CI): TypeMoveSemanticProbe optional semanticCheck for partial text plans, shared bounded source snapshot, isolated original/modified native parses, internal fail-closed whole-type shape inventory, projected type paths/actual parent edges/own member declaration and definition counts, bounded mismatch reports and input recheck. Tests exercise an isolated same-parent move and a deliberately incomplete migration. a68fb98 Linux passed at observation; Windows/BlueMoon running. No write permission or receipt. Effective bindings, typed signatures, map overrides and declaration reopenings still require coverage.

## CI repair: absolute type header role resolution

10b8769 Linux native navigation integration failed (49748250342 / 153253958574): both declaration candidates returned symbol_identity_or_role_mismatch; no verified ranges. Added a narrow native type-declaration role fallback for exact bare absolute source headers supported by matching active TreePath/TypePath annotations and the original ObjectTree type location in the same file and line. Preserves macro precedence; no relaxation of the host identity/role gate. Added direct definition regression and actual/expected role/identity diagnostics on rejected candidates. Pending CI. e235ab1 structural trial and subsequent metadata extension not yet confirmed; defer further validator expansion until this regression is resolved.

## Type Move: typed member and parent procedure correspondence

9ac637a Linux integration and BlueMoon compatibility passed; Windows running at observation. Expanded bounded native shape export and isolated comparison to projected declared field types/flags, procedure signatures and parent procedure targets, with varargs/visibility, default/constraint and body presence. Structural metadata is projected only on the baseline, and only for explicit type paths and parent owner identities. Added positive typed-member preservation and negative external field/parameter mismatch assertions (when modified parse is available). Pending CI; no write authorization or expression equivalence. Next: effective member resolution and exact typed-declaration ranges, then complete migration coverage.

## Type Move: effective member resolution

IMPLEMENTED (pending CI): whole-tree shape comparison now includes effective field value owners vs declaration owners/types, and static get_proc owner/definition index. Root/global scope independent, bounded inheritance/member lookup work, fail-closed output cap. Added positive same-parent and negative same-named member resolution after reparenting tests (local field value override retained while declaration owner changes). 435d235 CI had not completed at observation. No body reference correspondence or write authorization; next verify CI and expand typed declaration physical ranges.

## Type Move: typed declaration physical candidates

IMPLEMENTED (pending CI): added declaration name/identity metadata to native typed dependency inventory, optional includeSourceRanges for simple field and bare parameter slots, exact syntax/name role/identity verification, parameter declared type validation and slash-preserving ranges. Existing text staging is intentionally unchanged until these new candidates pass CI; complex declarations and return types remain review-only. Added positive regression checks for internal/external fields and typed procedure parameter. 435d235 BlueMoon passed; 92faa9f builds pending/running at observation.

## CI repair: declaration source coordinates on Windows

9ac637a Windows navigation integration failed (49749119189 / 153256873152) with unsupported_or_ambiguous_source_syntax on both moved type headers despite successful direct native definition. Suspected approximate parser end-column vs normalized CRLF line length. Declaration-only range verification now derives coordinates from exact header/declaration grammar and validates native identity/role at the physical identifier, without bounding approximate delimiter column. Expression point checks unchanged. Added bounded rejection coordinate diagnostics and explicit LF/CRLF header regression on each OS. f819697 builds still running at observation; typed range staging remains deferred until integration CI succeeds. Pending CI; root cause hypothesis not yet confirmed.

## CI repair: bare typed field declaration resolution

f819697 Linux and Windows integration failed (49753311463 / 153270855535 and 153270856307). Both typed parameter candidates verified on both platforms; three bare field candidates failed definition resolution on Linux and preliminary syntax/column bounds on Windows. The preceding b57a2fb removes approximate declaration column bounds. This patch adds narrow native fallback for unresolved simple typed field names, same-line Variable annotation, exact source prefix, own declaration file/line and unique owner/identity, preserving macro/lexical precedence. Direct regression checks internal, external and global field declarations; rejection diagnostics include query coordinate/status. 92faa9f BlueMoon completed successfully. Pending CI; typed candidates not yet staged.

## Type Move: map override constant dependencies

IMPLEMENTED (pending CI): extracted shared bounded constant path traversal for ObjectTree and resource workers. Added overrideValues mode to dm_get_type_move_map_references, scans all dictionary entries including external and unused prefabs, deduplicates nested parsed constant references by override and kind/path, reports key frequency, target resolution and truncation. Regression covers direct/list references, deduplication, string lookalikes, unused entries and paging. No map write or source-token proof. b57a2fb BlueMoon passed but Linux failed bare field resolution (49753858542 / 153273968160); 7952739 repair pending. Typed staging deliberately unchanged pending confirmation. Overall roadmap at 113 tools / eight groups, no new tool declaration in this patch.

## CI repair: DMM override name serialization

f9dfc7e Linux native resource worker failed compilation with E0277 (49755366557 / 153276991827): dreammaker::ast::Ident does not implement serde::Serialize. Serialize the identifier's string slice explicitly. Native semantic tree worker compiled before this error. 7952739 BlueMoon completed successfully; its full integration build was superseded. The persistent dev branch batches changes before fast-forward integration into main. Pending CI.

## Type Move: typed staging and bounded multi-page plans

IMPLEMENTED (pending CI): TypeMoveTextPlan stages verified typed field/parameter candidates in addition to absolute declarations/expressions; traverses up to four pages of sixteen rows per inventory, validates continuation and consistent totals, reports oversized/capped/unvisited evidence, and bounds unique edits before byte staging. Regression verifies existing typed candidates in staged edits and a same-parent move with nineteen typed dependencies spanning two pages, independently checked by isolated semantic probe. Complex moves remain partial; no inheritance, reopening, resource or write authorization changes. Integration depends on the earlier field-resolution repair. Batch development in dev.

## Type Move: explicit parent_type migration candidates

IMPLEMENTED (pending CI): typed dependency inventory includes an own source-backed parent_type expression when its actual direct parent moves. Exact single-line literal parent assignment plus independent native type identity/role produces a physical candidate, staged by the same multi-page plan. Existing fixture checks external inheritance dependency projection and presence in staged edits; isolated mismatch reports check no external parent edge drift when modified parse succeeds. Implicit parent selection, computed assignments and repeated type headers remain review-only. No writes or receipt. Third commit in dev integration batch.

## Batched dev integration

The persistent dev branch contains three implementation commits (69d54b6, d9e9c5d, 7856ddc) and this contract/documentation reconciliation. Main is integrated only at batch boundaries via a non-forced fast-forward lease; both existing CI workflows trigger on main. At review, f9dfc7e workflows had failed at native resource compilation; serialization repair included in the batch. No local execution or CI success is claimed for the new batch. Both branches retain the same history after successful integration.

## CI repair and type move inventory accounting

229a43e Linux integration (49756946636 / 153282010132) passed native compilation and reached the late navigation test, but failed at line 915: the typed-field regression reused the original field-reference result variable for a definition response. The actual edited reference result contained one expected read. Renamed the declaration result and strengthened the retained field identity assertion. The text plan now rejects inconsistent page totals, premature termination and missing/duplicate range rows, and exposes observed-row inspection/verification counts separately from full migration completeness. Regression checks partial and multi-page inventories. No write permission or semantic equivalence claim. Pending CI.

## Type Move: local declarations and explicit return types

IMPLEMENTED (pending CI): narrow physical range grammar for standalone typed local declarations and bare procedure headers with explicit absolute return type suffix. Rechecks native local/procedure declaration role, same file/line, declared type, and name (plus procedure owner for return types); returns declaration identity as evidence. Uses existing bounded staging and isolated shape trial. Regression expects local and return ranges to stage in the same-parent migration fixture, with adjusted multi-page counts. No loop/catch/multiline/complex syntax support or authorization. 3ed5cc2 CI was in progress at observation.

## Type Move: combined parameter and return declarations

IMPLEMENTED (pending CI): the simple bare-parameter range grammar accepts an independently bounded absolute return type suffix. A combined procedure header now yields two non-overlapping edits with the original leading-slash conventions preserved. The same-parent isolated fixture expects both edits and retains the shape correspondence check. Defaults, complex headers and macro origin remain unsupported. Previous integration CI was still building; this batch remains on dev to avoid superseding it.

## Type Move: bounded physical header reopening inventory

IMPLEMENTED (pending CI): separate native header evidence scan across observed workspace DM files, exact standalone absolute paths, active same-line annotation and global ObjectTree identity, original vs additional declaration distinction, review-only unconfirmed hits, explicit file/byte/row limits. Host exposes the evidence on existing text plans without staging additional headers until verified on CI. Regression covers two active headers across files and an inactive duplicate. Linux 3ed5cc2 integration passed at observation; Windows and BlueMoon still running. No write permission or complete reopening guarantee.

## Type Move: exact reopening staging

IMPLEMENTED (pending CI): native header evidence includes the SHA-256 of its branch source bytes. The host checks revision, projected identity, complete source spelling, source hash, range bounds and edit capacity before staging active standalone headers; duplicate primary evidence coalesces. Added a positive two-file isolated shape trial and checks that inactive duplicates are not edited. No automatic application or exhaustive reopening coverage. Previous batch CI was still running at observation.

## Type Move: inheritance preservation review proposals

IMPLEMENTED (pending CI): distinguishes own source parent_type expression, unverified own value and absence of an observed own value from lexical equality. Reports required preservation, proposed explicit assignment for narrow implicit candidates and verified primary-header anchor/hash. Existing source assignments are review-only rather than replaced by an inferred insertion. Host includes bounded inheritanceReview alongside staged edits; no insertion or write authorization yet. Regression covers cross-parent move, same-lexical explicit assignment and changed effective member lookup. Prior CI remains in progress.

## Type Move: prioritize relevant header scan files

IMPLEMENTED (pending CI): bounded deterministic priority hints from moved ObjectTree declaration locations and own field/procedure source locations precede the remaining active file inventory. Retains the 64-file/16-MiB scan cap, bounds priority work and reports priority coverage separately. Regression checks both reopening member files are prioritized. No game-specific assumptions or exhaustive discovery claim.

## Type Move: isolated parent preservation insertion trial

IMPLEMENTED (pending CI): preserves original path-only shape comparison; eligible unique absolute top-level header proposals are separately tried in the isolated copy after verifying manifest hash and corresponding staged edit. Bounded descending-line insertions preserve indentation and physical newline, then reparse and compare actual parent edges and effective member ownership. No normalization of parent_type control-field inventory changes, no workspace writes. Regression asserts original cross-parent mismatch and restored parent/procedure/field binding evidence in inheritanceTrial. Previous 41a5372 CI fully passed.

## Type Move: parent trial output fingerprints

IMPLEMENTED (pending CI): independently verifies the path-only output hash before parent insertion; returns per-file path-only and modified trial hashes, byte lengths and insertion counts. Regression verifies the workspace source remains unchanged. Keeps the path-only observation distinct from the second trial comparison.

## Type Move: static body binding comparison

IMPLEMENTED (pending CI): fixed CS0136 build failure (8dd18ca), then added a bounded optional traversal mode to existing AST visitor for static call/field binding candidates. Native shape includes per-definition ordered candidate sequences, projecting structured receiver/target/owner paths. Host compares changed procedure groups; cross-parent fixture includes an inherited field read and call, expecting mismatch before parent preservation and equality after the isolated insertion. Unresolved and lexical candidates are explicit; no exact local identity or runtime guarantee. No write permission.

## Type Move: detailed body-binding mismatch evidence

IMPLEMENTED (pending CI): separates call/field ordinal mismatches, retaining bounded expected/actual candidate rows and explicit added/removed entries. Tightens event caps at collection time and retains unresolved static-field candidates. Regression checks exact old/new inherited call target and field declaration owners, and zero differences after parent preservation. No runtime or exact physical-site equivalence claim.

## Type Move: direct constant initializer ranges

IMPLEMENTED (pending CI): folded value inventory supplies direct prefab shape and same-line declaration identity; host checks exact simple literal RHS plus native field declaration and type roles before staging. Adds constant inventory source-range probing to the existing bounded dry run. Regression checks direct path migration and string exclusion. No apply permission; lists/computed/implicit values remain review-only.

## Type Move: nested literal path list ranges

IMPLEMENTED (pending CI): bounded folded literal path tree preserves positional list nesting and duplicate leaves. Exact RHS grammar comparison and per-occurrence native type resolution allow additional disjoint ranges for one inventory row; host verifies edit identity and bounds before staging. Tests exercise nested duplicate path leaves, retain deduplicated inventory rows, and exclude strings. No associative/computed or macro edit claims.

## Type Move: associative path-only lists

IMPLEMENTED (pending CI): folded literal shape encodes associative key/value entries without losing positional list shape compatibility. Full source grammar matches association and nesting; each key/value occurrence is independently resolved. Regression includes nested associative values and repeated paths. Prior 5671529 Linux/Windows/release and BlueMoon CI all passed.

## Type Move: folded constant path equivalence

IMPLEMENTED (pending CI): whole-tree shape adds per-field projected folded dependency sets and bounded ordered literal path trees, including associative roles. Reports per-field differences and coverage counts for available path shapes/unavailable initializers. Fails on truncated path traversal; parent_type is represented by actual parent edges rather than comparing its intentional control-field insertion. Positive isolated move now includes a direct literal and nested associative initializer; expects complete observed constant range coverage and zero path mismatches. Arbitrary computed/scalar value equivalence remains outside proof.

Shared native constant grammar now resides in type_constant_paths.rs itself, avoiding a semantic-worker-only module dependency when compiled by the resource worker.

## DMM Type Move: verified prefab path ranges

IMPLEMENTED (pending CI): optional source range evidence for map prefab references, using a bounded physical byte scanner reconciled with native dictionary entries. Retains unused dictionary keys, respects quoted strings/comments/override blocks, rejects ambiguous syntax, and reports original SHA-256 and exact byte spans. Tests cover used and unused dictionary entries and an overridden prefab. No writes or override range claims.

## DMM Type Move: isolated prefab-only map trial

IMPLEMENTED (pending CI): complete bounded selected-map prefab candidates stage exact non-overlapping byte replacements into a temporary copy. Separate native resource worker compares projected dictionary, grid and unchanged parsed override display fingerprints, with worker and copy hashes checked. Reports mismatch categories and no write permission. Tests check unused dictionary entries, unchanged source bytes, and reject partial page trial. Prior build #120 compiled Linux native workers but failed a regression expectation: 18 inferred typed nulls plus two explicit constants. Fixed test separately on main (482755a), merged into dev without rewriting history.

## DMM Type Move: override literal ranges

IMPLEMENTED (pending CI): native override inventory includes bounded literal shape and enclosing entry counts. Physical scanner isolates simple assignments while respecting quoted strings, nested braces and parentheses. Complete pure literal/list RHS matching provides byte ranges including repeated leaves, preserving strings. Regression verifies four semantic rows and five physical ranges. No write permission.

## DMM Type Move: isolated override-only semantic trial

IMPLEMENTED (pending CI): native map fingerprints use tagged pure literal tree shapes for both baseline and modified map, projecting only override paths in override mode. Other parsed values use display evidence, with separate dictionary/grid fingerprints. Host flattens verified repeated ranges, validates original bytes/projection and compares affected override counts. Tests require 4 dependency rows / 5 edits / 3 affected values and unchanged original map bytes. Build #121 and BlueMoon #115 passed on main 482755a.

## DMM Type Move: combined map projection

IMPLEMENTED (pending CI): complete prefab and override inventories from the same semantic revision and map SHA-256 are reconciled into one byte-preserving trial; native baseline projects both roles. Tests expect one prefab row and four override rows / six physical edits in one map, unchanged original. Build #122 failed because dmm-tools-cli lacked a direct SHA-256 dependency; corrected the pinned manifest and lockfile patch in f3e2362.

## Type Move: project map discovery and unified candidate manifest

IMPLEMENTED (pending CI): includeMaps opt-in on existing text-plan tool discovers bounded DMM files via shared source snapshot, trials each complete combined map inventory, collects physical byte edits and unified DM/DMM file hashes. Rechecks full observed manifest after analysis. Unverified maps remain explicit; no write authorization or joint semantic proof. Regression checks two affected maps and nine physical map edits with unchanged workspace bytes.

## Type Move: joint isolated DM + DMM evidence

IMPLEMENTED (pending CI): map edits are reapplied inside the same source snapshot as DM edits, with exact manifest, worker and map hashes; original and transformed map shapes are reparsed and compared again. Modified DME type tree validates every projected edited map target. Joint status requires path-only DM shape consistency; inheritance trial remains independent. Added positive fixture with two map edits alongside same-parent DM relocation, checks unchanged original bytes. Shared bounded byte staging extracted from MapTypeMoveTrial.

## Type Move: mixed-file transaction foundation

IMPLEMENTED (pending CI): shared transaction and persistent recovery path validation now allow canonical workspace-relative DM and DMM files, with existing size, hash, link and extension restrictions retained. Existing DM-only source readers remain restricted. No new public write endpoint in this commit.

## Type Move: first restricted transactional write tier

IMPLEMENTED (pending CI): two tools retain and apply only internally generated, fully observed range-verified same-inheritance plans with consistent joint map/DM evidence. Semantic receipt binds original snapshot, both native workers, revision and exact reviewed output hashes. Shared mixed-file recovery engine handles apply/rollback. Regression exercises refusal of incomplete typed-null plan, wrong semantic ID/hashes, two-file DM+DMM apply, journal status, consumed plan and byte-exact rollback. No automatic application or complete dynamic/macro/runtime proof.

## Type Move: declaration-backed implicit typed-null coverage

IMPLEMENTED (pending CI): folded typed nulls with exact declaration identity/type and matching verified field range are accounted for separately, requiring the actual source line to be a bare declaration without an initializer. Does not manufacture a physical range or change previous inventory counters. Transaction eligibility uses complete accounted-for evidence; unresolved/explicit cases remain review-only. Positive fixture expects 18 reconciled nulls and 26 unchanged physical DM edits. Prior Build #124 and BlueMoon #118 passed; first transaction package integrated separately as bb18f32 for CI #125.

## Type Move: mixed recovery and stale project receipt regression

IMPLEMENTED (pending CI): regression mutates an otherwise unchanged map after type-move preparation and checks refusal before any source writes or journal creation. Reproduces mixed original/applied DM+DMM recovery state, verifies map conflict prevents all rollback writes, then restores only the still-applied DM file. This simulates interruption via a controlled on-disk fixture; it does not kill a process during the actual file replacement.

## Type Move: explicit parent-control comparison

IMPLEMENTED (pending CI): parent-preserved comparison narrowly accounts for newly introduced undeclared parent_type control fields and effective control owners only when tied to an anchored insertion and actual ancestor chain, with unchanged declaration metadata. Ordinary fields, signatures, parent edges and body bindings remain strict. Joint map evidence now also supports the parent-preserved variant separately from the path-only trial. Shared deterministic insertion helper exposed internally; still no write authorization in this commit.

## Type Move: parent-preserved transaction variant

IMPLEMENTED (pending CI): complete anchored parent-preservation proposals with consistent isolated type and joint map comparison can be retained as a transaction. The plan includes insertion identities, intermediate and final hashes, and counts insertions toward the edit cap. Apply reconstructs the path-only output, checks its hash, replays validated insertions, and checks final reviewed hashes before shared journal/write. Cross-parent DM+DMM regression verifies rejection of intermediate hashes, application and exact rollback. No unverified parent rewrite.

## Type Move: absolute member owner ranges

IMPLEMENTED (pending CI): active header scanner inventories explicit absolute proc/verb/var member owner prefixes, reconciles each with the native member definition, and shares existing file/row/byte caps. Host stages only the owner range with exact original file hash; unresolved member candidates block apply. Fixture moves a type with absolute field and procedure definitions in a separate file and checks isolated semantic consistency. Build #125 and BlueMoon #119 passed; previous four-commit package sent to main as be2aecd for Build #126.

## Type Move: absolute typed field suffixes

IMPLEMENTED (pending CI): independently verifies declared type suffixes on explicit absolute field declarations, extends exact bare-declaration typed-null reconciliation, and requires native member source file equality as well as line. Regression expects three owner edits and two typed field references, including distinct owner/type ranges on the same line and external consumer references. No arbitrary macro or relative syntax support.

## Type Move: absolute procedure signatures and initializer ranges

IMPLEMENTED (pending CI): recognizes explicit absolute proc/verb owner headers in the existing narrow parameter and return range grammar; supports exact absolute field LHS for literal initializer range verification. Native declaration identity checks unchanged. Regression covers internal/external absolute signatures with three distinct edits on the same line and absolute literal field with separate owner and RHS ranges, requiring fully accounted observed dependencies and consistent semantic comparison.

## Type Move: bounded multiline bare signatures

IMPLEMENTED (pending CI): a logical header adapter reuses the strict existing parameter/return grammar and maps each candidate back to original line/column coordinates. Native declaration identity queries use the physical identifier location, not the edited suffix line. Limits 16 lines/2048 characters; rejects nested parentheses, comments/macros, ambiguous candidates and split path tokens. Regression expects three typed dependencies and four physical DM edits on distinct lines, with unchanged isolated type shape.

## Type Move: independent scalar default arguments

IMPLEMENTED (pending CI): strict parameter slot grammar accepts null and signed decimal numeric defaults without editing their bytes, allowing typed parameter/return migrations in single- and multiline signatures. Rejects path-valued defaults, calls, arbitrary identifiers and operators. Regression expects four verified type dependencies and five total physical edits, with consistent isolated type shape. Build #127 for previous package is in progress.

## Type Move: multiline literal initializer ranges

IMPLEMENTED (pending CI): bounded multiline list initializer adapter preserves physical coordinates for every folded literal occurrence, including associative keys and nested values. Exact field identity stays on declaration line; native type queries use each occurrence line. Host permits ordered additional constant ranges across at most 16 lines with the same hash and symbol. Regression expects one deduplicated constant dependency and three physical leaves plus the type header, with consistent isolated type shape.

## Type Move: relative descendants under an absolute anchor

IMPLEMENTED (pending CI): bounded source scanner observes simple space-indented relative child headers beneath an active absolute ancestor and validates each chain link against native TreePath annotations. The host checks exact physical spelling, original hash and staged ancestor range, accounts primary relative declaration inventory rows separately without redundant edits, and retains review-only evidence otherwise. Regression expects one physical edit moving a three-type subtree with unchanged isolated type shape. Build #128 passed the absolute field regression but failed final multiline parameter coordinates; c63df5c repairs delimiter-vs-token coordinates and preserves diagnostic evidence, integrated into both branches separately.

## Type Move: exact relative nesting prefixes and tab support

IMPLEMENTED (pending CI): relative-header scan compares exact whitespace prefixes and accepts uniform tab indentation as well as spaces. Host independently checks each retained parent link, strict prefix extension, projected full path and common staged anchor, rather than trusting an ancestor-only relationship. Added tab-indented three-type subtree regression. Mixed indentation and ambiguous lexical chains remain outside automatic coverage.

## Type Move: direct relative root within unchanged lexical parent

IMPLEMENTED (pending CI): recognizes a direct relative root beneath an unchanged absolute parent when the destination has the same lexical parent. The host checks context header bytes, exact leaf projection and all descendant links; only the relative leaf spelling is edited. Transaction eligibility permits a verified relative-root candidate without an absolute edit but still requires all existing semantic and map checks. Regression covers direct relative root rename, covered grandchild and refusal of cross-parent relocation. Build #129 and BlueMoon #123 passed; the previous six-commit batch is now in main at c133771 for Build #130.

## Type Move: relative root DM/DMM transaction regression

IMPLEMENTED (pending CI): regression verifies cross-parent relative-root refusal and same-parent relative-root preparation, exact single DM leaf edit, two map references, journaled mixed-file application, expected output hashes and exact two-file rollback. No runtime or unbounded lexical coverage claim.

## Preprocessor: bounded source-range origin evidence

IMPLEMENTED (pending CI): added dm_get_source_origin with physical same-line ASCII range, source SHA-256, active macro use and definition overlaps, historical definition locations, diagnostic/coverage flags and bounded scanning. Tests distinguish two historical definitions of the same macro and a no-overlap source range. No claim of complete token provenance or automatic macro rewriting; tool count 116. Prior Build #130 Linux passed; Windows and BlueMoon were not yet complete when this work started.

## Type Move: transaction source-origin evidence

IMPLEMENTED (pending CI): before retaining a write-capable type-move receipt, query native source-origin evidence for every physical DM edit at the reviewed revision; match SHA-256 and exact source text. Observed macro overlaps block preparation. Unavailable or changed ranges block preparation; incomplete annotation scans with no reported overlaps remain explicitly counted and do not establish complete provenance. Regression assertions cover typed, mixed DM/DMM, parent-preserved and relative-root transaction fixtures. No expansion trace or new write authorization. Previous main c133771 Build #130 and BlueMoon compatibility both completed successfully.

## Source Origin: bounded batch inspection

IMPLEMENTED (pending CI): added dm_get_source_origins for 1–8 same-file ranges, with one digest computation, stable input ordering including duplicate ranges, per-range scan limits, shared 256 KiB serialized-row budget and whole-batch rejection on invalid input. Type-move preparation groups physical DM edits by file and chunks them in batches of eight; independently verifies each returned range, revision, original SHA-256 and exact text before retaining the plan. Reports request count and retains original edit ordering. Regression compares single and batch responses for both historical macro definitions and a direct range, and asserts fewer requests on the typed transaction fixture. Tool count 117. No performance benchmark or new provenance guarantee; prior main 49b19fe Windows/Linux and BlueMoon CI still building at observation.

## Shared source-origin refactoring gate

IMPLEMENTED (pending CI): extracted bounded per-file batch verification into RefactoringSourceOrigin and reused it for Type Move, signature preparation and consistent rename semantic receipts. Checks selected physical ranges, original hashes, exact text, ordering and revision; refuses observed macro overlaps or unavailable ranges. Rename preserves the read-only semantic probe report but marks the write receipt ineligible on origin failure. Incomplete scans without reported overlaps remain explicit and do not prove direct token provenance. Regression covers successful single/multi-file rename receipts, signature receipts, invalid and stale native batches. Linux CI 49778251296 compiled but failed navigation at the missing hashlib import; fixed in 000e40f. No expansion trace or macro rewriting support.

## Source Origin: physical macro argument evidence

IMPLEMENTED (pending CI): bounded same-line invocation scanner anchored to active macro-use annotation and exact physical macro name. Separates top-level argument slots while tracking nested parentheses/brackets, returns overlapping argument text/ranges and historical definition location. Caps 2048 physical bytes, 32 slots, depth 16, 16 reported candidates and bounded annotation/response budgets. Refactoring receipts reject observed argument overlap alongside direct macro annotations. Strings, continuation, comments and unsupported syntax remain outside this scanner; function-like definition identity and token expansion are not proven. Regression covers first/second arguments, nested parentheses and unrelated prefix. Previous batch CI 49778758464 Linux failed on the same missing hashlib import, already fixed on main b66c5d2; original BlueMoon 49778251314 passed. No tool count change.

## Source Origin: historical parameter and replacement token evidence

IMPLEMENTED (pending CI): correlate observed physical argument candidates to the exact historical macro definition via name and native definition Location; ambiguous or unavailable identities never fall back to the latest spelling. Fixed and variadic arity mapping is conservative, excluding bracket-containing invocation grammar because the pinned SpacemanDMM parser counts parentheses only. Index bounded original replacement-token identifier counts and adjacency to stringification/hash and token-paste operators (32 parameters, 4096 substitution tokens); expose evidence through existing source-origin and dm_get_macro responses. Tests cover two historical definitions with different parameter names, repeated replacement identifiers, stringification and token paste. No generated-token trace, runtime evaluation count or expanded nested invocation identity. No new tool declarations or relaxation of refactoring write checks. BlueMoon compatibility for b66c5d2 passed; its core CI was cancelled; 7feff93 workflows were still running at observation.

## Macro dependency candidate graph

IMPLEMENTED (pending CI): bounded forward/reverse name graph across historical replacement token streams, excluding parameter identifiers and stringification/paste operands. Caps 4096 tokens/32 parameters per definition, 2 million scanned tokens and 100000 edges; walks cap 20000 examined edges/2000 rows and depth 16. New dm_get_macro_dependencies provides shortest candidate witnesses, root-cycle evidence, pagination, revision and coverage flags. Regressions cover chain, reverse traversal, depth boundary, pagination, shadowed parameter, lexical cycle and stale revision. No exact expansion binding or integration into automatic invalidation. Linux CI for 7feff93 passed at observation. Tool count 118.

## Macro dependency witnesses and candidate file impact

IMPLEMENTED (pending CI): each name-level graph edge retains a historical source-definition sample and replacement-token occurrence count across scanned history, without resolving the target definition. Forward and reverse paths and root cycles expose the original edge direction and source sample. Optional incoming use-file impact aggregates observed root and candidate-dependent use annotations separately, with bounded file/annotation counts and independent pagination; no automatic invalidation or confirmed expansion claim. Regression covers witnesses, direction, counts and file aggregation. Fixed Windows failure in 7feff93 navigation: relative type-move expected bytes now use the reviewed physical edit range and preserve CRLF/LF, retaining exact byte and rollback assertions. That revision passed Linux and BlueMoon; subsequent 6408152 CI is still compiling. Tool count remains 118.

## Historical macro replacement edit impact

IMPLEMENTED (pending CI): seed the reverse replacement-name graph from historical definitions in changed files; traverse bounded candidate dependencies and aggregate observed use annotations of non-seed dependent names by file. The report includes deterministic shortest name-level witnesses, historical edge samples, coverage and scan-limit flags. Direct include and historical macro-use evidence remains unchanged; candidate information never authorizes reuse or bypasses full reparse. Added a separate three-file provider/wrapper/consumer integration fixture that checks a transitive witness and retained worker identity. Previous 6408152 Linux and BlueMoon CI passed; Windows failed at the same LF-only test already corrected in 83b7405. That newer revision is still running. Tool count remains 118.

## Persistent macro candidate snapshots

IMPLEMENTED (pending CI): optional native projection bounded by per-table byte budgets, 100000 inspected definitions/use annotations and existing 8 MiB export envelope. Separate typed C# diagnostic snapshot model normalizes tracked paths, checks row bounds, uniqueness and an independent projection fingerprint at load. Offline comparison traverses historical candidate names from changed file definitions, reports affected use-file samples with shortest witnesses and explicit limits. Old diagnostic snapshots remain readable with absent evidence; reference-cache environment export/fingerprints and restore policy are unchanged. Integration regression exercises fresh capture, cross-process compare with zero worker starts, tampered projection rejection and absent legacy evidence. At observation 83b7405 Linux passed, Windows and BlueMoon still compiling. Tool count remains 118.

## Before/after macro projection comparison

IMPLEMENTED (pending CI): optional fresh diagnostic comparison of saved and current macro candidate projections, including added/removed definition membership, added/removed name edges and observed use-count deltas. Source and analyzer stability checked around native parse; current impact and projection fingerprint exposed with independent bounded pages. Default snapshot comparison remains offline; no saved baseline replacement or semantic reuse authorization. Regression tests unchanged graph after a replacement value edit, rewired edges/new definitions/use counts, pinned pagination and rejected stale projection. At observation 83b7405 passed Windows/Linux/BlueMoon; 0fc31ca builds still running. Tool count remains 118.

## Strict pre-1.0 contracts and combined macro impact

IMPLEMENTED (pending CI): current-only schema 2 source snapshots with mandatory macro candidate projection/fingerprint; current-only schema 3 reference bundles with required dependency evidence; remove old native method fallbacks and schema 1 recovery journal migration. Replace compatibility fixtures with rejection tests. Fresh comparison exposes union of historical and current transitive candidate use-file impacts without authorizing restoration. Fixed snapshot test helper collision with MCP argument `name`, which caused Windows/Linux failures on 0fc31ca and Linux on 30d8a3b. BlueMoon on 0fc31ca passed. No tool count change (118). Recreate obsolete development caches/snapshots; resolve outstanding journals before upgrading.

## Reference invalidation planning with macro candidates

IMPLEMENTED (pending CI): schema 4 reference bundles capture a bounded independently fingerprinted macro candidate projection from the same fresh parse as the reference shards. Offline invalidation planning validates the projection against the saved inventory and reports transitive historical macro witnesses separately from resolved dependency evidence. Normalized projection storage is capped at 1 MiB, with explicit limited evidence on overflow. No extra parse on capture and no native worker starts for planning. Candidate evidence does not authorize reuse, and the actual restoration eligibility contract is unchanged. Regression exercises cross-session planning after a macro provider edit and strict schema 4 acceptance. Previous 30d8a3b BlueMoon passed; core failed on the test helper name collision already corrected in 6a5bded, whose CI is running. No tool count change (118).

## Bounded parallel hashing and lean restoration observation

IMPLEMENTED (pending CI): enumerate and bound source inventory before concurrent hashing, maintain deterministic ordinal output, check per-file metadata before/after hashing and retain both independent SHA-256 scans. Configurable 1–8 workers, default min(4, CPU count). Avoid capture-only manifest/shard serialization during validation; add host scan/verification phase timings to reference capture and validation, benchmark JSON and regression checks. Tests compare serial/parallel cross-process fingerprints and exact restored reference rows. No timestamp-based content cache or relaxation of semantic validation. Linux 6a5bded passed; Windows integration reached packaging, BlueMoon passed. Schema 4 runs still active. Speedup not measured yet.

## Snapshot export host allocation reduction

IMPLEMENTED (pending CI): retain parsed native export fields in SnapshotExport rather than round-tripping full environment/dependency/shard JSON through host serialization and parsing; verification callback uses the same owned view. Eliminate a string-to-document round trip during verified worker adoption. Add assembly timing and IPC request/response character counts and query count, with regression assertions on restored reference rows and metric presence. Current schema contracts and semantic reuse checks unchanged. Last fully verified revision at observation: 6a5bded (Windows/Linux/BlueMoon). Reference v4 and parallel hashing CI still outstanding. No measured speedup yet; tool count 118.

## Bounded native UTF-8 framing

IMPLEMENTED (pending CI): shared NativeJsonFrames for semantic and resource workers, direct UTF-8 serialization/parsing over process streams, buffered split/multiple-frame reads, 32 MiB request/response transport bound and byte-based IPC metrics. Reject incomplete, malformed or oversized frames; preserve returned JSON ownership and cancellation. Standalone .NET regression executable runs on both CI platforms in addition to the six MCP suites. No legacy character-count contract. At observation bdac540 Linux and BlueMoon passed, Windows pending; newer workflows not yet verified. No local .NET SDK or Rust compiler in this execution environment; actual throughput/memory gains unmeasured.

## Pinned semantic fingerprint observations

IMPLEMENTED (pending CI): cache one closed-input native environment projection for explicitly pinned fingerprint pagination (30-second non-sliding lifetime). Check workspace revision, DME, analyzer path and content hash, whole source fingerprint and inventory exclusions; repeat both content scans. Hits bypass native parsing and leave the resident graph untouched. Unpinned observations, reference capture, validation and restore remain fresh. Added cross-process miss, pinned hit, resident graph preservation and same-size preserved-timestamp source change regression checks. Reference v4 revision bdac540 passed Windows/Linux/BlueMoon; native UTF-8 revision ed6602a still running. No measured latency gain yet.

## Verified fresh Object Tree retention

IMPLEMENTED (pending CI): explicit retainWorker on semantic fingerprint forces a fresh parse and adopts that exact worker under the workspace gate after both hash scans, closed-input checks and revision verification. Pinned observation reuse remains read-only and does not adopt a worker. Shared adoption routine also serves verified reference restore. Regression covers one resident worker across fingerprint/semantic query/pinned page, stale pin rejection. Fixed the failing 2b1e7a8 Windows/Linux snapshot regression: watcher revision arrived before snapshot parse, so wait for edit settling before the initial observation and settle the test's preserved-timestamp edit before requesting the stale pin. All content and revision guards remain intact. ed6602a passed Windows/Linux/BlueMoon including native IPC tests; 2b1e7a8 BlueMoon passed. No measured speedup yet.

## Automated observation equivalence and benchmark

IMPLEMENTED (pending CI): snapshotParseStarts separately counts fresh observation worker launches, including discarded workers. Paired fixture benchmark compares unpinned fresh observations with retained worker/pinned pagination; requires three vs one parse starts and equivalent fingerprints, pages and type output. Three alternating-order pairs on Windows/Linux, one pair on pinned BlueMoon with conservative coverage fallback allowed. Reports timings and process metrics as separate CI artifacts, no noisy latency thresholds. Previous 5effb0c passed Windows/Linux/BlueMoon including watcher-race fix and verified retention. Actual new timings not yet measured.

## Structured conditional interprocedural summaries

IMPLEMENTED (pending CI): extend query-local parameter dependency masks to acyclic if/else, implicit fallthrough arms, nested branches and early explicit returns. Merge only surviving pre-existing lexical bindings, attach predicate dependencies to conditional writes/returns and continuing paths after partial returns. Definite overwrites remove prior masks; transitive exact-global-call substitution unchanged. Shared per-procedure statement budget and block nesting bound. Reject missing return paths, loops, shadowing, recursion, dynamic dispatch and opaque constructs. Regression fixtures cover joins, definite overwrite, early-return guard, nested conditions, branch-local scope and caller propagation. This is conservative syntactic may-dependence, not a general CFG fixed point, alias analysis or purity proof. Previous 5effb0c fully verified; automated benchmark revision 159b54e still compiling on all three platforms. Tool count remains 118.

## Bounded while-loop dependency fixed points

IMPLEMENTED (pending CI): procedure summaries propagate parameter masks through zero-or-more while iterations. Monotone join of incoming and backedge bindings with conditional masks, scoped body locals and accumulated explicit returns. Maximum 32 iterations per loop, existing 64 statement visits per procedure (including reprocessing) and global expression budget. On limit exhaustion return unsupported; no loop termination, exact runtime trip count, recursion, break/continue/goto or other loop forms modeled. Regression covers multi-iteration dependency chains, guard dependencies, early returns, overwrite after loop, caller substitution and rejected jumps. Benchmark revision 159b54e Linux and BlueMoon equivalence passed (3 vs 1 parse starts); Linux median 172.495 vs 105.466 ms, BlueMoon one pair 22,822.785 vs 8,879.011 ms. Windows and conditional summary CI pending. Tool count remains 118.

## Recursive procedure summary fixed points

IMPLEMENTED (pending CI): exact global call discovery starts recursive backedges at bottom; bounded synchronous monotone rounds propagate masks and unsupported results through the reachable graph, including callers of recursive SCCs. SCC membership is reported using bounded mutual reachability (at most 64 discovered procedures), with deterministic component indices and recursion round counters. Maximum 32 rounds under shared expression budget; no provisional analyzed result is exposed on convergence failure. The solver is graph-wide, not an SCC-local worklist scheduler. Normal-return may-dependency masks do not prove existence of a normal return, termination, purity or runtime dispatch. Regression covers self-recursion, argument permutation, mutual recursion, caller substitution and unsupported operations inside recursive components. Conditional-summary CI still running; while fixed point CI queued at observation. Tool count remains 118.

## Structured loop transfers

IMPLEMENTED (pending CI): extend procedure summaries with distinct break/continue environments, propagate them across conditional branches and consume only at the nearest while/do-while loop. Continue contributes to the backedge, break to the exit; do-while has no zero-iteration exit. Jump merges conservatively taint surviving bindings with selection masks; definite overwrites outside the loop still kill prior masks. Nested loops and unreachable statements after a jump covered by fixtures. Existing expression, statement and iteration budgets remain. Other loop forms, labeled jumps, goto and switch remain unsupported. Conditional summary revision 94ee408 fully passed Windows/Linux/BlueMoon; recursive revision e2afb30 running. No tool count change.

## Ordered DM-syntax switch CFG and summary joins

IMPLEMENTED (pending CI): model DM-syntax switch as a selector input plus ordered non-fallthrough case/default branches in the statement CFG and procedure summaries. Switch is not a break/continue target in DM syntax; unlabeled jumps keep targeting the nearest enclosing loop. Selector and case-expression dependencies contribute conservative predicate masks, arms join only surviving pre-existing lexical bindings, and an absent default preserves unmatched fallthrough. Refine loop jump-exit tainting so selection masks apply only to bindings already depending on jump predicates, preserving definite overwrites after loops (summary_jump_overwrite regression). Reaching definitions, SSA, dominance, nested switches in loops and switches containing loops are covered by regression fixtures, including explicit unsupported statements; C-like switch syntax remains outside the pinned parser's DM-syntax AST. Other loop forms, labeled jumps, goto, try/catch and spawn remain unsupported. Navigation integration suite passes locally with rebuilt native workers. Tool count remains 118.

## Structured for loops and iterator bindings

IMPLEMENTED (pending CI): model structured for loops end to end. CFG exposes C-style init/test/increment nodes (loop-scoped init declarations and increment effects, continue through increment), infinite-loop headers and iterator loops with a single input node plus per-variable binding nodes, typed iterator declarations, untyped updates of existing bindings, and explicit next-item/exhausted edges. Reaching definitions and SSA now cover these headers and iterator bindings with lexical visibility; selected iterator variables are isolated like ordinary locals. Procedure summaries use the same bounded monotone loop fixed points for infinite loops (break-only exits), C-style loops (init once, test predicate, increment after fallthrough/continue, loop-scoped init locals) and list/key-value/range iterators (input evaluated once, zero-iteration/exhaustion exit, typed loop-scoped variables or untyped existing bindings, selector dependencies on input). Add compound assignments and standalone scalar increments/decrements as read-modify-write dependencies in summaries. Regression fixtures cover CFG topology/dominance, reaching definitions/SSA for C-style and iterator declarations, loop overwrite/join/early-return/continue/compound/range/key-value cases, and rejected unknown iterator input. Limitations remain syntactic may-dependencies; type refinements, labeled jumps/goto, try/catch, exceptions, spawn and runtime termination are not modeled. Navigation integration suite passes locally with rebuilt native worker. Tool count remains 118.

## Explicit throw and try/catch CFG and summary joins

IMPLEMENTED (pending CI): model explicit throw, try/catch and uncatchable CRASH end to end. CFG exposes try/catch entry nodes and catch parameter binding nodes (last path segment is the variable; type path is declaration-only), routes explicit throws to nearest enclosing catch, propagates rethrows from catch blocks to the next enclosing catch or EXIT, and routes CRASH directly to EXIT. Catch parameter bindings participate in lexical visibility, reaching definitions and SSA, isolating shadowed bindings and restoring outer visibility outside catch; catch clauses are entered only by explicit throws in the modeled graph. Procedure summaries model catch parameters as catch-scoped bindings bound to thrown-expression masks, restore shadowed outer bindings on catch exits and rethrows, propagate rethrows outward, join normal try/catch fallthroughs while preserving jump/control effects, allow catch returns and enclosing-loop break/continue, and treat CRASH as uncatchable. Multiple and malformed catch parameters are rejected explicitly. Implicit runtime exceptions from expressions/calls and cross-procedure thrown-value propagation remain outside coverage. Regression fixtures cover CFG/dominance/reaching-definitions/SSA for try/catch, shadowing, rethrows, crash and unsupported multiple parameters, plus summary cases for throw/join/shadow/rethrow/crash/no-throw/loop/unsupported. Navigation integration suite passes locally with rebuilt native worker. Tool count remains 118.
