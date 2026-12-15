# DM-MCP

Local Dream Maker developer toolkit for BYOND / SS13. C# (.NET 10), official MCP SDK, SpacemanDMM over stdio LSP. No remote service or telemetry. The MCP client starts the executable locally.

## Install / update

Windows x64 and Linux x64, PowerShell 7. Releases are self-contained; .NET and Rust SDKs are not required. BYOND is installed separately if you want to compile.

From a PowerShell 7 prompt (review the downloaded script before executing):

```powershell
$dir = Join-Path $HOME 'DM-MCP'
New-Item -ItemType Directory -Force $dir | Out-Null
Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/Dominig12/DM-MCP/main/scripts/update.ps1' -OutFile (Join-Path $dir 'update.ps1')
& (Join-Path $dir 'update.ps1')
```

Later, close the MCP client and execute:

```powershell
& (Join-Path $HOME 'DM-MCP/update.ps1')
```

The updater downloads the latest successful release and verifies its SHA-256 checksum. It stages the new executable, saves the previous app directory, and preserves the external tools and project configuration. If needed, with the MCP client closed, move app aside and rename app.previous to app. Checksums provide integrity, not a separate cryptographic signature. SpacemanDMM binaries are retrieved separately from the upstream project (pinned suite-1.12); see its GPL-3.0-or-later license. Use -SkipDependencies if you already manage those binaries. For a manual native-only/headless dependency install, run install-deps.ps1 -SkipLangserver; native semantic navigation and rename do not require it. The optional LSP comparison backend and DAP debug adapter still require dm-langserver. The updater continues installing the complete dependency set by default.

## Codex

Add to ~/.codex/config.toml (replace paths):

```toml
[mcp_servers.dm]
command = 'C:\Users\you\DM-MCP\app\dm-mcp.exe'
startup_timeout_sec = 120
tool_timeout_sec = 1800

[mcp_servers.dm.env]
DM_MCP_ROOT = 'C:\Projects\BlueMoon-Station'
# DM_MCP_DME = 'tgstation.dme'
# DM_MCP_DREAMMAKER = 'C:\Program Files (x86)\BYOND\bin\dm.exe'
# DM_MCP_ALLOW_BUILD = '1'
```

For Linux use /home/you/DM-MCP/app/dm-mcp. Any MCP client supporting local stdio can use the same executable and environment. The default workspace is the process working directory. One server per project/worktree is recommended.

If several .dme files exist, configure SpacemanDMM.toml's environment option for LSP and DM_MCP_DME for DreamChecker / compiler; keep them consistent. Optional explicit executable paths: DM_MCP_LANGSERVER, DM_MCP_DREAMCHECKER, DM_MCP_DREAMMAKER. Otherwise tools are found in the install tools folder or PATH.

## Tools

| Name | Function |
| --- | --- |
| dm_workspace_info | workspace / paths / build permission |
| dm_get_project_config | effective explicit startup configuration |
| dm_get_performance | OS process memory/CPU time and elapsed operation aggregates |
| dm_index_status | worker status and source/index revisions |
| dm_refresh_index | invalidate and rebuild lazily on next query |
| dm_list_project_files | bounded project file inventory and optional active include membership |
| dm_get_index_changes | bounded revision-based filesystem event journal |
| dm_get_semantic_fingerprint | fresh analyzer/source/dependency fingerprints and observed input coverage |
| dm_snapshot_info | inspect saved source baseline |
| dm_snapshot_capture | save SHA-256 source and active dependency baseline |
| dm_snapshot_compare | compare source content to saved baseline offline |
| dm_get_index_change_impact | historical pre-edit include/macro impact without rebuilding |
| dm_get_file_dependencies | transitive active include graph and reverse dependents |
| dm_search_symbols | semantic symbol search, paginated |
| dm_preprocessor_info | active environment macro and include counts |
| dm_find_macros | search macro names and use counts |
| dm_get_macro | historical macro definitions and substitutions |
| dm_find_macro_uses | active macro use locations and actual definition links |
| dm_get_includes | resolved active include directives, incoming/outgoing |
| dm_get_type | object tree: independently paginated members and lexical children |
| dm_get_var_context | declaration and inherited/overridden initial values |
| dm_list_variables | effective variables and const/name filters |
| dm_evaluate_constant | context-free DM constant folding, without execution |
| dm_get_type_context | actual inheritance and effective member ownership (paginated) |
| dm_get_proc_context | effective signature, body locations and parent override chain |
| dm_get_dispatch_targets | possible effective definitions for a declared receiver type |
| dm_get_virtual_callers | additional potential calls through ancestor receivers |
| dm_get_callees | outgoing AST call sites, explicit resolution confidence |
| dm_get_callers | incoming AST call sites to a definition, optional unresolved name matches |
| dm_get_call_graph | bounded outgoing call graph with cycle handling |
| dm_get_data_flow | bounded procedure-local AST expression dependencies (syntactic, not CFG analysis) |
| dm_get_interprocedural_flow | bounded one-hop call argument and direct return dependency inventory |
| dm_get_procedure_summary | bounded transitive parameter-to-return dependency summaries |
| dm_get_control_flow | bounded statement CFG, typed outgoing edges and structural reachability |
| dm_get_dominators | immediate dominators, dominator tree and dominance frontiers over modeled CFG |
| dm_get_ssa | pruned statement-level SSA for one validated lexical binding |
| dm_get_reaching_definitions | bounded may-reaching definitions and use-def/def-use links for one lexical binding |
| dm_get_change_impact | bounded reverse graph of potential transitive dependents |
| dm_find_subtypes | semantic descendants respecting parent_type |
| dm_find_overrides | descendant procedure definitions |
| dm_document_symbols | symbols in a DM file |
| dm_get_definition | source position to definition |
| dm_prepare_rename | read-only rename candidates, source token checks and collision hints |
| dm_find_references | statically resolvable references |
| dm_find_symbol_references | revision-checked native symbol handle reference lookup |
| dm_find_implementations | implementation navigation |
| dm_hover | type and documentation at a position |
| dm_read_source | bounded source lines |
| dm_get_map_info | map dimensions and placed type inventory |
| dm_find_map_objects | locate placements by exact or lexical type path |
| dm_get_tile | tile prefabs and local variable overrides |
| dm_get_icon_states | DMI state, direction, frame and timing metadata |
| dm_find_resource_references | static resource literals and folded initializers |
| dm_validate_map_types | validate paginated map type inventory against active DME |
| dm_validate_resource_paths | probe static resource paths in workspace/DME roots |
| dm_validate_icon_state | exact DMI state match, duplicates and layout validity |
| dm_get_diagnostics | structured parser / DreamChecker diagnostics, cached per revision |
| dm_check_errors | DreamChecker diagnostics / parse-only |
| dm_debug_info | inspect local attach-only DAP configuration |
| dm_debug_open | initialize owned DAP adapter |
| dm_debug_attach | attach to configured local debug hook |
| dm_debug_status | adapter and execution state, stop epoch |
| dm_debug_events | bounded event summaries with cursor |
| dm_debug_set_breakpoints | replace source line breakpoints |
| dm_debug_configure | runtime exception filter and configurationDone |
| dm_debug_threads | debugger thread list |
| dm_debug_stack | stack frames at stopped epoch |
| dm_debug_scopes | stack frame scopes |
| dm_debug_variables | inspect variables at stopped epoch |
| dm_debug_control | pause, continue and step |
| dm_debug_close | detach and close owned adapter |
| dm_list_procedures | inventory source procedure groups by lexical owner scope |
| dm_profile_coverage | observed procedure groups compared to cumulative profile |
| dm_profile_read | import cumulative BYOND procedure profiles and rank hotspots |
| dm_profile_compare | compare snapshots with optional duration normalization |
| dm_runtime_incidents | retained runtime error groups and heuristic stack candidates |
| dm_runtime_analyze | incident context with semantic procedure candidates |
| dm_resolve_runtime_procedures | absolute runtime procedure path lookup in current DME |
| dm_debug_exception_info | DAP exception info at current stopped epoch |
| dm_runtime_info | inspect DreamDaemon launch configuration |
| dm_runtime_start | launch one explicitly authorized managed runtime |
| dm_runtime_status | managed process status and CPU/memory |
| dm_runtime_stop | force-stop managed process tree |
| dm_runtime_restart | restart last managed plan with a new session |
| dm_runtime_logs | bounded stdout/stderr with sequence cursor |
| dm_runtime_errors | best-effort runtime error headers |
| dm_build_info | inspect detected build backend, profiles and pinned versions without execution |
| dm_compile | project-native or direct BYOND compilation, explicitly enabled |

