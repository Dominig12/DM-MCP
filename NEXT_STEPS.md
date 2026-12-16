# DM-MCP — local agent handoff

Updated 2026-12-16. Last fully verified code baseline: [72b4e9e2a544577599a8f0beaaa98c18f09d2b48](https://github.com/Dominig12/DM-MCP/commit/72b4e9e2a544577599a8f0beaaa98c18f09d2b48), release [v0.1.154](https://github.com/Dominig12/DM-MCP/releases/tag/v0.1.154).

- [Core CI #154](https://github.com/Dominig12/DM-MCP/actions/runs/49809081831): Windows/Linux build, native IPC regression, six integration suites, observation equivalence, packaging and release all passed.
- [BlueMoon #148](https://github.com/Dominig12/DM-MCP/actions/runs/49809081602): pinned checkout 5114c946b581d1d3e13f455f44e52dd680d65fc8, BYOND 516.1689, semantic/navigation/observation tests, native compile (0 errors, 0 warnings), real DreamDaemon lifecycle passed.
- Previous core #153 / BlueMoon #147 also passed. 118 tools across 8 groups. Verify current HEAD/CI before acting; this is a dated baseline, not a claim about later commits.
- Latest implemented CFG and summaries: DM switch, structured for loops, iterator bindings, explicit throw/try/catch/rethrow and uncatchable CRASH; reaching definitions/SSA/dominance regression coverage. No implicit/cross-procedure exception propagation yet.
- Reference cache v4 and source snapshot schema 2; no legacy migration requirement. Retained-worker/pinned observation avoids two of three parses; genuine incremental Object Tree parsing remains unimplemented.

## Active backlog — implement in coherent batches

Status legend: OPEN = not accepted, PARTIAL = existing implementation with gaps, VERIFIED = scope verified at named revision. Do not mark a whole category complete because one fixture passes.

| ID | Status | Priority | Work and acceptance |
| --- | --- | --- | --- |
| A1 | PARTIAL | P1 | Enclosing label blocks and nearest-name labeled break are implemented; labeled continue supports a label containing exactly one direct loop, with CFG/dominance/RD/SSA regressions. Iterator exhaustion now has a per-iteration header. See latest DEVELOPMENT_PROGRESS evidence. Remaining: lexical target inventory/resolution for forward/backward goto, nonenclosing transfers, other labeled continue shapes, source-scope and try/spawn boundaries, and a CFG-based summary solver. Unsupported jumps retain explicit unknown edges; structured summaries reject labels/goto. |
| A2 | OPEN | P1 | Model spawn only with verified DM semantics. Distinguish parent continuation and asynchronous child effects, capture/scope, delay expression, returns and jumps. Never model spawned writes as guaranteed synchronous effects. Test independent/conditional paths and unsupported cases. |
| A3 | PARTIAL | P1 | Extend procedure summaries for exact statically resolved calls with normal/exceptional exit channels and thrown-value dependency masks; propagate to nearest catch, preserve CRASH/non-return distinctions and recursive convergence. Unknown/dynamic calls and implicit runtime exceptions must remain explicit conservative unknowns. Add cross-proc, rethrow, recursion, budget tests. |
| A4 | OPEN | P1 | Introduce bounded type refinement and effect summaries in stages (local typed guards, direct field/global writes, alias/unknown barriers). Do not advertise purity or complete alias analysis. Test shadowing, branches, virtual dispatch, unknown calls, recursion and conservative joins. |
| P0-1 | PARTIAL | P0 | Audit SymbolId/revision semantics across navigation, call/flow graph, resources, diagnostics and refactoring; document gaps; unify supported identities and regression-test stale IDs, pagination and ambiguity. |
| P0-2 | PARTIAL | P0 | Benchmark cold/warm, edits and selective reuse on fixtures and pinned BlueMoon; preserve output equivalence. Investigate pinned upstream incremental parse feasibility and produce a concrete design/experiment; do not conflate reference shard reuse with incremental parsing. Automatic reuse needs measurable saved work and proven dependency equivalence. Fall back to clean parse on unknowns. |
| P0-3 | PARTIAL | P0 | Audit refactoring write tiers and recovery: rename/signature/type move, declaration correspondence, macro/argument origin, shadowing, dynamic calls, non-edited inputs, interrupted transaction, concurrency, stale receipts, CRLF/LF. Add supported subsets only with exact source evidence and before/after semantic tests. |
| P0-4 | PARTIAL | P0 | Harden cancellation, concurrent edits, bounded storage/IPC, corruption handling and process cleanup; test real failures and avoid relaxing safety gates. |
| B1 | PARTIAL | P1 | Improve build/runtime artifact provenance (including project-native adapters), source/SymbolId correlation for incidents/DAP/profile and configured test workflows. Keep observed pre-launch evidence separate from proof of loaded bytes. |
| B2 | PARTIAL | P1 | Expand resource intelligence: DMM/TGM differences, DMF and resource semantic links; add independent fixtures and explicit unknown coverage. |
| B3 | PARTIAL | P1 | Agent UX: compact high-level workflows for inspect/impact/validate/refactor/runtime, consistent paging/errors/tool groups, real local MCP client smoke and token/call-count measurements. Prefer useful existing tools over tool proliferation. |
| RC | OPEN | P1 | Review all ROADMAP acceptance criteria, document limitations and version/resource contracts, verify both platforms and pinned BlueMoon, test install/update and actual client workflows. No 1.0 tag until operator approval. |

**Next batch:** validate A1 target inventory in CI, then verify the smallest unique same-block forward/backward goto subset using the real BYOND fixtures before wiring edges. Do not cross declaration initialization or infer try/catch unwind, nonenclosing or spawn-domain transfers from review-only evidence. Current nodes preserve labelName and bounded gotoEvidence for review: lexical block/ordinal, same-name candidates, lexical relation, exception-region equality, same-block direct declaration count and opaque spawn presence. Goto still never infers a target edge. BYOND accepts some nonenclosing and repeated labels, so an unsupported enclosing-scope lookup is not a compiler-invalid verdict. Add positive/negative/boundary runtime fixtures alongside CFG, dominance, RD and SSA tests; do not feed arbitrary jumps through the structured summary walker. After the next A1 increment, return to P0-1 semantic identity/revision audit before growing A2/A3. Use existing tools unless a separate API is justified. Stop only at an actual blocker or completed tested batch; report next work.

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
