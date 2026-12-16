# DM-MCP roadmap

The host runs on .NET 10. The primary semantic backend embeds pinned SpacemanDMM in a separate Rust worker. LSP remains available for comparison and DAP. DreamMaker and DreamDaemon are authoritative for compile and runtime behavior. The core stays independent of specific DM games.

| Priority | Milestone | Acceptance criteria |
| --- | --- | --- |
| P0 | Baseline | Build and run all six MCP integration suites on Windows and Linux. Record the CI revision and distinguish fixture results from BlueMoon results. |
| P0 | Semantic dependency index | Persist bounded directional evidence for active include and macro dependencies, inheritance, member ownership and overrides, and observed symbol and call resolution. Test changed providers across files, negative dependencies, incomplete coverage and old bundles. |
| P0 | Fingerprints and invalidation | Version source, preprocessor, declaration, implementation, inheritance and resolution fingerprints. Compare pre-edit and post-edit dependency evidence. Require a conservative rebuild when affected files and symbols cannot be proven. Compare selective results with clean runs for the edit matrix in [BENCHMARKS.md](BENCHMARKS.md). |
| P0 | Persistent restoration | Restore at least one derived index without rebuilding its rows. Check provenance, schema, bounds, coordinates, dependency equivalence and revision before atomic installation. Exercise corruption, concurrency, storage quotas, cancellation and source changes. Keep the fresh rebuild as a fallback. |
| P0 | Incremental index performance | Record cold/warm startup, repeated queries and targeted edits on small fixtures and a pinned BlueMoon checkout. Report phase times, RSS, cache bytes, hits, rebuilt/retained shards and worker restarts. Demonstrate equivalent output and measurable saved work before enabling automatic reuse. |
| P0 | Semantic core | Use the same versioned symbol IDs and revision semantics across navigation, graphs, diagnostics and refactoring. Test exact, candidate and unknown coverage for project references, pagination, shadowing and macros. |
| P0 | Refactoring | Return reviewable symbol-aware edits with old text, file SHA-256, range, replacement, confidence and reason. Cover rename, conflicts and impact before signature changes or type moves. Verify preconditions before any separately authorized application. |
| P0 | Build and test | Provide a bounded validation report over changed paths, dependencies, diagnostics, optional DreamMaker compilation and configured runtime tests. Exercise timeouts, permission gates and revision drift. Put project-specific behavior behind adapters. |
| P1 | Static analysis | Model unsupported control flow explicitly, then extend CFG, SSA and interprocedural summaries with bounded fixed points. Test switch, exceptions, jumps, recursion, type refinement and conservative side effects against fixtures. |
| P1 | Runtime intelligence | Tie build artifacts, runtime incidents, DAP frames and profile samples to source revisions and symbol IDs. Demonstrate lifecycle ownership and distinguish observed runtime evidence from static candidates. |
| P1 | Resources | Join DMM/TGM, DMI, DMF and DME to semantic identity. Check overrides, resource use and icon states, map differences and rename impact with explicit uncertainty. |
| P1 | Agent experience and 1.0 | Verify bounded pages, structured failures, tool-group behavior, high-level workflows and accurate documentation. Require passing Windows/Linux and pinned BlueMoon integration runs, along with documented resource limits and limitations. |

[Development progress](DEVELOPMENT_PROGRESS.md) records verification by stage.

## Pre-1.0 compatibility policy

No backward compatibility for development MCP contracts, native worker protocols, snapshots, cache bundles or recovery journal schemas. Use current host and worker together; reject obsolete formats rather than maintaining migrations. Coverage-limited analysis and conservative recovery checks remain mandatory. Stabilize public contracts for 1.0.0.

## Current delivery checkpoint (2026-12-16)

Verified code baseline: `938544a` / [v0.1.158](https://github.com/Dominig12/DM-MCP/releases/tag/v0.1.158). Both [core CI](https://github.com/Dominig12/DM-MCP/actions/runs/49889719564) and [BlueMoon](https://github.com/Dominig12/DM-MCP/actions/runs/49889719606) passed. 118 tools, eight groups, six MCP integration suites plus native IPC regression.

Baseline is verified; dependency evidence, fingerprints, persistent restoration, semantic navigation, restricted reviewed refactoring, build/test and runtime tooling have working implementations but their broader acceptance criteria remain partially open. Static analysis covers structured loops, DM switch, recursion and explicit local exceptions. `abeced3` adds conservative unique same-block forward/backward goto resolution with declaration, exception-region and opaque-spawn guards across CFG/dominance/RD/SSA, while unsupported shapes retain explicit unknown edges and structured reasons. Verified `938544a` unifies host revision stamping and expectedRevision checks across Graph tools and emits canonical SymbolIds in context, document, preprocessor, resource, call/flow and runtime procedure evidence; see [the semantic identity audit](docs/semantic-identity-audit.md). Local P0-2 revalidation records fixture timings in BENCHMARKS and defines [incremental Object Tree feasibility and experiments](docs/incremental-object-tree-design.md) without conflating them with incremental parsing; pinned BlueMoon incremental measurements remain open. Goto beyond the modeled subset, nonenclosing labeled targets, other continue-label shapes, spawn, cross-procedure exceptions, type refinement and general side effects remain open; structured procedure summaries still reject labels and goto. Persistent reference reuse and retained-worker observation are not incremental Object Tree parsing. No 1.0 release readiness is asserted.

The ordered actionable backlog and local validation commands are in [NEXT_STEPS.md](NEXT_STEPS.md). Continue P0-2 annotation-branch measurement and pinned BlueMoon capture, then move to P0-3 refactoring/recovery or P0-4 reliability hardening; P0 identity, performance, refactoring and reliability work remain release gates. [AGENTS.md](AGENTS.md) defines repository-wide development rules.