Source positions are one-based, columns count UTF-16 code units. LSP responses use standard zero-based coordinates and file URIs. Symbol search supports /type, proc/name, var/name and #macro queries. Results may be truncated; use offset and limit for arrays. The type object reports direct members, not a fully flattened inheritance graph. dm_get_type retains name, children, vars and procs, with pages.children/vars/procs containing total, offset, returned, nextOffset and oversizedItem. Pass childrenOffset, varsOffset or procsOffset and expectedRevision from the first response to advance each collection. Each collection is bounded independently; no raw preview is returned for large type objects. dm_get_proc_context reports the effective procedure and each parent_proc target (including previous definitions on the same type), parameter names and types, default-value presence and source body ranges. Parent target does not prove a call occurs in the body. The call tools walk parsed AST bodies and parameter expressions, distinguish exact parent/global/self calls from static candidates (unqualified/src/constructor) and unresolved member/dynamic/external calls. Declared local/parameter types, inherited fields, checked field chains, explicit new expressions and declared procedure return type paths are used for static receiver candidates. Untyped locals shadow fields; block and loop scopes are tracked. Colon calls remain unresolved, as do unknown/list-index receivers and arbitrary dynamic calls. No flow-sensitive assignment inference, runtime observation, implicit operator calls or callback discovery yet. Each call site can include receiverType; incoming sites preserve the same metadata. For global procs use path `/`; definitionIndex optionally selects an earlier same-type definition. Incoming calls use a lazy reverse index of the parsed tree, shared with dm_get_change_impact. It is built once per native worker and discarded on invalidation. The index has explicit capacities (2 million call sites / 500,000 procedure definitions); exceeding either fails the query rather than publishing an incomplete index. Caller results group resolved sites first, then optional unresolved name matches. Index counters show builds, hits, procedure and call-site counts, exact/static/unresolved site counts, typed-member-site counts, distinct receiver types and build elapsed milliseconds. Change impact performs bounded reverse BFS, returns one shortest witness per affected definition, optionally excludes static candidates, and counts unresolved same-name sites without following them. No impact result guarantees runtime behavior or code coverage. The graph follows resolved targets to depth 1–5 with at most 50 nodes and 200 call sites; limits do not imply full program coverage.

## SS13 / BlueMoon builds

When the workspace contains tgstation.dme, dependencies.sh and the standard tools/build entry points, dm_compile defaults to the project-native low-memory DM build. For other projects it invokes DreamMaker directly. dm_build_info returns the exact allowlisted invocation and literal dependency versions (no shell evaluation).

Profiles: auto, direct, dm, low-memory, full, tgui, test-hermetic, test-full-map. The last two build test artifacts only; they do not start a world. The native pipeline may download dependencies or generate files as documented by the project. DM_MCP_ALLOW_BUILD=1 authorizes running trusted local project code; it is disabled by default. DM_MCP_DREAMMAKER only applies to direct mode; project builds use the project's compiler discovery. The MCP client timeout should exceed the selected compilation timeout (up to 1800 seconds). For workspaces with additional generated DME files, set DM_MCP_DME=tgstation.dme explicitly. Compilation returns the exit code, elapsed time, and bounded stdout/stderr with both start and end preserved.

