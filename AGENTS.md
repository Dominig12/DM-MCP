# Agent instructions — DM-MCP

Read [ROADMAP.md](ROADMAP.md), [DEVELOPMENT_PROGRESS.md](DEVELOPMENT_PROGRESS.md), [BENCHMARKS.md](BENCHMARKS.md), and [NEXT_STEPS.md](NEXT_STEPS.md) before changing code. Inspect the actual checkout and workflows; these files record historical evidence, not a substitute for current git/CI state.

## Architecture and invariants

- Universal local MCP toolkit for BYOND Dream Maker; SS13/BlueMoon are compatibility fixtures, not core domain dependencies.
- .NET 10 host owns MCP contracts, workspace/revisions, permission gates, process lifecycle, persistence and transactions. Native Rust worker embeds pinned SpacemanDMM and owns AST/Object Tree and semantic analysis. LSP is optional for comparison/navigation and required where documented for DAP.
- DreamMaker and DreamDaemon are authoritative for compile/runtime behavior. Do not equate static candidates, modeled CFG reachability, syntactic may-dependencies or smoke tests with runtime proof.
- Preserve exact/candidate/unknown distinctions, bounded pages/frames/analysis budgets, cancellation, revision checks, deterministic output, explicit incomplete coverage and conservative rebuild fallback. Never silently omit unsupported constructs or report incomplete analysis as complete.
- Refactoring writes require explicit authorization, reviewed hashes, current semantic receipts and applicable recovery journal. Preserve exact bytes (including CRLF/LF), source origin checks and rollback conflict guards. No arbitrary writes through refactoring APIs.
- Before 1.0.0 no backward compatibility for development MCP APIs, worker protocols or persisted schemas is required. Prefer a single coherent contract and reject obsolete formats. Preserve safety and recovery guarantees; resolve outstanding journals before upgrades.
- No game-specific mechanics in the core. Put project-specific build/test behavior behind adapters. Follow [reuse-first architecture](docs/reuse-first-architecture.md): reuse pinned DreamChecker facts, retire duplicated speculative analysis; prioritize measured agent context/call/latency savings. No parallel legacy summary engine or retired SSA/reaching-definitions implementation. Prefer compact definition/call context and upstream evidence over speculative compiler-level features. Adopt generic libraries only when they replace actual maintained code or provide measured benefit; preserve all safety gates.

Repository intelligence is a first-class priority: wide search/count, compact batch reads, general file inventory, semantic type projections and read-only Git. Reuse standard libraries and explicit typed operations, not a general shell or game-specific queries. See [docs/repository-intelligence.md](docs/repository-intelligence.md).

## Development workflow

1. Inspect git status, branches, latest commits and CI; preserve local/user changes. The integration branch is main, not master. Work in dev; fast-forward from main when dev is behind, never force-push or overwrite divergent/uncommitted work. If divergent, inspect and reconcile safely.
2. Implement coherent batches with positive, negative and boundary regression fixtures. Inspect existing tests and pinned upstream syntax/semantics before choosing implementation. Do not weaken assertions to make CI pass.
3. Build and test locally, using the exact workflow commands in .github/workflows/ci.yml. Rebuild the native worker whenever Rust changes; do not test a stale packaged worker. Run NativeJsonFrames regression and all six MCP integration suites before integration when prerequisites permit. Verify BlueMoon separately if available.
4. Update README tool semantics/limitations, DEVELOPMENT_PROGRESS.md evidence, NEXT_STEPS.md task status and ROADMAP.md when acceptance criteria change. Record benchmarks only when measured; distinguish local, CI verified, pending and blocked.
5. Commit logical changes in dev. Integrate tested batches into main via normal fast-forward/merge (no separate disposable branches; no history rewriting). Push only when authorized by the operator. If authorized and remote access is available, check both workflows for the exact integrated SHA; fix failures in dev and integrate again. Documentation-only changes do not trigger the path-filtered BlueMoon workflow automatically.
6. Continue independently through the ordered backlog until a meaningful batch is complete or blocked. Report actual SHA, tests and failures, unsupported behavior, and next tasks. Never claim unrun tests or successful release publication.

See NEXT_STEPS.md for the active implementation queue and exact local validation commands.
