using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;

public sealed record SubtypeFilter(string Field, string Op, JsonElement? Value = null);

[McpServerToolType]
public sealed class DmTools(Workspace workspace)
{
    [McpServerTool(Name = "dm_workspace_info"), Description("Show the local DM workspace, DME candidates and configured executable names. No network access.")]
    public string Info()
    {
        var selection=DmeSelection.Inspect(workspace);
        return JsonSerializer.Serialize(new
    {
        root = workspace.Root,
        environments = selection.Candidates,
        selectedDme = selection.SelectedDme,
        dmeSelection = selection.Source,
        dmeError = selection.Error,
        dmeCandidatesTruncated = selection.CandidatesTruncated,
        dmeDiscoveryTruncated = selection.DiscoveryTruncated,
        langserver = workspace.Tool("dm-langserver", "DM_MCP_LANGSERVER"),
        dreamchecker = workspace.Tool("dreamchecker", "DM_MCP_DREAMCHECKER"),
        dreammaker = workspace.Tool(OperatingSystem.IsWindows() ? "dm" : "DreamMaker", "DM_MCP_DREAMMAKER"),
        buildEnabled = Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD") == "1",
        toolMode = ToolGroups.Mode,
        toolGroups = ToolGroups.Info(),
        buildBackend = ProjectBuild.HasSs13Pipeline(workspace) ? "ss13" : "dreammaker"
    });
    }

    [McpServerTool(Name = "dm_get_project_config"), Description("Inspect effective startup settings and configuration source. Does not execute commands; build authorization remains environment-only.")]
    public string ProjectConfig()
    {
        var selection=DmeSelection.Inspect(workspace);
        return JsonSerializer.Serialize(new
    {
        root = workspace.Root,
        configFile = workspace.Options.ConfigFile,
        configuredDme = workspace.Options.Dme,
        selectedDme = selection.SelectedDme,
        dmeSelection = selection.Source,
        dmeCandidates = selection.Candidates,
        dmeError = selection.Error,
        dmeCandidatesTruncated = selection.CandidatesTruncated,
        dmeDiscoveryTruncated = selection.DiscoveryTruncated,
        maxIndexAgeSeconds = workspace.Options.MaxIndexAgeSeconds,
        editSettleMilliseconds = workspace.Options.EditSettleMilliseconds,
        defaultBuildProfile = workspace.Options.DefaultBuildProfile ?? "auto",
        buildEnabled = Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD") == "1",
        toolMode = ToolGroups.Mode,
        toolGroups = ToolGroups.Info(),
        navigationBackend = workspace.Options.NavigationBackend,
        semanticResidency = workspace.Options.SemanticResidency,
            snapshotHashConcurrency = workspace.Options.SnapshotHashConcurrency,
        lspEnvironment = "LSP uses SpacemanDMM.toml / root discovery; explicit DM_MCP_DME or dme overrides only host tools, so keep it consistent."
    });
    }

    [McpServerTool(Name = "dm_get_performance"), Description("Host CPU, memory, workers and timings. view=usage ranks client calls, steps ranks raw dm_query operations by calls/bytes/errors/time. Session aggregates only, no source text.")]
    public Task<string> Performance(string view="host",string sort="calls",int offset=0,int limit=10,CancellationToken cancellationToken = default)
        => view=="host" ? workspace.Performance(cancellationToken) : Task.FromResult(workspace.Usage.Snapshot(view,sort,offset,limit));

    [McpServerTool(Name = "dm_index_status"), Description("Reconcile observed native input metadata and report worker status, source revision, process IDs, starts and freshness coverage. Includes edits made outside MCP; does not start a worker.")]
    public Task<string> IndexStatus(CancellationToken cancellationToken = default)
        => workspace.IndexStatus(false, cancellationToken);

    [McpServerTool(Name = "dm_refresh_index"), Description("Force invalidation and stop retained semantic/resource workers, including when project selection is invalid. The next semantic request rebuilds from disk. Use after external edits that preserve file size and timestamps.")]
    public Task<string> Refresh(CancellationToken cancellationToken = default)
        => workspace.IndexStatus(true, cancellationToken);

    [McpServerTool(Name = "dm_list_project_files"), Description("Inventory BYOND project files and totals by extension. include/exclude repository-relative globs combine with extension and query before pagination; filteredTotals describe matches, totals describe inventory. Optional active include membership for current page (may cold-start the semantic worker); not observed does not mean unused. Bounded traversal without following links.")]
    public Task<string> ProjectFiles(string extension = "", string query = "", bool classifyIncludes = false, int offset = 0, int limit = 30, string? expectedSnapshot = null, long? expectedRevision = null, string[]? include=null, string[]? exclude=null, CancellationToken cancellationToken = default)
        => ProjectInventory.List(workspace, extension, query, classifyIncludes, offset, limit, expectedSnapshot, expectedRevision, cancellationToken,include,exclude);