An independent BlueMoon compatibility workflow checks out a pinned revision, restores an exact-version BYOND cache, attempts official downloads and falls back to the community mirror at https://byond-builds.dm-lang.org/ using the exact pinned Linux archive. The installer adapter modifies only a temporary copy of the pinned upstream script; a minimal native compile checks the reported compiler version and generated DMB before the station build. Semantic tools still run on Linux if installation fails. The mirror is unofficial; no upstream cryptographic digest is currently pinned. Native compilation runs only if the pinned compiler is installed. A blocked installation is explicitly reported as a failed compatibility check, not as a successful build. It does not publish releases or modify BlueMoon. Normal releases still depend on the cross-platform core CI.

## Preprocessor navigation

The native parser captures SpacemanDMM preprocessor annotations and definition history during the same DME parse. The index includes resolved active include directives (DM/DMM/DMF/DMS), active macro-use sites linked to their actual definition locations, and historical definitions including undef/redefine. Inactive branches and nested macro expansions are not indexed; a resolved include is not proof of successful compilation. Macro replacement text is bounded to 8,000 characters and marked when truncated. Include and macro-use file filters compare normalized paths; all tools are read-only and use the selected environment. The index is discarded with the native worker on source invalidation. Coordinates are one-based as in the other native tools.

## Structured diagnostics

`dm_get_diagnostics` reads the parser snapshot or runs DreamChecker once on the same parsed AST (`mode: check`). It returns severity, optional diagnostic code, source stage, one-based location, message, related notes, total counts, and paginated matches. Filter by exact severity, code or normalized file path. Pass `expectedRevision` for consistent subsequent pages. Fatal parses keep diagnostics available while semantic queries are rejected; full checking is skipped after a fatal parse. The checker timeout can be set up to 1800 seconds; the MCP client timeout should exceed it. The standalone `dm_check_errors` retains raw CLI output. `dm_compile` additionally exposes best-effort structured matches from the bounded DreamMaker output, never a complete diagnostic guarantee. No runtime execution is needed for static diagnostics.

## Initial values and constants

`dm_get_var_context` returns the declaration owner/type/flags, nearest initializer and paginated inheritance history, using already evaluated values in SpacemanDMM. `dm_list_variables` lists effective variables, including inherited fields; `/` addresses global variables explicitly. Initial values may be unavailable for runtime/non-foldable initializers. Typed JSON distinguishes null, numbers, strings, resources, type paths, ordered lists with optional associations, and symbolic `new`/constant constructors. Output is bounded by node count, nesting and string length, with explicit truncation markers. `dm_evaluate_constant` uses the upstream context-free constant folder (4096 UTF-8 bytes maximum). It cannot resolve project variables or preprocessor macros, and never executes arbitrary DM procs. A symbolic constructor is not a live runtime object. Pagination can use expectedRevision.

## Virtual dispatch

`dm_get_dispatch_targets` performs class hierarchy analysis using semantic parents, grouping possible effective implementations by definition and counting receiver types. `dm_get_virtual_callers` uses the existing reverse index to find additional potential calls through typed ancestor receivers; explicit parent calls, constructors, unresolved dynamic calls and old same-type definitions are not expanded. `dm_get_callers` can return a separate `virtualCalls` page with `includeVirtual: true`; both pages use the supplied offset and limit, or query the virtual page independently. `dm_get_change_impact` can optionally traverse virtual candidates (`includeVirtual: true`, requires `includeStaticCandidates: true`). The `virtual_candidate` confidence propagates through a witness path. These results are conservative class-hierarchy candidates, not allocation-sensitive or runtime-observed edges. The outgoing call graph remains static by default. Virtual reverse queries cap scanning at 200,000 sites and report lower-bound totals if truncated; impact traversal retains its global edge budget. No expanded virtual edge set is retained in memory.

## Rename preview

`dm_prepare_rename` is a read-only candidate planner using the selected navigation backend. Native mode shares the semantic worker, uses the selected definition and first bounded reference page (up to 100 before byte limits), and accepts referenceFiles for fields/types. It excludes virtual implementations to avoid conflating distinct declarations. nativeCoverage reports reference totals, truncation and search scope. LSP comparison mode continues to use LSP definition, reference and implementation locations. It extracts the ASCII identifier at a one-based cursor and checks each point against the current source text. Only an exact token match yields a candidate replacement range (one-based, end exclusive), with expected text and SHA-256 of the file. Approximate locations are review hints, never guessed edits. Non-ASCII lines, unavailable/external files and linked paths are excluded from replacement candidates. Results are paginated; pass expectedRevision for subsequent pages. Global workspace symbol matches are collision hints, not scope-aware conflict checks. SpacemanDMM references may be incomplete or still building; dynamic references, macro expansions and certain declarations/locals need manual inspection. The tool always reports safeToApply=false and never writes files. This is not a full rename engine.

## Resource analysis

Four read-only tools use a separate native executable, dm-mcp-resources, built from pinned SpacemanDMM dmm-tools-cli. It parses standard DMM and TGM and PNG-based DMI without loading the DME. Map coordinates are one-based, lower-left origin, search order Z ascending/Y descending/X ascending/prefab order. Counts represent serialized placements, including turf and area entries. Descendant matching is lexical, not semantic parent_type. Tile overrides are local serialized values in DM constant syntax; inherited defaults are not loaded. DMI metadata includes duplicate state indices, frame delays, directions, movement and loop flags. A persistent resource worker caches the most recently parsed map and DMI metadata independently, keyed by file path and SHA-256; the host checks the fingerprint before and after each request. Manual index refresh drops the resource worker. The lazy semantic resource index covers folded initializers and explicit literals in visited procedure AST/parameters, with per-revision pagination and explicit coverage limitations. `dm_validate_map_types` joins one inventory page against the active DME; pass both expectedRevision and expectedSha256 for later pages. It reports unknown paths, not a guarantee of build validity. Rendering, dynamic resource resolution, icon-state cross-validation and resource mutation remain unimplemented. Results are paginated and bounded; file size/mtime are reported for comparison across requests. Limits: 64 MiB file, 4 million map tiles, 32 million DMI bitmap pixels. The upstream DMM parser is patched during the build to guard dense grid allocation and coordinate overflow. Malformed files return errors; trusted local projects only. No resource sandbox is claimed.

