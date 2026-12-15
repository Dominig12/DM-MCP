# Development progress

## Baseline audit

Work started from clean `main` at `f3c6c21be388654ea255d9c6ab924ab8cc80e8b9`. The two workflows for that revision completed successfully. [Windows/Linux build, integration tests and release](https://github.com/Dominig12/DM-MCP/actions/runs/49644969220) · [BlueMoon compatibility](https://github.com/Dominig12/DM-MCP/actions/runs/49644969364)

The local Windows baseline built with .NET 10 and the repository’s Rust 1.95.0 pin. All six MCP integration suites passed against the packaged native worker and real SpacemanDMM tools. The pinned BlueMoon checkout at `5114c946b581d1d3e13f455f44e52dd680d65fc8` passed native navigation locally. The installed Windows BYOND version is 516.1688, and the pinned BlueMoon CI requires 516.1689.

The audit covered the native position, call, control-flow, preprocessor and Object Tree paths, the workspace and worker lifetime, source observations, reference storage, the 94 MCP tool declarations and both workflows. The original bundle validation rebuilt every selected shard. Its offline planner traced include and macro edges and conservatively flagged unknown dependencies. Native SymbolIds covered position and call tools to different degrees, and several CFG statement forms remained opaque. The first large-project capture reached the existing 8 MiB limit for the preprocessor edge payload. Native exports now intern paths while retaining the same ceiling.

## Delivery status

| Area | Status | Evidence and remaining work |
| --- | --- | --- |
| Baseline | CI_VERIFIED | Both baseline workflows succeeded. Six test suites also passed locally on Windows. |
| Dependency evidence and invalidation planner | LOCALLY_VERIFIED | Version 3 captures source and symbol edges with confidence and bounded coverage. The integration suite checks transitive witnesses, queries by file and SymbolId, and invalidation after edits. |
| Fingerprints | IN_PROGRESS | Version 3 separates whole-workspace, preprocessor/dependency, reference environment, evidence and per-shard resolution fingerprints. Fine-grained declaration and implementation fingerprints remain open. |
| Persistent reference restoration | LOCALLY_VERIFIED | The fixture and BlueMoon runs restored rows and read them back from the live cache. The fixture checks corrupt coordinates, stale inputs, incompatible schemas and conservative coverage. |
| Selective reuse after edits | IN_PROGRESS | Freshly confirmed equivalence can reuse reference shards after existing unobserved DMM bytes change. DM source changes still use a full rebuild because historical edges cannot establish resolution equivalence. |
| Incremental SpacemanDMM parsing | TODO | The pinned API exposes fresh Object Tree parsing and file-local annotation branching. The worker reuses derived rows with matching inputs. An incremental Object Tree would require a separate upstream design. |
| Benchmarks | LOCALLY_VERIFIED | Three paired fixture runs cover cold and warm starts, repeated requests and the DM edit matrix. BlueMoon covers native navigation and one persisted shard. [Results and reproduction steps](BENCHMARKS.md) |
| Semantic core, refactoring, build and test workflow | TODO | Existing tools cover parts of these areas. Unified symbol scopes, validated patch application and the high-level validation workflow remain open. |
| Advanced analysis, runtime, resources, agent workflows and 1.0 | TODO | Track coverage and acceptance criteria in [ROADMAP.md](ROADMAP.md). |

Dependency evidence lives in [the native collector](native/semantic_dependencies.rs) and [the host index](src/DM.Mcp/SemanticDependencyIndex.cs). [The cache store](src/DM.Mcp/ReferenceShardStore.cs) retains version 1 and 2 reading, version 2 planning, and the previous exact row-comparison workflow. The new restore mode is explicit because it relies on the operator-controlled cache and closed reference input coverage. [The integration tests](tests/snapshots.py) cover cross-process restore, historical evidence, changed providers, schema compatibility and corruption.

The new builds passed `snapshots`, `navigation`, `smoke`, `runtime`, `debug` and `tool_groups` on Windows 11 and Ubuntu 24.04 under WSL2. The hosts were built with .NET SDK 10.0.405 and the workers with Rust 1.95.0. An isolated Windows fixture compiled through `dm_compile` on BYOND 516.1688, emitted its startup marker under the managed DreamDaemon, and stopped by its session ID. BlueMoon’s source checkout stayed at the CI pin and was used for read-only native analysis.
