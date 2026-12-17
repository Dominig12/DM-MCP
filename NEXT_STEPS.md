# DM-MCP — local agent handoff

Updated 2026-12-17. Last fully verified code baseline: [2f45d0da70a088beb032a3963cf9f306c84a625c](https://github.com/Dominig12/DM-MCP/commit/2f45d0da70a088beb032a3963cf9f306c84a625c), release [v0.1.169](https://github.com/Dominig12/DM-MCP/releases/tag/v0.1.169).

- [Core CI](https://github.com/Dominig12/DM-MCP/actions/runs/50026096358): Windows/Linux build, native IPC regression, six integration suites, observation equivalence, packaging and release all passed.
- [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/50026096113): pinned checkout 5114c946b581d1d3e13f455f44e52dd680d65fc8, BYOND 516.1689, semantic/navigation/observation tests, native compile (0 errors, 0 warnings), real DreamDaemon lifecycle passed.
- 118 tools across 8 groups. Verify current HEAD/CI before acting; this is a dated baseline, not a claim about later commits.
- Latest implemented CFG and summaries: DM switch, structured for loops, iterator bindings, explicit throw/try/catch/rethrow and uncatchable CRASH; conservative same-block forward/backward goto resolution and P0-1 graph revision/SymbolId unification are CI-verified at abeced3/938544a. See docs/semantic-identity-audit.md. Reaching definitions/SSA/dominance regression coverage follows the same CFG. No implicit/cross-procedure exception propagation yet.
- Verified P0-2 batch `da74dc2` adds annotation-branch timing diagnostics and `tests/benchmark_annotation_branch.py`; fixture three-run equivalence and pinned BlueMoon document/source-origin equivalence plus unchanged-revision reference capture/restore were measured locally. CI passed.
- Verified P0-3 batch `6486a38` is CI-verified (including v0.1.163 release and pinned BlueMoon): fail-closed source-origin coverage (incomplete/limited scans or annotation diagnostics cannot authorize a receipt, distinct physical argument-overlap failure, malformed response rejection), canonical/link path revalidation before each replacement, structured corrupt-journal responses without deletion/repair, and plan consumption after a prepared journal. The preceding `b139c15` batch remains CI-verified for bracket-containing macro argument slot parity with pinned SpacemanDMM.
- Verified P0-3 batch `89f56da` (CI and v0.1.165 release): operator-only persistent-journal crash fault injection kills the single-file host immediately after the first completed replacement and separately during rollback after the first restored file. Navigation regression checks nonzero process death, exact on-disk mixed state, restart discovery of the persisted receipt, rollback/retry of remaining files and exact original byte restoration. It does not claim power-loss durability or atomic multi-file replacement.
- Verified P0-4 batch `5b00402` (CI and v0.1.167 release): read-only Graph/resource worker transport failure, EOF, malformed/oversized frame or missing result discards the worker and retries once with a fresh worker; retry exhaustion returns structured JSON with current revision and `workerRecoveryAttempted=true`, and the next request starts another worker. Tests externally kill real idle worker PIDs and use operator-only query fault injection for transparent retry, exhaustion and later recovery on both worker types.
- Verified P0-4 batch `2f45d0d` (CI and v0.1.169 release): bounded host timeouts on semantic and resource queries discard the worker without retry and return structured `timedOut`/`workerTimedOut` JSON with the current revision; tests hang the selected query in the host, assert worker disposal and unchanged starts, then verify fresh-worker recovery and a different semantic PID.
- Reference cache v4 and source snapshot schema 2; no legacy migration requirement. Retained-worker/pinned observation avoids two of three parses; genuine incremental Object Tree parsing remains unimplemented.

## Active backlog — implement in coherent batches

Status legend: OPEN = not accepted, PARTIAL = existing implementation with gaps, VERIFIED = scope verified at named revision. Do not mark a whole category complete because one fixture passes.

| ID | Status | Priority | Work and acceptance |
| --- | --- | --- | --- |
| A1 | PARTIAL | P1 | Enclosing label blocks, nearest-name labeled break, and labeled continue for a label containing exactly one direct loop are implemented with CFG/dominance/RD/SSA regressions. Unique same-block forward/backward goto now resolves only without a direct declaration between jump and label, with matching exception regions and no opaque spawn; all other shapes retain explicit unknown edges and structured reasons. Remaining: nonenclosing transfers, other labeled continue shapes, source-scope and try/spawn boundary modeling, declaration-crossing semantics and a CFG-based summary solver. Structured summaries still reject labels/goto. See latest DEVELOPMENT_PROGRESS evidence. |
| A2 | OPEN | P1 | Model spawn only with verified DM semantics. Distinguish parent continuation and asynchronous child effects, capture/scope, delay expression, returns and jumps. Never model spawned writes as guaranteed synchronous effects. Test independent/conditional paths and unsupported cases. |
| A3 | PARTIAL | P1 | Extend procedure summaries for exact statically resolved calls with normal/exceptional exit channels and thrown-value dependency masks; propagate to nearest catch, preserve CRASH/non-return distinctions and recursive convergence. Unknown/dynamic calls and implicit runtime exceptions must remain explicit conservative unknowns. Add cross-proc, rethrow, recursion, budget tests. |
| A4 | OPEN | P1 | Introduce bounded type refinement and effect summaries in stages (local typed guards, direct field/global writes, alias/unknown barriers). Do not advertise purity or complete alias analysis. Test shadowing, branches, virtual dispatch, unknown calls, recursion and conservative joins. |
| P0-1 | PARTIAL | P0 | Audit documented in docs/semantic-identity-audit.md. Every successful Graph response now carries the host revision; remaining state-dependent Graph wrappers accept expectedRevision; canonical v1 SymbolIds are emitted across navigation, type/proc/var context, document symbols, macro history/uses, resources, call/flow graph, CFG/SSA procedure objects and runtime procedure resolution/coverage candidates. Builtin/ambiguous/unsupported identities remain explicit null. Regression tests cover stale revisions/IDs, expectedSymbolId rejection, pagination, cross-tool identity agreement and ambiguity. Remaining gaps are documented: diagnostics are location-only, data-flow labels are syntactic, references/macros/resources remain bounded/partial, and identity checks are not a rename safety proof. |
| P0-2 | PARTIAL | P0 | Fixture cold/warm/edit/selective measurements are revalidated locally after 938544a; pinned BlueMoon annotation timing (two warm samples), fresh-vs-warm document/source-origin equivalence and unchanged-revision reference capture/restore passed locally. docs/incremental-object-tree-design.md records pinned upstream constraints and experiments A/B/C. Remaining: edit-time BlueMoon selective benchmark on an isolated copy and the upstream/internal edit-transaction spike required for genuine incremental Object Tree parsing; do not label annotation branching or shard restore as tree updates. |
| P0-3 | PARTIAL | P0 | Audit refactoring write tiers and recovery: rename/signature/type move, declaration correspondence, macro/argument origin, shadowing, dynamic calls, non-edited inputs, interrupted transaction, concurrency, stale receipts, CRLF/LF. Bracket-containing macro invocations now use pinned-preprocessor parenthesis-only slot splitting and map physical argument candidates to historical parameters; quoted/continued/comment/other unsupported invocation syntax remains review-only. Source-origin guards now fail closed on incomplete scans/annotation diagnostics and malformed responses; corrupt persistent journals return structured errors without mutation; transaction paths are revalidated as unlinked canonical paths before each move. Operator-only fault injection now verifies real process death after the first forward replacement and during rollback with restart discovery, mixed-state detection and exact retry restoration. Remaining: genuine expansion provenance, nested/redefined macro mapping, broader semantic declaration correspondence, power-loss/directory durability and remaining recovery edge cases. Add supported subsets only with exact source evidence and before/after semantic tests. |
| P0-4 | PARTIAL | P0 | Harden cancellation, concurrent edits, bounded storage/IPC, corruption handling and process cleanup; test real failures and avoid relaxing safety gates. Graph and resource read-only workers now discard transport/EOF/malformed-frame/missing-result failures and retry once with a fresh worker; a second failure returns structured error JSON with current revision and `workerRecoveryAttempted`, and the next request starts another worker. Tests kill real idle worker PIDs and use operator-only query fault injection for transparent retry, retry exhaustion and subsequent recovery on both worker kinds. Bounded host query timeouts now discard the worker without retry and return structured `timedOut`/`workerTimedOut` JSON with the current revision; tests exercise semantic and resource timeout disposal and subsequent fresh-worker recovery, while caller cancellation still propagates. Remaining: true independently wedged native-process scenarios, broader corrupted-frame/partial-write tests, client-delivered MCP cancellation/concurrent shutdown and OS resource ceilings. |
| B1 | PARTIAL | P1 | Improve build/runtime artifact provenance (including project-native adapters), source/SymbolId correlation for incidents/DAP/profile and configured test workflows. Keep observed pre-launch evidence separate from proof of loaded bytes. |
| B2 | PARTIAL | P1 | Expand resource intelligence: DMM/TGM differences, DMF and resource semantic links; add independent fixtures and explicit unknown coverage. |
| B3 | PARTIAL | P1 | Agent UX: compact high-level workflows for inspect/impact/validate/refactor/runtime, consistent paging/errors/tool groups, real local MCP client smoke and token/call-count measurements. Prefer useful existing tools over tool proliferation. |
| RC | OPEN | P1 | Review all ROADMAP acceptance criteria, document limitations and version/resource contracts, verify both platforms and pinned BlueMoon, test install/update and actual client workflows. No 1.0 tag until operator approval. |

**Next batch:** continue P0-4 reliability hardening (true wedged native-process scenarios, corrupted-frame/partial-write and client cancellation/concurrent shutdown tests) or P0-3 remaining recovery conflict edges and nested macro provenance limits. A genuine incremental Object Tree remains a separate upstream edit-transaction spike; annotation-branch metrics and reference shard restoration must stay labeled as derived reuse. Do not broaden goto to declaration-crossing, nonenclosing, exception-region or spawn-domain transfers without verified semantics and dedicated fixtures. Keep structured summaries rejecting labels/goto. Use existing tools unless a separate API is justified. Stop only at an actual blocker or completed tested batch; report next work.

## Local validation (PowerShell 7, Windows x64)

Run from repository root with .NET 10, Python 3.12 and the Rust toolchain required by scripts/build-tree.ps1. See CI for exact current commands; Linux uses linux-x64 and dm-mcp instead of dm-mcp.exe.

```powershell
git status --short --branch
git fetch origin
git log -5 --oneline origin/main
git rev-list --left-right --count origin/main...origin/dev
# If clean and dev is only behind, fast-forward dev to origin/main.
# Do not overwrite divergent or uncommitted changes.

dotnet build src/DM.Mcp/DM.Mcp.csproj -c Release
dotnet run --project tests/NativeJsonFrames.Tests/NativeJsonFrames.Tests.csproj -c Release
dotnet publish src/DM.Mcp/DM.Mcp.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/app
./scripts/install-deps.ps1 -Destination (Join-Path $PWD 'dist/tools')
./scripts/build-tree.ps1 -Destination (Join-Path $PWD 'dist/app/tools')
$exe = Join-Path $PWD 'dist/app/dm-mcp.exe'
foreach ($suite in @('smoke','runtime','debug','tool_groups','snapshots','navigation')) {
    python "tests/$suite.py" $exe
    if ($LASTEXITCODE -ne 0) { throw "$suite failed" }
}
python tests/benchmark_observations.py $exe --runs 3 --output dist/observation-benchmark.json
if ($LASTEXITCODE -ne 0) { throw 'Observation equivalence failed' }
```

Check exit codes after each individual build/install command before continuing. For targeted iteration rerun navigation after rebuilding changed Rust worker and host as applicable. Never use a stale binary. Run the entire suite before integrating a batch.

BlueMoon: use a clean checkout pinned by .github/workflows/bluemoon.yml, not the user's working station checkout. Run tests/bluemoon.py with --semantic-only and --native-navigation, benchmark_observations.py with --root and --dme tgstation.dme, and --compile-only plus tests/runtime.py --real only when the required BYOND version is available. Do not claim real BYOND tests if only mocks ran. Compare results with clean runs and record artifacts.

## End-of-batch report

Record implemented scope, source files, exact revision, actual local tests and exit results, CI links/status by SHA (or pending/not run), measured performance if relevant, limitations, and next backlog IDs. Update DEVELOPMENT_PROGRESS.md and NEXT_STEPS.md. Keep README accurate and don't duplicate stale status claims. No code change should be justified solely by the number of tools or a subjective completion percentage.