## Workspace and dependency analysis

`dm_list_project_files` inventories supported BYOND source/resource extensions, with totals by extension and optional active include membership for each returned page. It skips common VCS/build/dependency directories and linked paths; scans at most 200,000 filesystem entries. `expectedSnapshot` detects changes to listed paths/sizes (not file contents); `expectedRevision` checks the semantic page. Not observed in active includes is not proof a file is unused. `dm_get_file_dependencies` walks active resolved includes or reverse dependents using breadth-first search, returns one shortest witness per file, handles cycles and caps depth at 64, scanned edges at 100,000 and discovered files at 50,000. `depthBoundary` and `scanTruncated` distinguish incomplete traversals. Paths in dependency results are normalized absolute paths. `dm_validate_resource_paths` probes distinct indexed paths under the workspace and active DME directory; does not implement FILE_DIR or compiler/runtime search semantics. `dm_validate_icon_state` validates exact case-sensitive names (including empty names), exposes duplicate matches and layout validity; no runtime fallback. These are inspection tools, not automatic changes or proof of compilation.

## Explicit workspace configuration and performance

Set DM_MCP_CONFIG to an operator-selected JSON file (maximum 64 KiB). It is not auto-discovered and cannot authorize build execution or arbitrary commands. Relative root is resolved against the config file directory; DME is relative to the effective root. Environment variables override the file. Supported keys: root, dme, maxIndexAgeSeconds (30–3600, default 300), editSettleMilliseconds (0–1000, default 120), defaultBuildProfile (existing allowlisted profile). Corresponding overrides: DM_MCP_ROOT, DM_MCP_DME, DM_MCP_INDEX_MAX_AGE_SECONDS, DM_MCP_EDIT_SETTLE_MS and DM_MCP_BUILD_PROFILE. DM_MCP_ALLOW_BUILD=1 remains mandatory for actual compilation. Changes to startup configuration require a host restart. Configure SpacemanDMM.toml to select the same DME when using LSP in a multi-environment or nested-DME project.

dm_get_performance reports per-process working set, private bytes, peak working set and cumulative CPU milliseconds, plus initialization durations, watcher event counts and per-operation elapsed aggregates (including queue wait). Faulted counts exceptions; normal tool results can contain errors. No performance polling or additional workers are started. Before a stale index is rebuilt, the host waits briefly for the current edit burst to settle (bounded to two seconds). Every relevant watcher event still invalidates the revision, and in-flight analysis checks revision before returning. This reduces redundant reparses during bursty saves; it is not incremental AST parsing and does not guarantee filesystem watcher completeness.

## Managed DreamDaemon runtime

Runtime execution is separately disabled by default. Set DM_MCP_ALLOW_RUNTIME=1 explicitly and, if necessary, DM_MCP_DREAMDAEMON to the local executable. dm_runtime_start accepts an existing workspace DMB (default: corresponding to selected DME), port 0 or 1024–65535, and security safe (default), ultrasafe or trusted. Trusted additionally requires DM_MCP_ALLOW_TRUSTED_RUNTIME=1. The fixed argument list requests loopback IP, invisible hosting and close-on-world-exit; no arbitrary commands, shell, or existing process attachment. This is not an OS sandbox or a verified firewall policy; run trusted local projects only. Process status does not establish world readiness or the actual bound port. The working directory is the DMB directory. Stop and restart forcibly terminate only the managed process tree, not a graceful world shutdown; persisted world data can be lost. A clean MCP shutdown attempts to stop the managed runtime; a forced host crash can leave child processes.

Logs retain at most 4000 lines and 512000 characters, truncating individual lines at 2048 characters. Use nextAfter and expectedSession for pagination; droppedBeforeCursor signals lost history. Restart creates a new session and buffer. Captured streams may interleave and project file logs are not collected. dm_runtime_errors recognizes runtime error headers only, not complete stack traces or all errors. No automatic external server discovery, debugger or production service management.

## Procedure-local data flow

dm_get_data_flow accepts path, name, optional definitionIndex, offset, limit and expectedRevision. It returns paginated events for explicit assignments, local initializers and value returns, with syntactic destination and RHS input labels, operator, opaque/inputsTruncated flags and source point locations. Compound assignments include the destination as an input. This is a dependency inventory, not a reaching-definitions or control-flow graph; identical names may refer to different bindings. Complex lvalues, calls, conditional expressions and indirect operations can be opaque; increments, implicit writes and some loop initializers are not emitted. Events cap at 2,000 per procedure, inputs at 64 labels per event, and nested input traversal at 512 expression nodes and depth 64. Use the existing references and call tools for semantic identity and interprocedural inspection.

dm_get_control_flow accepts the same procedure selector and pagination as dm_get_data_flow. Nodes have stable revision-local IDs and outgoing successor edges. It models sequential statements, if/else chains, while/do-while, C-style for, infinite and iterator loops, unlabeled break/continue, explicit returns/throws/crashes. For initializer/increment locations are the loop header; IDs are allocated during reverse structural traversal rather than source order. The graph always includes entry, exit and unknown sentinel nodes. Switch, try/catch, spawn, labels, goto and labeled jumps are opaque nodes with explicit unmodeled edges; their nested bodies are not expanded. ReachableInGraph means reachable along modeled edges, not runtime reachability. There is no expression-level short-circuit, implicit exception, scheduling or constant-condition evaluation. Complete is always false; allStatementKindsModeled distinguishes supported statement subsets. Graphs exceeding 4,096 nodes or nesting depth 128 fail explicitly. Use expectedRevision and drain node pages before traversing edges across pages.