    [McpServerTool(Name = "dm_get_file_dependencies"), Description("Traverse active resolved include dependencies or reverse dependents with shortest witness paths, bounded depth and scan size. Read-only and paginated.")]
    public Task<string> FileDependencies(string file, string direction = "outgoing", int maxDepth = 16, int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_dependencies", file, direction, false, offset, limit, cancellationToken, depth: maxDepth, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_index_changes"), Description("Read bounded filesystem event journal by revision interval. Returns changed/renamed paths, manual invalidations, and lost-history flag. Events are not a content diff.")]
    public string IndexChanges(long after=0,long? through=null,int limit=30)
        =>workspace.Changes(after,through,limit);

    [McpServerTool(Name = "dm_get_index_change_impact"), Description("Analyze recorded edits against the retained pre-edit semantic worker without rebuilding it. Reports historical include dependents, observed macro-use files and separate candidate replacement-name impact; full reparse remains required. Run before another graph query discards baseline.")]
    public Task<string> IndexChangeImpact(long? expectedBaseRevision=null,long? expectedThrough=null,int offset=0,int limit=30,CancellationToken cancellationToken=default)
        =>workspace.ChangeImpact(expectedBaseRevision,expectedThrough,offset,limit,cancellationToken);

    [McpServerTool(Name = "dm_get_semantic_fingerprint"), Description("Observe a fresh semantic environment between two bounded workspace SHA-256 scans; returns analyzer, source and observed dependency fingerprints, input coverage and paginated observed files. External/untracked inputs are explicit. Does not persist or authorize semantic reuse. Pass expectedFingerprint for pages; a matching closed-input observation may be reused for 30 seconds after two fresh source hash scans. Unpinned requests always reparse. retainWorker=true forces a fresh parse and retains that worker only after closed-input verification.")]
    public Task<string> SemanticFingerprint(string? expectedFingerprint=null,int offset=0,int limit=30,bool retainWorker=false,CancellationToken cancellationToken=default)
        =>workspace.Snapshots.SemanticFingerprint(expectedFingerprint,offset,limit,cancellationToken,retainWorker:retainWorker);

    [McpServerTool(Name = "dm_snapshot_info"), Description("Inspect saved historical source/dependency baseline. Requires explicit external DM_MCP_SNAPSHOT_DIR; does not parse source.")]
    public Task<string> SnapshotInfo(CancellationToken cancellationToken=default)=>workspace.Snapshots.Info(cancellationToken);

    [McpServerTool(Name = "dm_snapshot_capture"), Description("Explicitly save SHA-256 source manifest and active include/macro relationships from fresh native parse. Requires external DM_MCP_SNAPSHOT_DIR; replace baseline only with exact expectedSnapshot ID. Does not persist or reuse AST.")]
    public Task<string> SnapshotCapture(string? expectedSnapshot=null,CancellationToken cancellationToken=default)
        =>workspace.Snapshots.Capture(expectedSnapshot,cancellationToken);

    [McpServerTool(Name = "dm_snapshot_compare"), Description("Compare current source hashes to saved baseline across host restarts. Optional compareFresh performs a fresh native parse and compares observed macro candidate projections; it may discard the retained worker and never authorizes reuse. Pin snapshot, source and fresh projection fingerprints across pages.")]
    public Task<string> SnapshotCompare(string? expectedSnapshot=null,string? expectedFingerprint=null,int offset=0,int limit=30,bool compareFresh=false,string? expectedFreshProjectionFingerprint=null,CancellationToken cancellationToken=default)
        =>workspace.Snapshots.Compare(expectedSnapshot,expectedFingerprint,offset,limit,cancellationToken,compareFresh,expectedFreshProjectionFingerprint);

    [McpServerTool(Name = "dm_search_symbols"), Description("Semantic workspace symbol search; cold start may parse the active DME. Use /type, proc/name, var/name or #macro. Native search supports matchMode legacy/exact/prefix/contains (exact/prefix/contains case-sensitive; path prefix respects slash boundaries), directOnly selects immediate lexical children for absolute path prefix queries, file filters exact workspace-relative source file, compact flattens location and omits redundant metadata. Use dm_find_subtypes for semantic parent_type descendants. timeoutSeconds bounds initialization and query. Offset is zero-based.")]
    public Task<string> Search(string query, int offset = 0, int limit = 30, long? expectedRevision = null,string matchMode="legacy",bool directOnly=false,string? file=null,bool compact=false,int timeoutSeconds=300,CancellationToken cancellationToken = default)
    {
        if(matchMode is not ("legacy" or "exact" or "prefix" or "contains")||timeoutSeconds is <1 or >1800)
            throw new ArgumentException("Invalid matchMode or timeoutSeconds (1..1800).");
        if(directOnly&&(matchMode!="prefix"||!query.StartsWith('/')))
            throw new ArgumentException("directOnly requires an absolute type path and matchMode=prefix.");
        if(file is not null)
        {
            file=file.Replace('\\','/');
            if(file.Length>2048||Path.IsPathRooted(file)||file.Split('/').Any(s=>s is "" or "." or "..")||file.Contains(':'))
                throw new ArgumentException("file must be a canonical workspace-relative path.");
        }
        if(workspace.Options.NavigationBackend=="native")
            return workspace.Graph("native_symbols",JsonSerializer.Serialize(new{matchMode,directOnly,file,compact}),query,false,offset,limit,cancellationToken,timeoutSeconds:timeoutSeconds,expectedRevision:expectedRevision);
        if(matchMode!="legacy"||directOnly||file is not null||compact)
            throw new ArgumentException("Search filters and compact output require native navigation.");
        return workspace.Semantic("workspace/symbol", new { query }, null, offset, limit, cancellationToken, expectedRevision:expectedRevision,timeoutSeconds:timeoutSeconds);
    }

    [McpServerTool(Name = "dm_preprocessor_info"), Description("Get macro and resolved include counts for the active DME preprocessing environment.")]
    public Task<string> PreprocessorInfo(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_info", "", null, false, 0, 1, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_find_macros"), Description("Search macro names (case-insensitive substring), with historical definition and active use counts.")]
    public Task<string> FindMacros(string query = "", int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_search", "", query, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_macro"), Description("Get historical definitions of an exact case-sensitive macro name: parameters, variadic flag, substitution text, locations and use count.")]
    public Task<string> GetMacro(string name, int offset = 0, int limit = 20, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_macro", "", name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_find_macro_uses"), Description("Find active preprocessor macro uses with exact source and definition locations. Optional workspace-relative or absolute file filter. Nested expansions and inactive code are not indexed.")]
    public Task<string> FindMacroUses(string name, string file = "", int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_uses", file, name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_macro_dependencies"), Description("Walk bounded candidate macro-name dependencies from historical replacement identifiers. Direction outgoing finds possible providers; incoming finds possible dependents. Includes shortest witnesses, historical source definition samples and root cycle evidence, not resolved expansion edges. Incoming traversal optionally groups observed use annotations by file. Depth 1..16.")]
    public Task<string> MacroDependencies(string name,string direction="outgoing",int maxDepth=3,int offset=0,int limit=30,long? expectedRevision=null,bool includeUseFiles=false,CancellationToken cancellationToken=default)
    {
        if(string.IsNullOrWhiteSpace(name)||direction is not ("outgoing" or "incoming")||maxDepth is <1 or >16)
            throw new ArgumentException("Expected a macro name, incoming/outgoing direction and depth 1..16.");
        if(includeUseFiles&&direction!="incoming")throw new ArgumentException("Use file impact requires incoming direction.");
        return workspace.Graph("pp_macro_dependencies",direction,name,includeUseFiles,offset,limit,cancellationToken,depth:maxDepth,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_get_includes"), Description("List resolved active include directives (DM, DMM, DMF, DMS) with source and target paths. Filter by file and direction outgoing, incoming or both; empty file lists all.")]
    public Task<string> GetIncludes(string file = "", string direction = "both", int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("pp_includes", file, direction, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_type"), Description("Inspect direct members and lexical children of a DM type. Separate childrenOffset, varsOffset, procsOffset cursors, each zero-based. Use pages.*.nextOffset and expectedRevision for subsequent pages. Native navigation mode returns DM one-based point locations instead of LSP locations.")]
    public Task<string> GetType(string path, int childrenOffset = 0, int varsOffset = 0, int procsOffset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Options.NavigationBackend=="native"
            ? workspace.Graph("native_type",path,JsonSerializer.Serialize(new {childrenOffset=Math.Max(0,childrenOffset),varsOffset=Math.Max(0,varsOffset),procsOffset=Math.Max(0,procsOffset)}),false,0,limit,cancellationToken,expectedRevision:expectedRevision)
            : workspace.Semantic("experimental/dreammaker/objectTree2", new { path }, null, 0, limit, cancellationToken, childrenOffset, varsOffset, procsOffset, expectedRevision);

    [McpServerTool(Name = "dm_get_var_context"), Description("Get a type variable's declaration, inherited/overridden initial values, owner and locations. Values come from the static object tree, not the live runtime. Use / for globals. Paginated definitions.")]
    public Task<string> VarContext(string path, string name, int offset = 0, int limit = 10, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("var_context", path, name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_list_variables"), Description("List effective variables of a DM type, including inherited fields. Optional name substring and declared-const filter. Use / for globals. Values are fetched separately via dm_get_var_context.")]
    public Task<string> ListVariables(string path, string query = "", bool onlyConst = false, int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("var_list", path, query, onlyConst, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_evaluate_constant"), Description("Evaluate a context-free DM constant expression using SpacemanDMM constant folding in the lightweight resource worker, without starting the semantic tree. No project macros, variable lookup, arbitrary proc execution or runtime state. Limited to 4096 UTF-8 bytes.")]
    public async Task<string> EvaluateConstant(string expression, CancellationToken cancellationToken = default)
        => (await workspace.Resource(new {method="const_eval",expression},cancellationToken)).GetRawText();

    [McpServerTool(Name = "dm_get_type_context"), Description("Get actual semantic parent_type ancestry and paginated effective vars/procs. Own declarations and overrides first by default; declaredOnly selects own members including overrides, nameFilter is case-insensitive substring, includeBuiltins=false hides builtin effective locations, sort ownFirst or name. Uses retained native SpacemanDMM tree. Ancestry locations are retained tree anchors, not necessarily original declarations.")]
    public Task<string> Context(string path, int offset = 0, int limit = 30, long? expectedRevision = null, bool declaredOnly=false,string? nameFilter=null,bool includeBuiltins=false,string sort="ownFirst",CancellationToken cancellationToken = default)
        => workspace.Graph("context", path, JsonSerializer.Serialize(new{declaredOnly,nameFilter,includeBuiltins,sort}), false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_proc_context"), Description("Get effective proc or verb by type path and name, parameters, declaration, implementation chain including same-type overrides and immediate parent proc target. Does not assert that a body actually calls parent.")]
    public Task<string> ProcContext(string path, string name, int offset = 0, int limit = 20, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("proc", path, name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_dispatch_targets"), Description("Class hierarchy analysis of possible procedure implementations for a declared receiver type, grouped by effective definition. Includes actual parent_type reparenting, not runtime allocation or flow analysis.")]
    public Task<string> DispatchTargets(string path, string name, int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("dispatch_targets", path, name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_control_flow"), Description("Get a bounded statement-level control-flow graph for a procedure definition, with stable node IDs and outgoing edges, branches including ordered DM-syntax switch cases, while/do-while loops, structured for-loop init/test/increment and iterator bindings, try/catch entry and catch parameter binding nodes, explicit throw edges to the nearest enclosing catch, rethrows and uncatchable CRASH exits, enclosing labeled break and restricted labeled continue, and opaque constructs. Goto adds a forward or backward target edge only for one unique same-name label in the same lexical block, with no direct declaration between jump and label, matching try/catch regions and no opaque spawn; other gotos retain explicit unmodeled edges. Goto evidence lists up to eight same-name modeled label nodes with relation, region, declaration-crossing, direction, resolution reason and status. Catch clauses are entered only by explicit modeled throws and implicit runtime exceptions are outside coverage. Reachability is structural, not proof of dead code. Set includeDominance to enrich the same nodes with Petgraph immediate dominators, predecessors and frontiers. Pass expectedRevision for subsequent pages.")]
    public Task<string> ControlFlow(string path,string name,int? definitionIndex=null,int offset=0,int limit=30,long? expectedRevision=null,bool includeDominance=false,CancellationToken cancellationToken=default)
        => workspace.Graph("control_flow",path,name,includeDominance,offset,limit,cancellationToken,definitionIndex,expectedRevision:expectedRevision);

    [McpServerTool(Name = "dm_get_procedure_summary"), Description("Get compact procedure context in one revision: source definition/body range, parameter metadata, parent target, DreamChecker call edges, return-type annotations, sleep/impurity evidence and waitfor annotation. Set includeCallers to include the first incoming selected-target page from the same checker pass; compact=true flattens outgoing and incoming edges to counterpart owner/name/index and call-site file/line/column, preserving dispatch and effect flags. Partial evidence, not proof of runtime dispatch, purity, scheduling, exception flow or parameter dependencies. Pass expectedRevision for pages.")]
    public Task<string> ProcedureSummary(string path,string name,int? definitionIndex=null,int offset=0,int limit=30,long? expectedRevision=null,bool includeCallers=false,bool compact=false,CancellationToken cancellationToken=default)
        => workspace.Graph("procedure_summary",path,name,includeCallers,offset,limit,cancellationToken,definitionIndex,expectedRevision:expectedRevision,compact:compact);

    [McpServerTool(Name = "dm_prepare_type_move"), Description("Read-only absolute DM type-path subtree move preview. Reports lexical descendant path projection, existing destination conflicts, external semantic inheritance dependents and potential changes to implicit parent selection. Bounded and incomplete; optional includeSourceRanges probes absolute declaration header candidates. No source edits. Pass expectedRevision for pages.")]
    public async Task<string> PrepareTypeMove(string path,string destinationPath,int offset=0,int limit=30,long? expectedRevision=null,bool includeSourceRanges=false,CancellationToken cancellationToken=default)
    {
        var preview=await workspace.Graph("type_move",path,destinationPath,false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
        return includeSourceRanges?await TypeMoveSourceRanges.Enrich(workspace,preview,true,cancellationToken):preview;
    }

    [McpServerTool(Name = "dm_prepare_type_move_text_plan"), Description("Stage a bounded partial type-move dry run from internally verified declaration, expression, simple typed field/parameter and explicit parent_type ranges. Aggregates up to four pages per inventory, including folded constant evidence, deduplicates edits and calculates output hashes with the shared text engine. Optional semanticCheck trials the partial candidate set in an isolated copy and compares type paths, parent edges and member inventories. Optional includeMaps discovers bounded workspace maps and aggregates checked combined map edits with source file hashes. Together with semanticCheck, stages map edits in the same isolated DM copy and checks edited targets against the modified type tree. No plan ID, complete semantic proof, authorization or source writes.")]
    public async Task<string> PrepareTypeMoveTextPlan(string path,string destinationPath,long? expectedRevision=null,bool semanticCheck=false,bool includeMaps=false,CancellationToken cancellationToken=default)
    {
        var preview=await TypeMoveTextPlan.Build(workspace,path,destinationPath,expectedRevision,cancellationToken);
        if(includeMaps)preview=await TypeMoveProjectPlan.Enrich(workspace,preview,cancellationToken);
        return semanticCheck?await TypeMoveSemanticProbe.Enrich(workspace,preview,cancellationToken):preview;
    }

    [McpServerTool(Name = "dm_prepare_type_move_patch"), Description("Prepare the latest immutable session-local type relocation plan, only for fully verified bounded observed source ranges, exact active absolute headers and consistent joint DM/DMM trial, including complete anchored parent_type preservation when required. Automatically includes workspace maps. No writes. Requires exact reviewed hashes and explicit coverage acknowledgement to apply.")]
    public Task<string> PrepareTypeMovePatch(string path,string destinationPath,long? expectedRevision=null,CancellationToken cancellationToken=default)
        =>workspace.TypeMovePatches.Prepare(path,destinationPath,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_apply_type_move_patch"), Description("Apply all files of the latest verified type relocation plan. Requires DM_MCP_ALLOW_REFACTOR_WRITE=1, acknowledgeCoverage=true, matching plan/semantic IDs, exact reviewed output hashes and unchanged semantic inputs and both native workers. Persistent recovery required for multiple files. Not atomic across files or a runtime equivalence proof.")]
    public Task<string> ApplyTypeMovePatch(string planId,string semanticValidationId,Dictionary<string,string> expectedAfterHashes,bool acknowledgeCoverage=false,CancellationToken cancellationToken=default)
        =>workspace.TypeMovePatches.Apply(planId,semanticValidationId,expectedAfterHashes,acknowledgeCoverage,cancellationToken);

    [McpServerTool(Name = "dm_get_type_move_dependencies"), Description("Read-only bounded typed-declaration and explicit inheritance dependencies for a projected type subtree move: fields, procedure parameters, declared return types and source-backed parent_type expressions. Independent pagination. Optional includeSourceRanges checks simple field and bare parameter declaration ranges and literal parent_type assignments against native identities. Complex declarations, implicit parent changes and return types remain review-only. No edits. Pass expectedRevision for pages.")]
    public async Task<string> TypeMoveDependencies(string path,string destinationPath,int offset=0,int limit=30,long? expectedRevision=null,bool includeSourceRanges=false,CancellationToken cancellationToken=default)
    {
        var preview=await workspace.Graph("type_move_dependencies",path,destinationPath,false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
        return includeSourceRanges?await TypeMoveSourceRanges.Enrich(workspace,preview,false,cancellationToken,typedDeclarations:true):preview;
    }

    [McpServerTool(Name = "dm_get_type_move_expressions"), Description("Read-only bounded procedure AST dependency inventory for type subtree moves: local declarations, explicit absolute prefab expressions and new constructors, including parameter defaults and constraints. Relative/dynamic forms and field initializers are not covered. Optional includeSourceRanges probes absolute expression path candidates. Pass expectedRevision for pages.")]
    public async Task<string> TypeMoveExpressions(string path,string destinationPath,int offset=0,int limit=30,long? expectedRevision=null,bool includeSourceRanges=false,CancellationToken cancellationToken=default)
    {
        var preview=await workspace.Graph("type_move_expressions",path,destinationPath,false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
        return includeSourceRanges?await TypeMoveSourceRanges.Enrich(workspace,preview,false,cancellationToken):preview;
    }

    [McpServerTool(Name = "dm_get_type_move_constants"), Description("Read-only bounded type dependencies in folded field/global initializer values, including nested lists, prefab overrides, symbolic constructors and typed nulls. Deduplicated by field, kind and path; not source-spelling evidence. Does not inspect dynamic strings, unfolded expressions or maps. Pass expectedRevision for pages.")]
    public Task<string> TypeMoveConstants(string path,string destinationPath,int offset=0,int limit=30,long? expectedRevision=null,CancellationToken cancellationToken=default)
        =>workspace.Graph("type_move_constants",path,destinationPath,false,offset,limit,cancellationToken,expectedRevision:expectedRevision);

    [McpServerTool(Name = "dm_get_type_move_map_references"), Description("Read-only DMM/TGM dictionary prefab type dependencies for a projected type move in one selected map. Includes unused entries and placement counts, validates current prefab paths against active DME. Set overrideValues=true to inventory parsed constant type references in all prefab override values instead of prefab paths. Each mode has independent pages. Optional includeSourceRanges checks bounded physical prefab paths by dictionary key/index and file hash; override literal paths and pure nested list values have independently verified ranges. Optional semanticCheck trials the complete bounded selected-mode candidate set in temporary files, comparing projected prefab paths or pure override literal shapes, unchanged dictionary/grid structure and other parsed values. Set combined=true with semanticCheck=true and overrideValues=false to trial both complete inventories in one map copy. Pass expectedRevision and expectedSha256 for pages. No edits to workspace.")]
    public Task<string> TypeMoveMapReferences(string file,string path,string destinationPath,int offset=0,int limit=30,long? expectedRevision=null,string? expectedSha256=null,bool overrideValues=false,bool includeSourceRanges=false,bool semanticCheck=false,bool combined=false,CancellationToken cancellationToken=default)
        =>ResourceQueries.TypeMoveMap(workspace,file,path,destinationPath,offset,limit,expectedRevision,expectedSha256,cancellationToken,overrideValues,includeSourceRanges,semanticCheck,combined);

    [McpServerTool(Name = "dm_prepare_signature_change"), Description("Read-only signature migration impact. newOrder contains distinct retained zero-based original indices, with -1 for each new parameter; addedParameters supplies new names in slot order. Omitted original indices are removals. Reports dependent calls, dropped arguments/effects, new slots, body name evidence, dependencies and family risks. Optional includeSourceRanges checks bounded same-line parameter/argument ranges against native identity. semanticCheck additionally compares two isolated native parses for supported literal-only permutations. No automatic edits or safety guarantee. Pass expectedRevision for pages.")]
    public async Task<string> PrepareSignatureChange(string path,string name,int[] newOrder,string[]? addedParameters=null,int? definitionIndex=null,int offset=0,int limit=30,long? expectedRevision=null,bool includeSourceRanges=false,bool semanticCheck=false,CancellationToken cancellationToken=default)
    {
        foreach(var added in addedParameters??[])RenamePreview.ValidateName(added);
        var preview=await workspace.Graph("signature_change",path,name,false,offset,limit,cancellationToken,definitionIndex,code:JsonSerializer.Serialize(new {newOrder,addedParameters=addedParameters??Array.Empty<string>()}),expectedRevision:expectedRevision);
        if(includeSourceRanges||semanticCheck)preview=await SignatureSourceRanges.Enrich(workspace,preview,cancellationToken);
        return semanticCheck?await SignatureSemanticProbe.Enrich(workspace,preview,cancellationToken):preview;
    }

    [McpServerTool(Name = "dm_prepare_signature_patch"), Description("Create the latest immutable session-local whole-signature migration plan after mandatory isolated semantic validation. Only supported bare-parameter global permutations and exact numeric/null literal positional callers. No source writes. Returns plan ID, semanticValidationId and reviewed file hashes; unsupported/incomplete cases produce no plan.")]
    public Task<string> PrepareSignaturePatch(string path,string name,int[] newOrder,int? definitionIndex=null,long? expectedRevision=null,CancellationToken cancellationToken=default)
        =>workspace.SignaturePatches.Prepare(path,name,newOrder,definitionIndex,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_apply_signature_patch"), Description("Apply all edits of the latest semantically validated signature plan together. Requires DM_MCP_ALLOW_REFACTOR_WRITE=1, acknowledgeCoverage=true, matching plan/semantic IDs and exact reviewed file hashes. Rechecks source and worker fingerprint inside shared write gate. Multiple files require persistent recovery. Not atomic across files or a runtime equivalence proof.")]
    public Task<string> ApplySignaturePatch(string planId,string semanticValidationId,Dictionary<string,string> expectedAfterHashes,bool acknowledgeCoverage=false,CancellationToken cancellationToken=default)
        =>workspace.SignaturePatches.Apply(planId,semanticValidationId,expectedAfterHashes,acknowledgeCoverage,cancellationToken);

    [McpServerTool(Name = "dm_get_callees"), Description("List syntactic call sites in a procedure. Exact, static-candidate and unresolved targets are distinguished. Set includeArguments for bounded argument-to-parameter candidates, named labels and argument effect evidence. This mode is partial, not runtime binding or return-value analysis. Use / for global procs.")]
    public Task<string> Callees(string path, string name, int? definitionIndex = null, int offset = 0, int limit = 30, long? expectedRevision = null, bool includeArguments = false, CancellationToken cancellationToken = default)
        => workspace.Graph("callees", path, name, includeArguments, offset, limit, cancellationToken, definitionIndex, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_callers"), Description("Find incoming selected-target DreamChecker edges from the shared checker pass. Lazy reverse projection; incomplete. includeUnresolved adds a separate syntaxCalls page (resolved and unresolved syntactic matches), not extra semantic edges. Optional includeVirtual adds hierarchy candidates.")]
    public Task<string> Callers(string path, string name, int? definitionIndex = null, bool includeUnresolved = false, int offset = 0, int limit = 30, bool includeVirtual = false, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("callers", path, name, includeUnresolved, offset, limit, cancellationToken, definitionIndex, expectedRevision: expectedRevision, includeVirtual: includeVirtual);

    [McpServerTool(Name = "dm_get_call_graph"), Description("Bounded outgoing graph of observed DreamChecker call edges; shares the lazy checker pass with procedure summaries and diagnostics. Exact-static and virtual candidates are distinguished. Unresolved/dynamic calls may be absent; use dm_get_callees for syntactic inventory. Builtin targets are not expanded. Depth 1-5, maxNodes 1-50, at most 200 edges.")]
    public Task<string> CallGraph(string path, string name, int? definitionIndex = null, int depth = 2, int maxNodes = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("callgraph", path, name, false, 0, maxNodes, cancellationToken, definitionIndex, depth, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_get_change_impact"), Description("Reverse breadth-first traversal of retained DreamChecker call evidence. Exact, static-candidate and optional hierarchy virtual-candidate witnesses are distinguished. Unresolved calls may be absent; not a complete impact proof. Depth 1-5, maxAffected 1-50.")]
    public Task<string> ChangeImpact(string path, string name, int? definitionIndex = null, int depth = 2, int maxAffected = 30, bool includeStaticCandidates = true, bool includeVirtual = false, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("impact", path, name, includeStaticCandidates, 0, maxAffected, cancellationToken, definitionIndex, depth, expectedRevision: expectedRevision, includeVirtual: includeVirtual);

    [McpServerTool(Name = "dm_find_subtypes"), Description("Find actual semantic descendants (including parent_type reparenting), not lexical path prefixes. Set direct=true for immediate children. Optional fields (up to 8 distinct variable names) project static initial values, owner and declaration in the same revision. fieldScope: effective (inherited or overridden), local (own declaration or override), declared (own declarations only). Missing and not-evaluated values are explicit. Up to 8 AND filters: field, op (eq/ne/lt/le/gt/ge/state/has_key/has_value/has_type_key/has_type_value), value (number/string/null, state name or absolute type path). List keys include positional elements; values are associated values only. Type-path operators compare exact prefab paths, not inheritance or plain strings. Unknown/incompatible scalar comparisons do not match. sortField orders numbers, strings and null, then unknown/compound values; descending reverses known ordering only. Path breaks ties. mode=count skips row materialization; optional groupField groups by scalar value or explicit unknown state, aggregateField computes numeric count/sum/min/max/mean over selected descendants and each group. Count groups are ordered by count descending, then deterministic key. Page by offset and expectedRevision; no runtime execution.")]
    public Task<string> Subtypes(string path, bool direct = false, int offset = 0, int limit = 30, long? expectedRevision = null, string[]? fields = null, string fieldScope = "effective", SubtypeFilter[]? filters = null, string? sortField = null, bool descending = false, string mode = "rows", string? groupField = null, string? aggregateField = null, CancellationToken cancellationToken = default)
    {
        if(fieldScope is not ("effective" or "local" or "declared"))
            throw new ArgumentException("fieldScope must be effective, local or declared.");
        if(fields is not null && (fields.Length>8 || fields.Any(f=>string.IsNullOrWhiteSpace(f)||f.Length>128) || fields.Distinct(StringComparer.Ordinal).Count()!=fields.Length))
            throw new ArgumentException("Specify at most 8 distinct, nonempty variable names of at most 128 characters.");
        if(filters is not null && (filters.Length>8 || filters.Any(f=>f is null || string.IsNullOrWhiteSpace(f.Field) || f.Field.Length>128 ||
            f.Op is not ("eq" or "ne" or "lt" or "le" or "gt" or "ge" or "state" or "has_key" or "has_value" or "has_type_key" or "has_type_value") ||
            (f.Value.HasValue && (f.Value.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.Null) ||
                f.Value.Value.GetRawText().Length>4096)))))
            throw new ArgumentException("Specify at most 8 filters with valid fields/operators and scalar operands.");
        if(sortField is not null && (string.IsNullOrWhiteSpace(sortField)||sortField.Length>128))
            throw new ArgumentException("Invalid sortField.");
        if(mode is not ("rows" or "count"))
            throw new ArgumentException("mode must be rows or count.");
        if(new[]{groupField,aggregateField}.Any(f=>f is not null&&(string.IsNullOrWhiteSpace(f)||f.Length>128)))
            throw new ArgumentException("Invalid groupField or aggregateField.");
        if(mode=="rows"&&(groupField is not null||aggregateField is not null) ||
            mode=="count"&&(fields is {Length:>0}||sortField is not null||descending))
            throw new ArgumentException("groupField/aggregateField require count mode; row projection and sorting require rows mode.");
        return workspace.Graph("subtypes", path, null, direct, offset, limit, cancellationToken, expectedRevision: expectedRevision, fields: fields, fieldScope: fieldScope, filters: filters, sortField: sortField, descending: descending, subtypeMode: mode, groupField: groupField, aggregateField: aggregateField);
    }

    [McpServerTool(Name = "dm_find_overrides"), Description("Find descendant types that define the named inherited procedure. Reports locations and same-type definition counts; does not resolve runtime dispatch.")]
    public Task<string> Overrides(string path, string name, int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("overrides", path, name, false, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_document_symbols"), Description("List active source annotations for a .dm file. Native outline defaults to excluding locals; kinds filters type/proc/var/local/macro, declaredOnly keeps source-verified members, compact omits duplicate range locations, includeDiagnostics returns bounded annotation-branch diagnostic messages. Filters require native navigation.")]
    public Task<string> Symbols(string file, int offset = 0, int limit = 30, long? expectedRevision = null, bool? includeLocals=null,string[]? kinds=null,bool declaredOnly=false,bool compact=false,bool includeDiagnostics=false,CancellationToken cancellationToken = default)
    {
        var full = workspace.FileInRoot(file, ".dm");
        if(kinds is not null&&(kinds.Length>5||kinds.Any(k=>k is not ("type" or "proc" or "var" or "local" or "macro"))))
            throw new ArgumentException("Invalid document symbol kinds.");
        if(workspace.Options.NavigationBackend=="native")
            return workspace.Graph("native_document",full,JsonSerializer.Serialize(new{includeLocals=includeLocals??false,kinds,declaredOnly,compact,includeDiagnostics}),false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
        if(includeLocals.HasValue||kinds is not null||declaredOnly||compact||includeDiagnostics)
            throw new ArgumentException("Document symbol filters require native navigation.");
        return workspace.Semantic("textDocument/documentSymbol", new { textDocument = new { uri = new Uri(full).AbsoluteUri } }, full, offset, limit, cancellationToken,expectedRevision:expectedRevision);
    }

    private Task<string> Position(string method, string file, int line, int column, int offset, int limit, CancellationToken token)
    {
        if (line < 1 || column < 1) throw new ArgumentException("Line and UTF-16 column must be one-based.");
        var full = workspace.FileInRoot(file, ".dm");
        return workspace.Semantic(method, new { textDocument = new { uri = new Uri(full).AbsoluteUri }, position = new { line = line - 1, character = column - 1 }, context = new { includeDeclaration = true } }, full, offset, limit, token);
    }

    private Task<string> NativePosition(string method,string file,int line,int column,int offset,int limit,CancellationToken token,long? expectedRevision=null)
    {
        if(line<1||column<1||column>ushort.MaxValue)throw new ArgumentException("Expected one-based DM source coordinates.");
        return workspace.Graph(method,workspace.FileInRoot(file,".dm"),JsonSerializer.Serialize(new {line,column}),false,offset,limit,token,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_get_source_origin"), Description("Inspect a same-line ASCII source range for observed active macro use/definition annotation overlaps, with historical definition locations and source SHA-256. One-based byte columns, exclusive end, at most 2048 bytes. Absence of overlap is not complete token provenance or write authorization.")]
    public Task<string> SourceOrigin(string file,int line,int startColumn,int endColumnExclusive,long? expectedRevision=null,CancellationToken cancellationToken=default)
    {
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Source origin inspection requires native navigation.");
        if(line<1||startColumn<1||endColumnExclusive<=startColumn||endColumnExclusive>ushort.MaxValue||endColumnExclusive-startColumn>2048)
            throw new ArgumentException("Expected a bounded one-based DM source range.");
        return workspace.Graph("native_source_origin",workspace.FileInRoot(file,".dm"),
            JsonSerializer.Serialize(new {line,startColumn,endColumnExclusive}),false,0,1,cancellationToken,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_get_source_origins"), Description("Inspect 1..8 same-file physical ASCII ranges in one native request. Each entry is [line,startColumn,endColumnExclusive], one-based byte coordinates, maximum 2048 bytes per range. Preserves input order; invalid ranges or response budget overflow reject the batch. Observed overlaps are not complete macro expansion provenance.")]
    public Task<string> SourceOrigins(string file,int[][] ranges,long? expectedRevision=null,CancellationToken cancellationToken=default)
    {
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Source origin inspection requires native navigation.");
        if(ranges is null||ranges.Length is <1 or >8||ranges.Any(r=>r is null||r.Length!=3||r[0]<1||r[1]<1||
            r[2]<=r[1]||r[2]>ushort.MaxValue||r[2]-r[1]>2048))
            throw new ArgumentException("Expected 1..8 bounded [line,startColumn,endColumnExclusive] ranges.");
        return workspace.Graph("native_source_origin",workspace.FileInRoot(file,".dm"),
            JsonSerializer.Serialize(new {ranges=ranges.Select(r=>new {line=r[0],startColumn=r[1],endColumnExclusive=r[2]})}),
            false,0,1,cancellationToken,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_get_definition"), Description("Find static definition candidates at a source position. Native mode uses one-based DM lexer coordinates; LSP mode uses one-based UTF-16 coordinates. Dynamic and unsupported constructs may be unresolved.")]
    public Task<string> Definition(string file, int line, int column, CancellationToken cancellationToken = default)
    {
        if(workspace.Options.NavigationBackend!="native")
            return Position("textDocument/definition",file,line,column,0,30,cancellationToken);
        return NativePosition("native_definition",file,line,column,0,30,cancellationToken);
    }

    [McpServerTool(Name = "dm_prepare_rename_patch"), Description("Self-contained native rename planner: runs one bounded rename preview internally and creates a session-local immutable review plan. Do not call dm_prepare_rename first unless you only need a standalone preview. Includes SymbolId, original hashes, exact ranges and coverage limitations. Replaces the previous plan. No writes or claim of complete rename.")]
    public Task<string> PrepareRenamePatch(string file,int line,int column,string newName,string[]? referenceFiles=null,long? expectedRevision=null,CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.Prepare(file,line,column,newName,referenceFiles,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_apply_rename_patch"), Description("Apply explicitly reviewed edit IDs to one source file only. Requires DM_MCP_ALLOW_REFACTOR_WRITE=1, acknowledgePartialRename=true, and expectedAfterSha256 from dry-run validation. Rechecks all plan hashes and revision before staged replacement. Requires semanticValidationId from the latest consistent semantic check for the exact selection. Consumes plan on success. Not a complete semantic rename or multi-file transaction.")]
    public Task<string> ApplyRenamePatch(string planId,int[] editIds,string expectedAfterSha256,string semanticValidationId,bool acknowledgePartialRename=false,CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.Apply(planId,editIds,expectedAfterSha256,semanticValidationId,acknowledgePartialRename,cancellationToken);

    [McpServerTool(Name = "dm_apply_rename_transaction"), Description("Apply reviewed edits spanning 2..8 files with required persistent recovery journal. Supply exact file-to-afterSha256 mapping from dry run. Requires explicit write permission and partial-coverage acknowledgement. Requires semanticValidationId from the latest consistent semantic check for the exact selection. File-by-file replacement may be interrupted; inspect journal and explicitly roll back. Not atomic across files.")]
    public Task<string> ApplyRenameTransaction(string planId,int[] editIds,Dictionary<string,string> expectedAfterHashes,string semanticValidationId,bool acknowledgePartialRename=false,CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.ApplyTransaction(planId,editIds,expectedAfterHashes,semanticValidationId,acknowledgePartialRename,cancellationToken);

    [McpServerTool(Name = "dm_refactor_recovery_status"), Description("Inspect the optional persistent recovery journal and compare each current source hash to the original and applied hashes. No automatic source recovery.")]
    public Task<string> RefactorRecoveryStatus(CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.RecoveryStatus(cancellationToken);

    [McpServerTool(Name = "dm_refactor_recovery_discard"), Description("Explicitly discard the matching persistent recovery receipt, permanently removing its original byte backup. Requires refactoring write permission and acknowledgement. Does not edit sources.")]
    public Task<string> RefactorRecoveryDiscard(string rollbackId,bool acknowledgeDiscard=false,CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.DiscardRecovery(rollbackId,acknowledgeDiscard,cancellationToken);

    [McpServerTool(Name = "dm_refactor_rollback"), Description("Undo a reviewed refactoring (rename or signature change) using the persistent receipt when configured, otherwise the latest successful single-file application in this MCP session. Requires write permission, explicit acknowledgement, rollbackId and current expectedRevision. Restores original bytes only if the destination still matches the applied SHA-256. Persistent receipts remain until explicit discard.")]
    public Task<string> RefactorRollback(string rollbackId,long expectedRevision,bool acknowledgeRollback=false,CancellationToken cancellationToken=default)
        =>workspace.RefactoringTransaction.Rollback(rollbackId,expectedRevision,acknowledgeRollback,cancellationToken);

    [McpServerTool(Name = "dm_validate_rename_patch"), Description("Dry-run explicitly selected candidate edit IDs from the latest rename plan. Recheck revision, hashes, token ranges and non-overlap; compute resulting SHA-256. Optional semanticCheck performs two fresh native parses of a bounded temporary source copy and probes selected token identities plus bounded omitted-plan and capture-candidate references. Returns a session-local semanticValidation ID when semanticCheck=true; a consistent result is required for application, not independent write authorization or proof of full equivalence.")]
    public Task<string> ValidateRenamePatch(string planId,int[] editIds,bool semanticCheck=true,CancellationToken cancellationToken=default)
        =>workspace.RenamePatches.Validate(planId,editIds,cancellationToken,semanticCheck);

    [McpServerTool(Name = "dm_prepare_rename"), Description("Standalone read-only reference-based rename preview at a source identifier. Shows exact-token candidate replacements, approximate locations for manual review, file SHA-256, revision and global name collision hints. Calling dm_prepare_rename_patch already performs this preview internally; do not call this first unless you only want preview output. Never applies edits or claims complete/safe rename. ASCII identifiers and source lines only. Native mode uses one bounded reference page; referenceFiles adds up to 15 active files for fields/types.")]
    public Task<string> PrepareRename(string file, int line, int column, string newName, int offset = 0, int limit = 30, long? expectedRevision = null, string[]? referenceFiles=null, CancellationToken cancellationToken = default)
        => workspace.PrepareRename(file, line, column, newName, offset, limit, expectedRevision, cancellationToken, referenceFiles);

    [McpServerTool(Name = "dm_find_references"), Description("Native: procedure call sites, historical macro uses, or resolved variable/local/parameter/absolute type uses in selected active files. referenceFiles adds up to 15 files for fields/types only. projectFileOffset enables paged scans of active project files (projectFileLimit 1–16); page matches separately with offset. All results are partial; AST expression roles classify resolved source tokens as read/write/read_write; unmatched or ambiguous accesses unknown. Bounded last-batch cache for pagination. One-based DM lexer coordinates; LSP uses UTF-16.")]
    public Task<string> References(string file, int line, int column, int offset = 0, int limit = 30, long? expectedRevision=null, string[]? referenceFiles=null, int? projectFileOffset=null, int projectFileLimit=16, string? expectedSymbolId=null, CancellationToken cancellationToken = default)
    {
        if(expectedSymbolId is not null&&(expectedSymbolId.Length>16384||!expectedRevision.HasValue))
            throw new ArgumentException("Expected symbol identity requires a revision and a bounded identifier.");
        if(workspace.Options.NavigationBackend!="native")
        {
            if(referenceFiles is {Length:>0}||projectFileOffset.HasValue||expectedSymbolId is not null)throw new ArgumentException("Explicit files, project batches and symbol identity checks require native navigation.");
            return Position("textDocument/references",file,line,column,offset,limit,cancellationToken);
        }
        if(line<1||column<1||column>ushort.MaxValue)throw new ArgumentException("Expected one-based DM source coordinates.");
        if(referenceFiles is {Length:>15})throw new ArgumentException("At most 15 additional reference files.");
        if(projectFileOffset.HasValue)
        {
            if(projectFileOffset.Value<0||projectFileLimit<1||projectFileLimit>16)throw new ArgumentException("Invalid project file page.");
            if(referenceFiles is {Length:>0})throw new ArgumentException("Choose explicit files or project file batches.");
            if(projectFileOffset.Value>0&&!expectedRevision.HasValue)throw new ArgumentException("Pass expectedRevision when advancing project file pages.");
        }
        var files=(referenceFiles??[]).Select(p=>workspace.FileInRoot(p,".dm")).Distinct().ToArray();
        return workspace.Graph("native_references",workspace.FileInRoot(file,".dm"),
            JsonSerializer.Serialize(new {line,column,referenceFiles=files,projectFileOffset,projectFileLimit,expectedSymbolId,projectRoot=projectFileOffset.HasValue?workspace.Root:null}),false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_reference_cache_info"), Description("Inspect a stored reference shard bundle and verify its payload checksum. Requires explicit external DM_MCP_REFERENCE_CACHE_DIR. Does not parse source or restore the index.")]
    public Task<string> ReferenceCacheInfo(CancellationToken cancellationToken=default)
        =>workspace.ShardStore.Info(cancellationToken);

    [McpServerTool(Name = "dm_reference_cache_plan"), Description("Plan file-level invalidation from the current source hashes and saved dependency evidence. Select a historical workspace-relative file or SymbolId to page direct providers or dependents. Pass the exact bundle ID and expectedSourceFingerprint when paging changed files. Reports conservative actions without mutating the live index.")]
    public Task<string> ReferenceCachePlan(string expectedBundleId,string? expectedSourceFingerprint=null,
        int offset=0,int limit=30,string? dependencyFile=null,string? dependencySymbolId=null,
        string dependencyDirection="providers",int dependencyOffset=0,CancellationToken cancellationToken=default)
        =>workspace.ShardStore.PlanInvalidation(expectedBundleId,expectedSourceFingerprint,offset,limit,
            dependencyFile,dependencySymbolId,dependencyDirection,dependencyOffset,cancellationToken);

    [McpServerTool(Name = "dm_reference_cache_validate"), Description("Validate a bundle against a fresh DME parse. By default, compare freshly rebuilt rows. Pass restore=true for an operator-controlled version 3 cache. Add selective=true to reuse independently verified shards after DM edits or adopt a clean worker for rebuilding. Requires the exact bundle ID.")]
    public Task<string> ReferenceCacheValidate(string expectedBundleId,bool restore=false,bool selective=false,CancellationToken cancellationToken=default)
        =>workspace.ShardStore.ValidateAndWarm(expectedBundleId,restore,selective,cancellationToken);

    [McpServerTool(Name = "dm_reference_cache_capture"), Description("Explicitly capture up to eight active DM files from the same fresh semantic parse used for a source/dependency fingerprint, and atomically save a bounded bundle. Supply expectedBundleId to replace an existing bundle. Requires external DM_MCP_REFERENCE_CACHE_DIR. Never restores semantic data.")]
    public Task<string> ReferenceCacheCapture(string[] files,string? expectedBundleId=null,CancellationToken cancellationToken=default)
        =>workspace.ShardStore.Capture(files,expectedBundleId,cancellationToken);

    [McpServerTool(Name = "dm_export_reference_shard"), Description("Export a versioned read-only semantic reference shard for one active DM file, with independent use and candidate-count pages. Pass the original expectedRevision for subsequent pages. Oversized files return explicit status; no disk writes or cache import. Native backend only.")]
    public Task<string> ExportReferenceShard(string file,int offset=0,int countsOffset=0,int limit=30,long? expectedRevision=null,CancellationToken cancellationToken=default)
    {
        if(workspace.Options.NavigationBackend!="native")throw new ArgumentException("Reference shard export requires native navigation.");
        if(offset<0||countsOffset<0)throw new ArgumentException("Expected non-negative page offsets.");
        if((offset>0||countsOffset>0)&&!expectedRevision.HasValue)
            throw new ArgumentException("Pass expectedRevision when advancing shard pages.");
        return workspace.Graph("native_reference_shard",workspace.FileInRoot(file,".dm"),
            JsonSerializer.Serialize(new {countsOffset}),false,offset,limit,cancellationToken,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_find_symbol_references"), Description("Reuse a native definition/hover/reference symbolHandle and its response revision to find references. Revalidates the original source anchor against its structural symbolId; rejects stale/mismatched identity. Same reference coverage and file-batch pagination as dm_find_references. Handles are session-local, not authorization tokens.")]
    public Task<string> SymbolReferences(string symbolHandle,long expectedRevision,int offset=0,int limit=30,string[]? referenceFiles=null,int? projectFileOffset=null,int projectFileLimit=16,CancellationToken cancellationToken=default)
    {
        if(string.IsNullOrEmpty(symbolHandle)||symbolHandle.Length>32768)throw new ArgumentException("Invalid symbol handle length.");
        using var doc=JsonDocument.Parse(symbolHandle);
        var handle=doc.RootElement;
        if(handle.ValueKind!=JsonValueKind.Object||!handle.TryGetProperty("version",out var version)||!version.TryGetInt32(out var v)||v!=1||
           !handle.TryGetProperty("symbolId",out var identity)||identity.ValueKind!=JsonValueKind.String||
           !handle.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String||
           !handle.TryGetProperty("line",out var line)||!line.TryGetInt32(out var row)||
           !handle.TryGetProperty("column",out var column)||!column.TryGetInt32(out var col))
            throw new ArgumentException("Invalid version 1 symbol handle.");
        return References(file.GetString()!,row,col,offset,limit,expectedRevision,referenceFiles,projectFileOffset,projectFileLimit,identity.GetString(),cancellationToken);
    }

    [McpServerTool(Name = "dm_hover"), Description("Get structured symbol type, signature and bounded documentation at one-based DM lexer coordinates (UTF-16 in LSP comparison mode).")]
    public Task<string> Hover(string file, int line, int column, CancellationToken cancellationToken = default)
        => workspace.Options.NavigationBackend=="native"
            ? NativePosition("native_hover",file,line,column,0,30,cancellationToken)
            : Position("textDocument/hover", file, line, column, 0, 30, cancellationToken);

    [McpServerTool(Name = "dm_find_implementations"), Description("Find static dispatch candidates or semantic descendant types at a one-based DM lexer position. Native results do not prove runtime targets; LSP comparison mode uses UTF-16.")]
    public Task<string> Implementations(string file, int line, int column, int offset = 0, int limit = 30, long? expectedRevision=null, CancellationToken cancellationToken = default)
        => workspace.Options.NavigationBackend=="native"
            ? NativePosition("native_implementations",file,line,column,offset,limit,cancellationToken,expectedRevision)
            : Position("textDocument/implementation", file, line, column, offset, limit, cancellationToken);

    [McpServerTool(Name = "dm_read_source"), Description("Read one file or up to 16 workspace-relative UTF-8 file/line ranges, including non-DM files. One-based startLine and count 1..400. Default format text is line-numbered plain text; format json returns sections. Bounded and read-only; no semantic worker.")]
    public Task<string> Read(string? file=null,int startLine=1,int count=80,RepositoryRange[]? ranges=null,string format="text",CancellationToken cancellationToken=default)
        => RepositorySurvey.Read(workspace,file,startLine,count,ranges,format,cancellationToken);

    // Explicit tool results preserve useful validation messages instead of SDK generic invocation errors.
    private static async Task<CallToolResult> RepositoryResult(string name,Func<Task<string>> run,CancellationToken token)
    {
        try{return new CallToolResult{Content=[new TextContentBlock{Text=await run()}]};}
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception e)
        {
            // Diagnostics must stay on stderr: stdout carries MCP frames.
            Console.Error.WriteLine($"{name}: {e}");
            var message=e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                ?e.Message:$"Unexpected {e.GetType().Name}; see server stderr for details.";
            return new CallToolResult{IsError=true,Content=[new TextContentBlock{Text=$"{name}: {message}"}]};
        }
    }

    [McpServerTool(Name = "dm_search_text"), Description("Batch regex survey across the repository: 1..8 .NET line regex patterns, include/exclude globs (e.g. **/*.dm), mode count, matches or ranges, groupBy file/directory/topDirectory, sort count/path, context 0..5 lines for matches. Ranges mode expands matches from the same per-file read, with rangeBefore/rangeAfter 0..100 (defaults 10/30), merges adjacent/overlapping windows, returns up to 16 ranges representing at most 100 matches; offset/limit refer to match ordinals. Pattern indices are zero-based. Count means matching lines. Bounded live UTF-8 scan; partial/lower-bound flags; no semantic worker.")]
    public Task<CallToolResult> SearchText(string[] patterns,string[]? include=null,string[]? exclude=null,string mode="count",string groupBy="file",string sort="count",bool ignoreCase=false,int context=0,int offset=0,int limit=100,int rangeBefore=10,int rangeAfter=30,CancellationToken cancellationToken=default)
        => RepositoryResult("dm_search_text",()=>RepositorySurvey.Search(workspace,patterns,include,exclude,mode,groupBy,sort,ignoreCase,context,offset,limit,cancellationToken,rangeBefore,rangeAfter),cancellationToken);

    [McpServerTool(Name = "dm_query_pipeline"), Description("Execute 1..4 typed read-only repository steps (list, search, read). One full workspace walk maximum. Use from to reference an earlier step's returned file/match/range page; maxInputs 1..16 bounds fanout, explicit files never become globs. Search defaults to matches and standalone search defaults to **/*.dm (explicit **/* searches all extensions). Read takes ranges or from, before/count for match windows, format json (default) or text. Emit defaults to final step only. Shared 256 MiB read budget and bounded deadline/output; partial source pages and coverage are explicit. No arbitrary tool dispatch, writes, shell, semantic worker or snapshot guarantee.")]
    public Task<CallToolResult> QueryPipeline(RepositoryQueryStep[] steps,int timeoutSeconds=45,CancellationToken cancellationToken=default)
        => RepositoryResult("dm_query_pipeline",()=>RepositoryPipeline.Run(workspace,steps,timeoutSeconds,cancellationToken),cancellationToken);

    [McpServerTool(Name = "dm_list_repository"), Description("Survey any workspace files by include/exclude globs, groupBy file/directory/topDirectory, with file counts and byte totals. Not restricted to DME or DM; no semantic worker. Common metadata/build/dependency folders and links skipped; .gitignore is not evaluated. Explicit literal directory/** exclusions prune subtrees.")]
    public string ListRepository(string[]? include=null,string[]? exclude=null,string groupBy="file",int offset=0,int limit=100,CancellationToken cancellationToken=default)
        => RepositorySurvey.List(workspace,include,exclude,groupBy,offset,limit,cancellationToken);

    [McpServerTool(Name = "dm_git_inspect"), Description("Read-only Git status (porcelain) or diff of unstaged/staged tracked changes, optional stat and workspace-relative file. Requires Git and workspace at worktree root. No arbitrary commands, external diffs or textconv. Output bounded.")]
    public Task<string> GitInspect(string operation="status",bool staged=false,bool stat=false,string? file=null,CancellationToken cancellationToken=default)
        => RepositorySurvey.Git(workspace,operation,staged,stat,file,cancellationToken);

    [McpServerTool(Name = "dm_get_map_info"), Description("Read DMM/TGM dimensions, dictionary usage and paginated placed-object type counts. One-based BYOND coordinates. No DME or runtime required.")]
    public Task<string> MapInfo(string file, int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => ResourceQueries.Run(workspace, file, ".dmm", new { method = "map_info", offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) }, cancellationToken);

    [McpServerTool(Name = "dm_find_map_objects"), Description("Find placements by exact DM type path or optional lexical descendant prefix (not semantic parent_type). Paginated XYZ coordinates and prefab indices; no runtime.")]
    public Task<string> FindMapObjects(string file, string path, bool descendants = false, int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => ResourceQueries.Run(workspace, file, ".dmm", new { method = "map_find", query = path, descendants, offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) }, cancellationToken);

    [McpServerTool(Name = "dm_get_tile"), Description("Read objects and local variable overrides at a one-based BYOND map coordinate. Paginated prefab order; override values in DM constant syntax, not inherited defaults.")]
    public Task<string> Tile(string file, int x, int y, int z = 1, int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => ResourceQueries.Run(workspace, file, ".dmm", new { method = "tile", x, y, z, offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) }, cancellationToken);

    [McpServerTool(Name = "dm_get_icon_states"), Description("Read DMI spritesheet metadata: dimensions, states, duplicate names, directions, frames, delays, movement and loop flags. Optional case-sensitive substring filter and pagination. No image modification.")]
    public Task<string> IconStates(string file, string query = "", int offset = 0, int limit = 30, CancellationToken cancellationToken = default)
        => ResourceQueries.Run(workspace, file, ".dmi", new { method = "icon_states", query, offset = Math.Max(0, offset), limit = Math.Clamp(limit, 1, 100) }, cancellationToken);

    [McpServerTool(Name = "dm_find_resource_references"), Description("Find explicit resource literals in visited procedure AST and folded variable initializers. Exact or substring match on raw DM resource path. No dynamic runtime loads or filesystem resolution; paginated per revision.")]
    public Task<string> ResourceReferences(string query = "", bool exact = false, int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("resource_refs", "", query, exact, offset, limit, cancellationToken, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_validate_map_types"), Description("Validate one page of placed DMM/TGM type paths against the active DME. Reports known/unknown with placement counts. Pass returned expectedRevision and expectedSha256 to continue.")]
    public Task<string> ValidateMapTypes(string file, int offset = 0, int limit = 30, long? expectedRevision = null, string? expectedSha256 = null, CancellationToken cancellationToken = default)
        => ResourceQueries.ValidateMap(workspace, file, offset, limit, expectedRevision, expectedSha256, cancellationToken);

    [McpServerTool(Name = "dm_validate_resource_paths"), Description("Probe distinct statically referenced resource paths relative to workspace and DME roots. Not found is not a compiler error; FILE_DIR and runtime resolution are not evaluated. Paginated.")]
    public Task<string> ValidateResourcePaths(string query = "", int offset = 0, int limit = 30, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ResourceValidation.Paths(workspace, query, offset, limit, expectedRevision, cancellationToken);

    [McpServerTool(Name = "dm_validate_icon_state"), Description("Check an exact case-sensitive state name in a DMI file, including empty names, duplicate matches and layout validity. No runtime fallback.")]
    public Task<string> ValidateIconState(string file, string state, CancellationToken cancellationToken = default)
        => ResourceValidation.IconState(workspace, file, state, cancellationToken);

    [McpServerTool(Name = "dm_get_diagnostics"), Description("Structured parser or DreamChecker diagnostics from the active DME. Mode parse or check; filter severity, exact code and file; paginated. Includes notes, summary, revision and fatal-parse status. Full checker runs once per worker unless invalidated.")]
    public Task<string> Diagnostics(string mode = "parse", string file = "", string severity = "all", string code = "", int offset = 0, int limit = 30, int timeoutSeconds = 300, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => workspace.Graph("diagnostics", file, mode, false, offset, limit, cancellationToken, severity: severity, code: code, timeoutSeconds: timeoutSeconds, expectedRevision: expectedRevision);

    [McpServerTool(Name = "dm_check_errors"), Description("Run DreamChecker on the configured DME. parseOnly skips most lints. Returns exit code and bounded output.")]
    public Task<string> Check(bool parseOnly = false, int timeoutSeconds = 300, CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "-e", workspace.Dme(), "--json" };
        if (parseOnly) args.Add("--parse-only");
        return workspace.Run(workspace.Tool("dreamchecker", "DM_MCP_DREAMCHECKER"), args, timeoutSeconds, cancellationToken);
    }

    [McpServerTool(Name = "dm_debug_info"), Description("Inspect local attach-only DAP configuration and permission; requires compatible Extools or Auxtools hooks.")]
    public string DebugInfo()=>workspace.Debugger.Info();

    [McpServerTool(Name = "dm_debug_open"), Description("Start the pinned SpacemanDMM DAP adapter over stdio and initialize; requires DM_MCP_ALLOW_DEBUG=1. Does not launch or attach a debuggee.")]
    public Task<string> DebugOpen(CancellationToken cancellationToken=default)=>workspace.Debugger.Open(cancellationToken);

    [McpServerTool(Name = "dm_debug_attach"), Description("Attach the open DAP session to the operator-configured loopback DM_MCP_DEBUG_PORT. Wait for initialized event before configuration.")]
    public Task<string> DebugAttach(string sessionId,CancellationToken cancellationToken=default)=>workspace.Debugger.Attach(sessionId,cancellationToken);

    [McpServerTool(Name = "dm_debug_status"), Description("Inspect debug adapter state, session ID, initialization, execution and stop epoch.")]
    public Task<string> DebugStatus(CancellationToken cancellationToken=default)=>workspace.Debugger.Status(cancellationToken);

    [McpServerTool(Name = "dm_debug_events"), Description("Read bounded DAP event summaries with sequence cursor, stopped/continued/terminated events and output.")]
    public Task<string> DebugEvents(string sessionId,long after=0,int limit=30,CancellationToken cancellationToken=default)=>workspace.Debugger.Events(sessionId,after,limit,cancellationToken);

    [McpServerTool(Name = "dm_debug_set_breakpoints"), Description("Replace all source line breakpoints for one workspace DM file. Empty lines removes them. Return adapter verification, not guaranteed runtime binding.")]
    public Task<string> DebugBreakpoints(string sessionId,string file,int[] lines,CancellationToken cancellationToken=default)=>workspace.Debugger.Breakpoints(sessionId,file,lines,cancellationToken);

    [McpServerTool(Name = "dm_debug_configure"), Description("Set runtime exception filter and send configurationDone after initialized event.")]
    public Task<string> DebugConfigure(string sessionId,bool breakOnRuntime=true,CancellationToken cancellationToken=default)=>workspace.Debugger.Configure(sessionId,breakOnRuntime,cancellationToken);

    [McpServerTool(Name = "dm_debug_threads"), Description("List debugger threads after configuration; DM sleeping stacks may appear as threads.")]
    public Task<string> DebugThreads(string sessionId,CancellationToken cancellationToken=default)=>workspace.Debugger.Threads(sessionId,cancellationToken);

    [McpServerTool(Name = "dm_debug_stack"), Description("Read stack frames for a thread at the current stopped epoch. Host-side pagination of adapter result.")]
    public Task<string> DebugStack(string sessionId,long epoch,long threadId,int offset=0,int limit=30,CancellationToken cancellationToken=default)=>workspace.Debugger.Stack(sessionId,epoch,threadId,offset,limit,cancellationToken);

    [McpServerTool(Name = "dm_debug_scopes"), Description("Read scopes of a stack frame at the current stopped epoch.")]
    public Task<string> DebugScopes(string sessionId,long epoch,long frameId,CancellationToken cancellationToken=default)=>workspace.Debugger.Scopes(sessionId,epoch,frameId,cancellationToken);

    [McpServerTool(Name = "dm_debug_variables"), Description("Read variable children from a DAP variablesReference at the current stopped epoch. Host-side pagination; no mutation or expression evaluation.")]
    public Task<string> DebugVariables(string sessionId,long epoch,long variablesReference,int offset=0,int limit=30,CancellationToken cancellationToken=default)=>workspace.Debugger.Variables(sessionId,epoch,variablesReference,offset,limit,cancellationToken);

    [McpServerTool(Name = "dm_debug_control"), Description("Allowlisted pause, continue, next, stepIn, stepOut actions. Resume or step requires current stop epoch; action may affect all DM threads.")]
    public Task<string> DebugControl(string sessionId,string action,long threadId=0,long? epoch=null,CancellationToken cancellationToken=default)=>workspace.Debugger.Control(sessionId,action,threadId,epoch,cancellationToken);

    [McpServerTool(Name = "dm_debug_close"), Description("Close owned adapter; request disconnect without terminating the externally managed debuggee.")]
    public Task<string> DebugClose(string sessionId,CancellationToken cancellationToken=default)=>workspace.Debugger.Close(sessionId,cancellationToken);

    [McpServerTool(Name = "dm_list_procedures"), Description("Inventory source-defined procedure groups with parsed bodies, by lexical owner scope and optional case-sensitive name substring. Excludes builtins; paginated per revision.")]
    public Task<string> ListProcedures(string scope="/",bool descendants=true,string query="",int offset=0,int limit=30,long? expectedRevision=null,CancellationToken cancellationToken=default)
        => workspace.Graph("procedure_inventory",scope,JsonSerializer.Serialize(new {query,status="all"}),descendants,offset,limit,cancellationToken,expectedRevision:expectedRevision);

    [McpServerTool(Name = "dm_profile_coverage"), Description("Compare cumulative profile call observations to current source-defined procedure groups. Counts observed, zero-call and absent names; no line/branch coverage or proof of artifact identity.")]
    public Task<string> ProfileCoverage(string file,string scope="/",bool descendants=true,string query="",string status="all",int offset=0,int limit=30,string? expectedSha256=null,long? expectedRevision=null,string timeMode="total",CancellationToken cancellationToken=default)
        => ProfileAnalysis.Coverage(workspace,file,scope,descendants,query,status,offset,limit,expectedSha256,expectedRevision,timeMode,cancellationToken);

    [McpServerTool(Name = "dm_profile_read"), Description("Read a workspace JSON export of cumulative BYOND procedure profiling (name/self/total/real/over/calls). Rank by self/total/real/over/calls/selfPerCall/totalPerCall; optional current-DME resolution of up to 16 page entries. No active profiling or average-mode imports.")]
    public Task<string> ProfileRead(string file,string sort="self",string query="",int offset=0,int limit=30,string? expectedSha256=null,string timeMode="total",bool resolve=false,long? expectedRevision=null,CancellationToken cancellationToken=default)
        => ProfileAnalysis.Read(workspace,file,sort,query,offset,limit,expectedSha256,timeMode,resolve,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_profile_compare"), Description("Compare cumulative BYOND procedure profile JSON exports by exact procedure name. Rank matched rows by signed delta. Optional paired capture durations normalize cumulative metrics per second. Missing procedures remain unknown, not zero.")]
    public Task<string> ProfileCompare(string baseline,string candidate,string sort="self",string query="",int offset=0,int limit=30,decimal? baselineDurationSeconds=null,decimal? candidateDurationSeconds=null,string? expectedBaselineSha256=null,string? expectedCandidateSha256=null,string timeMode="total",CancellationToken cancellationToken=default)
        => ProfileAnalysis.Compare(workspace,baseline,candidate,sort,query,offset,limit,baselineDurationSeconds,candidateDurationSeconds,expectedBaselineSha256,expectedCandidateSha256,timeMode,cancellationToken);

    [McpServerTool(Name = "dm_resolve_runtime_procedures"), Description("Resolve up to 16 absolute runtime procedure paths against current DME. Returns direct/inherited candidates and source locations, never guesses bare names or runtime override indices.")]
    public Task<string> ResolveRuntimeProcedures(string[] procedures,long? expectedRevision=null,CancellationToken cancellationToken=default)
    {
        if(procedures.Length>16||procedures.Any(p=>p.Length>1024))throw new ArgumentException("Provide at most 16 paths of at most 1024 characters.");
        return workspace.Graph("runtime_procs","",JsonSerializer.Serialize(procedures),false,0,100,cancellationToken,expectedRevision:expectedRevision);
    }

    [McpServerTool(Name = "dm_runtime_incidents"), Description("List recognized runtime error incidents in the retained managed-session logs, with same-stream stack candidates. Freeze through for paging; context is heuristic.")]
    public Task<string> RuntimeIncidentList(string sessionId,long after=0,long? through=null,int limit=20,CancellationToken cancellationToken=default)
        => workspace.Runtime.Incidents(sessionId,after,through,limit,cancellationToken);

    [McpServerTool(Name = "dm_runtime_analyze"), Description("Inspect a retained runtime incident by header sequence, including log context and current-DME semantic procedure candidates. Source revision comparison is not proof of artifact identity.")]
    public Task<string> RuntimeAnalyze(string sessionId,long sequence,long? through=null,long? expectedRevision=null,CancellationToken cancellationToken=default)
        => workspace.Runtime.Analyze(sessionId,sequence,through,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_debug_exception_info"), Description("Read DAP exceptionInfo for a thread at the current stopped epoch. Adapter support and exception context may vary.")]
    public Task<string> DebugExceptionInfo(string sessionId,long epoch,long threadId=0,CancellationToken cancellationToken=default)
        => workspace.Debugger.ExceptionInfo(sessionId,epoch,threadId,cancellationToken);

    [McpServerTool(Name = "dm_runtime_info"), Description("Inspect DreamDaemon configuration, permissions and optional explicit DMB launch plan without starting a process.")]
    public string RuntimeInfo(string file = "", int port = 0, string security = "safe")
        => workspace.Runtime.Info(file, port, security);

    [McpServerTool(Name = "dm_runtime_start"), Description("Start one managed DreamDaemon from an existing workspace DMB. Requires DM_MCP_ALLOW_RUNTIME=1. Requests loopback and invisible hosting. Trusted mode requires a separate environment opt-in. Optional expectedBuildId checks tracked source and DMB hashes before launch. Process start is not world readiness or proof of loaded bytes.")]
    public Task<string> RuntimeStart(string file = "", int port = 0, string security = "safe", string? expectedBuildId=null,CancellationToken cancellationToken = default)
        => workspace.Runtime.Start(file, port, security, cancellationToken,expectedBuildId);

    [McpServerTool(Name = "dm_runtime_status"), Description("Inspect the managed DreamDaemon state, PID, elapsed time, memory, CPU time and capture status. No arbitrary PID attachment.")]
    public Task<string> RuntimeStatus(CancellationToken cancellationToken = default)
        => workspace.Runtime.Status(cancellationToken);

    [McpServerTool(Name = "dm_runtime_stop"), Description("Force-stop only the DreamDaemon process tree launched by this MCP host. Optional expectedSession prevents stopping a replaced session. Not a graceful world shutdown.")]
    public Task<string> RuntimeStop(string? expectedSession = null, CancellationToken cancellationToken = default)
        => workspace.Runtime.Stop(expectedSession, cancellationToken);

    [McpServerTool(Name = "dm_runtime_restart"), Description("Force-stop and relaunch the last managed DreamDaemon plan; requires runtime permission. Retains the previous expectedBuildId guard unless a different tracked ID is supplied. New session ID and fresh log buffer.")]
    public Task<string> RuntimeRestart(string? expectedSession = null,string? expectedBuildId=null,CancellationToken cancellationToken = default)
        => workspace.Runtime.Restart(expectedSession, cancellationToken,expectedBuildId);

    [McpServerTool(Name = "dm_runtime_logs"), Description("Read bounded retained stdout/stderr using a sequence cursor. Optional session ID, stream and substring filters. Reports dropped log history.")]
    public Task<string> RuntimeLogs(long after = 0, int limit = 30, string stream = "all", string query = "", string? expectedSession = null, CancellationToken cancellationToken = default)
        => workspace.Runtime.Logs(after, limit, stream, query, expectedSession, false, cancellationToken);

    [McpServerTool(Name = "dm_runtime_errors"), Description("Find recognizable runtime error headers in retained stdout/stderr using sequence pagination. Best effort, not a complete error count or stack trace.")]
    public Task<string> RuntimeErrors(long after = 0, int limit = 30, string query = "", string? expectedSession = null, CancellationToken cancellationToken = default)
        => workspace.Runtime.Logs(after, limit, "all", query, expectedSession, true, cancellationToken);

    [McpServerTool(Name = "dm_build_info"), Description("Inspect detected project build backend, pinned dependency versions, supported profiles and the exact command without executing it.")]
    public string BuildInfo(string profile = "auto")
        => JsonSerializer.Serialize(ProjectBuild.Plan(workspace, profile));

    [McpServerTool(Name = "dm_test_info"), Description("List explicitly configured project test profiles and execution permission. No commands are executed or discovered from the workspace.")]
    public string TestInfo()=>workspace.Tests.Info();

    [McpServerTool(Name = "dm_run_tests"), Description("Run one operator-configured named test profile with fixed executable and arguments. Requires DM_MCP_ALLOW_TESTS=1. Bounded timeout and output, observed revision guard. No shell command supplied by the caller.")]
    public Task<string> RunTests(string profile,long? expectedRevision=null,CancellationToken cancellationToken=default)
        =>workspace.Tests.Run(profile,expectedRevision,cancellationToken);

    [McpServerTool(Name = "dm_validate_changes"), Description("Validate the current DM revision with parser or DreamChecker diagnostics, optional revision-journal and historical dependency context, and optional authorized compilation and configured test profile. One overall timeout; bounded evidence. No implicit DreamDaemon launch. Compilation requires DM_MCP_ALLOW_BUILD=1; tests require DM_MCP_ALLOW_TESTS=1; observed revision changes invalidate the report.")]
    public Task<string> ValidateChanges(string mode="check",long? afterRevision=null,long? expectedRevision=null,
        bool compile=false,string profile="auto",int limit=30,int timeoutSeconds=600,bool trackArtifact=false,string? testProfile=null,CancellationToken cancellationToken=default)
        =>ChangeValidation.Run(workspace,mode,afterRevision,expectedRevision,compile,profile,limit,timeoutSeconds,trackArtifact,testProfile,cancellationToken);

    [McpServerTool(Name = "dm_build_artifact_status"), Description("Compare the latest explicitly tracked direct DreamMaker build's DMB bytes and selected workspace source hashes against current contents. Session-local evidence only, not a complete compiler input attestation.")]
    public Task<string> BuildArtifactStatus(string? expectedBuildId=null,CancellationToken cancellationToken=default)
        =>workspace.Builds.Inspect(expectedBuildId,cancellationToken);

    [McpServerTool(Name = "dm_compile"), Description("Compile via the project build pipeline or BYOND directly. Profiles: auto, direct, dm, low-memory, full, tgui, test-hermetic, test-full-map. Requires DM_MCP_ALLOW_BUILD=1; trusted projects only. Does not launch a game server.")]
    public Task<string> Compile(int timeoutSeconds = 600, string profile = "auto", bool trackArtifact=false,CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD") != "1") throw new InvalidOperationException("Compilation disabled. Set DM_MCP_ALLOW_BUILD=1 explicitly.");
        return workspace.Builds.Compile(ProjectBuild.Plan(workspace,profile),timeoutSeconds,null,trackArtifact,cancellationToken);
    }
}