dm_get_reaching_definitions takes path, name, variable, optional definitionIndex, bindingNodeId, offset, limit and expectedRevision. It computes a forward may analysis over the same CFG: incoming sets are predecessor unions, definite writes kill previous definitions and generate their own node ID. Parameter entry is definition 0; simple local declarations at any modeled lexical depth (including implicit null initialization) generate definitions. CFG declaration nodes expose declaredName. For multiple same-name bindings the query returns bindingCandidates and requires an explicit bindingNodeId; nested shadowing is isolated and reads outside the selected lexical scope are suppressed. Duplicate declarations in the same block, ambiguous source locations, static/const selected locals, self-referencing same-name initializers, unsupported CFG constructs, iterator/C-style for headers, calls and complex expressions remain unsupported. Each node reports bindingVisibleBefore, reads, defines, reachableInGraph, incoming reachingDefinitions, useDef and inverse defUse (total, up to 256 node IDs, truncated). These are direct may-dependency links, not transitive value propagation. A truncated inverse list can be reconstructed from paginated useDef rows. Fixed-size 256-definition bitsets and 1,000,000 worklist iterations bound the analysis; capacity errors are explicit. IDs match control-flow nodes within the same revision.

dm_get_dominators uses the same procedure selector and revision-local node IDs as dm_get_control_flow. It computes immediate dominators using reverse postorder and iterative intersection, then constructs tree children and dominance frontiers from reachable predecessors. Unreachable nodes and entry have null immediateDominator; unreachable nodes have empty frontier and predecessor lists. Results are paginated; pass expectedRevision for later pages. The algorithm is bounded to 4,000,000 work units and 131,072 frontier entries on the existing 4,096-node CFG; capacity failures are explicit. Opaque constructs remain visible, and the result describes the modeled graph only, not runtime dominance. It is a foundation for SSA phi placement, not SSA itself.

dm_get_ssa accepts the same procedure and binding selectors as dm_get_reaching_definitions. It reuses the strict lexical/effect validation; unsupported results include the same reasons and binding candidates. Backward liveness prunes iterated dominance-frontier phi placement. The reachable dominator tree determines each statement's readVersion and writeVersion, and phi operands are keyed by predecessor CFG node ID. Version IDs are deterministic within the procedure revision and selected binding, with version 0 reserved for undefined input; unreachable nodes have no versions. undefinedReads and undefinedPhiInputs count direct uses of version 0 across the complete projection, independently of pagination; they do not prove absence of transitive undefined values. Nodes report liveIn/liveOut, optional phi, and source point. This is single-binding statement SSA, not whole-procedure IR, memory SSA, expression-level SSA or an optimization pass. Work is capped at 4,000,000 operations plus the bounded dominance analysis and 131,072 phi operands. Use expectedRevision for pagination. Tests expand phi operands (including loop cycles) and compare resulting origins with independent reaching-definition sets.

dm_get_interprocedural_flow uses the same procedure selector and pagination as dm_get_data_flow. It visits body call sites using the existing static resolver, without growing the global reverse index. Each boundary reports argument input labels, candidate parameter positions, omitted parameters and mapping status. Only a callee consisting of one explicit return of a supported scalar expression over parameters/literals receives a direct return-dependency projection; providedArgumentInputs are syntactic caller labels and omittedParameterIndices are unresolved dependencies, not evaluated default values. Named/expanded arguments, opaque argument expressions, implicit parent/self forwarding, varargs, extra arguments, constructors and unresolved targets are not mapped. Static member targets remain candidates, not runtime dispatch guarantees. At most 256 call sites and 16 argument/parameter slots, eight input labels of at most 128 bytes per argument, with explicit truncation and 128-expression input traversal budget. This is a one-hop inventory, not transitive interprocedural reaching definitions, alias analysis or full return/side-effect summaries.

dm_get_procedure_summary computes query-local memoized parameter-to-return syntactic may-dependencies. Each parameter is represented by one bit; supported local initializers and plain assignments propagate masks, definite overwrites replace earlier masks, scalar expressions union their operand dependencies, and exactly resolved global calls substitute caller argument masks according to the callee summary. The root summary is always returned separately from paginated visited summaries. Each summary has status, reason, returnParameterIndices (null if unsupported), directCallees and sideEffectsAnalyzed=false. Recursion, non-global dispatch, omitted/default and named arguments, complex control flow, static locals, unknown reads and nonlocal writes are rejected. This is not a purity claim, runtime evaluation, CFG-sensitive interprocedural analysis or memory/side-effect summary. Limits: 64 procedures per query, call depth 8, 64 statements and slots per procedure, 16 parameters, 8,192 expression visits, and expression nesting below 64. Memoization is query-local; budget/depth limits are explicit. Tests cover multi-hop parameter substitution, repeated callee reuse, overwrites, pagination and unsupported cases.

## Attach-only debug adapter

Set DM_MCP_ALLOW_DEBUG=1 and DM_MCP_DEBUG_PORT to the operator-authorized local hook port (1024–65535). The host runs the pinned dm-langserver --debugger --dreamseeker-exe in the workspace; DM_MCP_DREAMSEEKER can configure the executable path required by the adapter CLI (not launched by MCP). The adapter selects Extools/Auxtools and DME independently through SpacemanDMM configuration/discovery; source and compiled artifact must match. Compatible native debugging hooks must already be configured and running on the debuggee. No hook injection or auto-installation, no debug launch (upstream launch uses trusted mode), no arbitrary remote endpoints, no evaluate or variable mutation. This is separate from managed DreamDaemon startup.

Open, attach, observe initialized via status/events, set breakpoints, then configure (optional runtime exception break). Wait for stopped, read epoch and thread ID, then inspect stack/scopes/variables. Frame/variable references expire when epoch changes. Attach and new breakpoint placement are rejected if the workspace revision changed since opening; source and artifact identity still need operator verification. Resume/step requires the current stop epoch; pause does not. Close requests terminateDebuggee=false and disposes the owned adapter, never kills an external debuggee. Abrupt termination may leave the debuggee paused. Request timeouts discard the adapter session. Event history retains 256 summarized events; stdout output per event is bounded. Stack and variables are host-paged after the upstream result (which may ignore DAP pagination); messages over 8 MiB fail explicitly. Attach success alone is not proof of hook readiness. Tests include real upstream initialize and a simulated DAP transport workflow, not a native hook integration test.

## Runtime incident correlation

dm_runtime_incidents groups recognized runtime error headers with up to 32 subsequent lines of the same captured stream and up to 16 candidate frames. Use sessionId and returned through to freeze the log cursor across pages (retained lines can still be evicted). dm_runtime_analyze takes the header sequence and returns raw context plus current-DME semantic candidate definitions and their locations. dm_resolve_runtime_procedures accepts up to 16 absolute paths, including /proc/name and /type/proc/name, and exposes direct or inherited candidates (up to eight same-type definitions). It does not guess unqualified names or infer runtime override indices. Source revision captured at runtime start is compared to the semantic result, but even a matching revision does not prove the DMB was built from these sources. Context parsing is heuristic; unrelated log lines, delayed/interleaved frames and unknown formats are possible. dm_debug_exception_info exposes the upstream DAP request only while stopped at the supplied epoch. No automatic root-cause claims, code changes or runtime evaluation.

## Procedure profile analysis

Use the built-in BYOND profiler, e.g. world.Profile(PROFILE_START) then world.Profile(PROFILE_STOP, format="json"), and save the exported JSON in the workspace. Do not use PROFILE_AVERAGE for these tools. The MCP host does not enable profiling, inject code or connect to a production world. The format is based on the six columns documented at https://ref.dm-lang.org/world/proc/Profile. dm_profile_read accepts arrays of named records, row arrays, headered flat arrays and recognized array containers (procs, procedures, data, rows, profile). It rejects unsupported schemas including sendmaps. Rank by self, total, real, over, calls, selfPerCall, totalPerCall. Time values are interpreted as seconds; per-call values are milliseconds. Duplicate raw names are aggregated, with occurrences reported. Optional resolve maps up to 16 entries on the requested page to current semantic definitions. File SHA-256 supports stable pagination.

dm_profile_compare matches raw names, returns signed deltas and optional duration-normalized rates when both capture durations are provided. New/absent names and undefined per-call metrics have null deltas; zero baseline has null percent. Only matched rows are ranked by delta (descending); compare equivalent workloads. Inclusive timings overlap, so their sum is not total runtime. No line coverage or active profiler control. The caller must attest cumulative mode; an exported file may not encode whether PROFILE_AVERAGE was used. Maximum 32 MiB and 250,000 rows per input. The native runtime smoke exports a real BYOND profile for validation.

## Procedure inventory and observed coverage

dm_list_procedures inventories groups of source-defined procedures with parsed bodies, excluding builtins, using a lexical owner scope ("/" with descendants=false means global procedures only). dm_profile_coverage joins the same inventory with a cumulative profile, matching exact owner and procedure name after normalization of /proc/ and /verb/ markers. Positive calls indicate an observed group, zero-call rows are distinguished from absent rows. Same-owner overrides are grouped; multiple profile names or definitions mark ambiguous identity. No attribution to inherited procedures, no line/branch coverage or proof of source-to-DMB identity. Summary counts cover the scope before applying the observation status filter; pages include source locations, revision and profile SHA-256. Payload bound 8 MiB; oversized inputs fail explicitly.

## Tool groups

By default all tools remain registered. Set DM_MCP_TOOL_GROUPS to a comma-separated selection (core, semantic, dependencies, resources, build, runtime, debug, profile), or all. Core tools are always included. Example: DM_MCP_TOOL_GROUPS=semantic,dependencies exposes only core, semantic and dependency tools; DM_MCP_TOOL_GROUPS=profile exposes only core plus profiler tools. Tools outside the selection are not registered or callable; this reduces schemas advertised by tools/list, not just descriptions. Restart the host after changing groups. dm_get_project_config reports enabled groups and their tool counts. Group selection is not authorization: build/runtime/debug environment permissions still apply. The registration checks that every attributed tool belongs to exactly one group, so newly added tools must be classified.

## Change journal and historical impact

dm_get_index_changes returns a bounded host-local revision journal (2048 events, 512000 path characters). Specify after and through to freeze a revision interval; historyLost signals eviction. Events are filesystem watcher notifications, not deduplicated content differences; manual refresh and watcher errors are recorded. dm_get_index_change_impact inspects the retained graph directly, before a normal semantic query rebuilds it. It reports transitive reverse includes and use sites whose historical macro definitions were in changed files. At most 100 changed paths are analyzed. Directory/config/environment changes, missing history or path truncation flag broad invalidation. It never uses these results to skip a necessary full reparse. New directives, runtime dependencies and missed notifications cannot be inferred. Pass expectedBaseRevision and expectedThrough on subsequent pages to reject a replaced snapshot or new edits.

A separate bounded graph-response cache reuses deterministic results within a graph worker revision (128 entries, 2 million characters). It excludes diagnostics and stateful index queries with counters; dropped with the worker. dm_get_index_status and dm_get_performance expose graph cache hit/miss and size statistics. BlueMoon CI measures first and repeated dependency query latency plus semantic worker startup; these are observations, not timing assertions. No persistent on-disk AST or true incremental parsing yet.

## Persistent source and dependency baselines

Opt in with DM_MCP_SNAPSHOT_DIR pointing to an existing directory outside the workspace. dm_snapshot_capture saves a per-workspace/DME manifest of SHA-256 hashes for .dm, .dme, .dmm, .dmf, .dms, .dmp and .toml files, plus active include and macro-definition-to-use file edges from a fresh native parse. The native worker must be available by absolute path (the packaged tool is found automatically). Capture hashes sources before and after the fresh parse, checks the host revision and native worker fingerprint, rejects partial parses and records excluded external edges/unknown macro locations. It intentionally drops the old semantic graph; ordinary queries subsequently reparse. Existing baseline replacement requires its exact ID; writes use an exclusive lock and staged replacement. dm_snapshot_info returns that ID. dm_snapshot_compare works across host restarts, including same-size edits with preserved timestamps, reports historical reverse includes and macro use candidates and does not start a semantic worker. Pass expectedSnapshot and expectedFingerprint for pagination.

Limits: 50,000 source files, 200,000 filesystem entries, 64 MiB per file, 2 GiB hashed content per scan, 100,000 edges of each kind, 8 MiB native edge export and 32 MiB manifest. VCS directories and links are skipped; unsupported extensions, external dependencies and runtime data are not fingerprinted. Hashes are observations, not a transactional filesystem snapshot. Matching hashes do not authorize semantic reuse. No automatic baseline updates, remote sync, or source modification.

## Native navigation and single-resident worker mode

The default navigationBackend is native. No configuration is required to share the native semantic tree for symbol search and type browsing. dm_search_symbols and dm_get_type then query the same native graph used by semantic analysis, with deterministic ordering and bounded native pagination. The search recognizes /type, proc/, var/, #macro and case/underscore-insensitive name prefixes. Native results include backend, revision, partial and locationFormat: "dm-one-based-point"; location is {file,line,column}, null for builtins/unknown, rather than LSP URI/range. They include lexical child paths and procedure definitionIndex. An explicit DM_MCP_NAVIGATION_BACKEND=lsp or navigationBackend: "lsp" is available as a development comparison/fallback backend; its URI/range locations and ordering differ. Native document symbols and definition candidates use on-demand source annotations with the historical preprocessor state and the shared semantic tree. One annotation file is retained per worker; flat symbols include source ranges. Definition lookup supports historical macro declarations/uses, source-matched procedure headers, field declarations, simple local declarations and selected parameter/type declarations, unscoped vars/calls, local scopes, parameters, typed receivers (including bounded same-line checked dot/safe-dot field chains), parent calls, absolute type paths and explicit absolute type-qualified field accesses (`/type::var`). Native positions use one-based DM lexer coordinates, not LSP UTF-16. Scoped access is checked against the original source because the upstream position annotations do not distinguish dot and colon. Dynamic colon, macro-generated chains, multiline/complex receivers and untyped intermediate fields remain unresolved. Static receiver candidates are not runtime dispatch guarantees. Native hover enriches resolved candidates with bounded documentation, declared types, signatures, flags and return types. Native implementation lookup returns static/virtual dispatch candidates using actual inheritance (explicit parent calls return only the parent), or semantic descendant types. Native references currently return AST call sites for a selected procedure definition with a separate virtual-candidate page, or macro uses tied to the same historical definition. Variable, local, parameter and absolute type-expression uses are resolved against the same annotation resolver, in the source file by default. For field/type searches pass referenceFiles (up to 15 additional active .dm files), or projectFileOffset: 0 with projectFileLimit (1–16) for bounded project scans. Advance projectFileOffset using projectFiles.nextOffset and the original expectedRevision; drain match nextOffset for each batch before advancing the file cursor. The source position anchors symbol identity but is not automatically included in every batch. The project inventory uses active DME .dm files whose canonical paths are inside the configured root; inactive/external/missing files are not searched. Results remain partial; the bounded revision-local inverted file shards are not a complete project-wide index. The file batch cannot be combined with referenceFiles. Local/parameter searches remain in the originating file and distinguish lexical scope/declaration identity. Field matching prefers the original declaration, including inherited values, rather than matching raw names or effective assignments. Results include scanned/skipped files, unresolved candidates and bounded pagination. Access is classified from the existing parsed procedure AST as read, write, read_write or unknown, matching expression roles back to resolved source tokens. Direct and compound assignments, increments, reads in conditions/expressions and checked field accesses are covered. Named argument/associative keys, indirect writes, macro substitutions and ambiguous or unmatched positions remain conservative. Index access reads the container slot, not a write to the variable itself. There is no alias analysis; accessScanTruncated reports a capped AST file shard. The lazy revision-scoped access index groups all names by file and retains up to 8 file shards, 250,000 sites in total, 100,000 sites and 2 MiB distinct-name bytes per file. LRU eviction and builds/hits/evictions are exposed via accessIndex (snapshot at batch creation). This indexes AST access roles, not globally resolved semantic identities; source annotation reconciliation remains necessary. accessCounts describes the full current match batch, not the page. A single last reference batch (up to 4 MiB serialized JSON) is retained per native worker for subsequent match pages; referenceCache reports hit/retained/serializedBytes. A different symbol or file batch replaces it; source revision changes discard the worker. This is not a complete resident project-wide symbol index. No automatic rename authorization. These queries share the existing reverse call and preprocessor indices. Native rename preview uses the same native resolver; explicit LSP comparison mode remains available for broader reference lookup.

The default semanticResidency is single (DM_MCP_SEMANTIC_RESIDENCY=single), which ensures that the host retains at most one LSP or native semantic worker between queries; switching evicts the other worker and its cache, and drops its historical graph baseline if switching to LSP. Explicit dual retains both workers for low-latency mixed navigation. Debug and resource workers are independent. Single residency trades memory for reparse latency on alternating query types; it does not unify the upstream parser processes. dm_index_status reports residencyEvictions and selected modes; dm_get_performance reports process memory. Native navigation plus single residency is the development baseline; LSP remains an optional comparison backend; native rename preview no longer requires starting it. Environment overrides JSON. Both modes require host restart. Native search supports expectedRevision for subsequent pages. BlueMoon CI runs a separate native-only navigation benchmark and asserts that search, type browsing and semantic queries start only one semantic worker and no LSP.

## Semantic identity (version 1)

Native symbol search, type browsing, definition/hover/reference resolution and call-graph procedure keys expose a structural symbolId string. Type identity uses the absolute type path; procedure identity uses the declaring owner, name and definition index (symbol search refers to declaration definition 0); fields prefer declaration file/line/column over effective inherited value location; macros, locals and parameters use their actual observed definition/scope point. Unknown declaration points can have null IDs; effective-only field identities are separate. The resolver uses the same identity comparison for scoped reference matching. Local declaration points remain approximate; dynamic/unresolved symbols are not assigned guessed identities.

Resolved native position results additionally expose symbolHandle, a versioned JSON string containing the symbolId and original source anchor. Pass it with the response revision to dm_find_symbol_references, optionally selecting the same reference file scopes or project batches. The host checks the revision and workspace file path, and the worker resolves the anchor again and compares identity before scanning references. Handles are session-local selectors, not authorization tokens or persistent IDs across edits/restarts. No registry or full project-wide reference index is introduced yet. IDs do not assert reference completeness or runtime dispatch. Other semantic tools and CFG-local IDs will be unified incrementally.

## Semantic environment fingerprints

dm_get_semantic_fingerprint performs a read-only fresh native parse between two bounded SHA-256 workspace scans using the same source/config extensions and limits as snapshots. No snapshot directory is required. The analyzer binary hash, selected DME, workspace path, platform, whole source manifest and observed include/macro dependency export contribute to a versioned fingerprint. The native worker additionally exports its observed file paths (50,000 paths / 4 MiB path payload; total export capped at 12 MiB). Each observed file is classified hashed, external or untracked, with unresolved path counts. External and untracked inputs are not hashed. The tool rejects partial parses and detected changes during observation. The source manifest includes inactive files conservatively; not every parser input is guaranteed observable. Pass expectedFingerprint when paging observedFiles; each invocation repeats the fresh observation and discards any resident semantic graph, so this is not a cheap per-query operation. No semantic reuse is authorized (semanticReuseAllowed=false), no persistent cache is read or written, and equal fingerprints are not a transactional equivalence proof. This provides a measurable prerequisite for a future validated persistent cache.

## Inverted semantic reference shards

Variable/local/parameter and absolute type-expression reference queries now resolve all supported candidate annotations in a small active file once and cache compact source spans by SymbolId. Distinct symbol queries reuse the same shard; per-name/per-category counts preserve examined and unresolved candidate metadata. AST access classification still uses the separate file access index. The existing last-result page cache remains independent. Reference results expose semanticReferenceIndex (builds, hits, evictions, oversizedBuilds, fallbacks and capacities), indexedFiles and fallbackFiles. As with accessIndex, counters are a snapshot at batch creation. The LRU retains at most 8 file entries, 32,768 candidates and 8 MiB of retained string payload; a file may have up to 8,192 candidates and 2 MiB string payload. These are payload/count limits, not exact heap-byte measurements. Oversized files are negative-cached and use the original per-symbol scan, never a partial shard. The existing 20,000-candidate query cap remains. Successful shards store file paths, numeric source coordinates and AST access classifications rather than transient FileIds. A shard hit bypasses annotation loading and AST access lookup for that scanned file (source-anchor resolution still runs first). referenceScanAnnotationLoads measures new annotation parses during the scan, annotationFreeFiles counts positive shard hits, and annotationLoads is the worker-wide count at batch creation. Oversized fallback files still use the original annotation path. All shards are discarded with the semantic worker on revision invalidation, including edits to other declarations/macros. There is no cross-revision reuse or persistent index yet: independent coordinates are a prerequisite, not proof of semantic equivalence. A source hash alone cannot validate a resolved shard.

## Native semantic graph

The release includes a separate GPL-3.0-or-later Rust worker dm-mcp-tree built from the pinned SpacemanDMM parser. It reads the selected DME, uses actual parent_type edges (not path prefixes), and keeps its object tree alive across graph queries. It reports source locations (one-based), nearest effective member owners, descendant overrides and partial results when parser errors exist; fatal parses fail. Global members are excluded from type ancestry. Graph and LSP workers have separate in-memory trees, so memory and initial parse cost increase when both are used. DM_MCP_TREE can override the native executable path. Source and reproducible build instructions: [native/README.md](native/README.md).

## Build and test

```powershell
dotnet build src/DM.Mcp/DM.Mcp.csproj -c Release
./scripts/install-deps.ps1 -Destination "$PWD/dist/tools"
dotnet publish src/DM.Mcp/DM.Mcp.csproj -c Release -o dist/app
./scripts/build-tree.ps1 -Destination "$PWD/dist/app/tools"
# Windows:
python tests/smoke.py ./dist/app/dm-mcp.exe
# Linux:
# python tests/smoke.py ./dist/app/dm-mcp
```

CI builds and integration-tests on Windows and Linux against real upstream SpacemanDMM. A successful main build attempts to publish its exact tested SHA as v0.1.RUN_NUMBER, even if main has advanced. Existing releases are immutable and older versions are not marked latest when a newer stable DM-MCP release exists. If GitHub refuses tag creation for an older workflow revision, the release job fails explicitly and tested ZIP archives/SHA-256 files remain in CI artifacts. PRs only produce artifacts. No additional secrets required.

## Scope / limitations

The semantic worker stays alive across requests. FileSystemWatcher invalidates the workspace on source/config changes, directory changes and watcher errors; the next semantic request restarts the worker and fully reparses the environment. A five-minute maximum index age and manual refresh provide fallback for missed events. The worker is discarded on query errors or timeouts. This is not incremental parsing, and external includes or unsaved IDE buffers are not monitored. Workspace symbol and type responses are cached per worker with bounded memory (128 entries / 2 million characters). Invalidation discards the cache; index status exposes hit counts and entry counts. Next: incremental indexing, diagnostics snapshots, flow-sensitive receiver inference and callback/signal edges, generic callback and cross-language analysis, resource validation, native compiler integration tests. Dynamic DM references are not guaranteed complete. BYOND compilation needs an installed compatible version; the core CI smoke test checks the permission gate and build planning; the separate BlueMoon workflow attempts a real native compilation. DreamDaemon lifecycle is explicitly opt-in; arbitrary shell and automatic code edits are not exposed. Intended for trusted local source trees (not a filesystem sandbox; symlinks may resolve outside the root).
