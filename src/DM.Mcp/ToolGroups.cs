using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

internal static class ToolGroups
{
    private static readonly Dictionary<string,string[]> Groups=new(StringComparer.OrdinalIgnoreCase)
    {
        ["core"]=["dm_workspace_info","dm_get_project_config","dm_get_performance","dm_index_status","dm_refresh_index","dm_read_source","dm_search_text","dm_query_pipeline","dm_list_repository","dm_git_inspect"],
        ["dependencies"]=["dm_list_project_files","dm_get_file_dependencies","dm_get_index_changes","dm_get_index_change_impact","dm_get_semantic_fingerprint","dm_reference_cache_info","dm_reference_cache_capture","dm_reference_cache_validate","dm_reference_cache_plan","dm_snapshot_info","dm_snapshot_capture","dm_snapshot_compare","dm_preprocessor_info","dm_find_macros","dm_get_macro","dm_get_macro_dependencies","dm_find_macro_uses","dm_get_includes","dm_get_source_origin","dm_get_source_origins"],
        ["resources"]=["dm_get_map_info","dm_find_map_objects","dm_get_tile","dm_get_icon_states","dm_find_resource_references","dm_validate_map_types","dm_validate_resource_paths","dm_validate_icon_state"],
        ["build"]=["dm_get_diagnostics","dm_check_errors","dm_build_info","dm_compile","dm_validate_changes","dm_build_artifact_status","dm_test_info","dm_run_tests"],
        ["debug"]=["dm_debug_info","dm_debug_open","dm_debug_attach","dm_debug_status","dm_debug_events","dm_debug_set_breakpoints","dm_debug_configure","dm_debug_threads","dm_debug_stack","dm_debug_scopes","dm_debug_variables","dm_debug_control","dm_debug_close","dm_debug_exception_info"],
        ["runtime"]=["dm_resolve_runtime_procedures","dm_runtime_incidents","dm_runtime_analyze","dm_runtime_info","dm_runtime_start","dm_runtime_status","dm_runtime_stop","dm_runtime_restart","dm_runtime_logs","dm_runtime_errors"],
        ["profile"]=["dm_profile_coverage","dm_profile_read","dm_profile_compare"],
        ["semantic"]=["dm_search_symbols","dm_get_type","dm_get_var_context","dm_list_variables","dm_evaluate_constant","dm_get_type_context","dm_get_proc_context","dm_get_procedure_summary","dm_prepare_type_move","dm_prepare_type_move_text_plan","dm_prepare_type_move_patch","dm_apply_type_move_patch","dm_get_type_move_dependencies","dm_get_type_move_expressions","dm_get_type_move_constants","dm_get_type_move_map_references","dm_prepare_signature_change","dm_prepare_signature_patch","dm_apply_signature_patch","dm_get_control_flow","dm_get_dispatch_targets","dm_get_callees","dm_get_callers","dm_get_call_graph","dm_get_change_impact","dm_find_subtypes","dm_find_overrides","dm_document_symbols","dm_get_definition","dm_prepare_rename","dm_prepare_rename_patch","dm_validate_rename_patch","dm_apply_rename_patch","dm_apply_rename_transaction","dm_refactor_rollback","dm_refactor_recovery_status","dm_refactor_recovery_discard","dm_find_references","dm_find_symbol_references","dm_export_reference_shard","dm_hover","dm_find_implementations","dm_list_procedures"],
    };
    private static readonly HashSet<string> Declared=Groups.Values.SelectMany(names=>names).ToHashSet(StringComparer.Ordinal);
    internal static bool KnownOperation(string name)=>Declared.Contains(name);
    internal static string? ExplorationName(System.Text.Json.JsonElement name)
        =>name.ValueKind==System.Text.Json.JsonValueKind.String?Exploration.FirstOrDefault(op=>name.ValueEquals(op)):null;

    private static string[] Selection()
    {
        var raw=Environment.GetEnvironmentVariable("DM_MCP_TOOL_GROUPS");
        var selected=string.IsNullOrWhiteSpace(raw)?new[]{"all"}:raw.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if(selected.Length==0||selected.Any(n=>!n.Equals("all",StringComparison.OrdinalIgnoreCase)&&!Groups.ContainsKey(n)))
            throw new ArgumentException("DM_MCP_TOOL_GROUPS: use all or comma-separated "+string.Join(", ",Groups.Keys));
        return selected;
    }
    // Only these operations may be reached through dm_query. Never infer access from a
    // prefix, a group, a tool annotation or an operator's write permissions.
    private static readonly HashSet<string> Exploration = new(StringComparer.Ordinal)
    {
        "dm_workspace_info", "dm_get_project_config", "dm_get_performance", "dm_index_status",
        "dm_read_source", "dm_search_text", "dm_list_repository", "dm_query_pipeline",
        "dm_list_project_files", "dm_get_file_dependencies", "dm_get_index_changes",
        "dm_preprocessor_info", "dm_find_macros", "dm_get_macro", "dm_get_macro_dependencies",
        "dm_find_macro_uses", "dm_get_includes", "dm_get_source_origin", "dm_get_source_origins",
        "dm_get_map_info", "dm_find_map_objects", "dm_get_tile", "dm_get_icon_states",
        "dm_find_resource_references", "dm_validate_map_types", "dm_validate_icon_state",
        "dm_get_diagnostics", "dm_search_symbols", "dm_get_type", "dm_get_var_context",
        "dm_list_variables", "dm_evaluate_constant", "dm_get_type_context", "dm_get_proc_context",
        "dm_get_procedure_summary", "dm_get_control_flow", "dm_get_dispatch_targets",
        "dm_get_callees", "dm_get_callers", "dm_get_call_graph", "dm_get_change_impact",
        "dm_find_subtypes", "dm_find_overrides", "dm_document_symbols", "dm_get_definition",
        "dm_find_references", "dm_find_symbol_references", "dm_hover", "dm_find_implementations", "dm_list_procedures"
    };

    internal static string Mode { get; } = Environment.GetEnvironmentVariable("DM_MCP_TOOL_MODE")?.Trim().ToLowerInvariant() switch
    {
        null or "full" => "full",
        "explore" => "explore",
        _ => throw new ArgumentException("DM_MCP_TOOL_MODE must be full or explore.")
    };

    internal static object Info()
    {
        var selected=Selection();
        var all=selected.Contains("all",StringComparer.OrdinalIgnoreCase);
        return Groups.Select(g=>new {group=g.Key,tools=Mode=="explore"?g.Value.Count(Exploration.Contains):g.Value.Length,
            enabled=(all||g.Key=="core"||selected.Contains(g.Key,StringComparer.OrdinalIgnoreCase)) &&
                (Mode=="full"||g.Value.Any(Exploration.Contains))}).ToArray();
    }
    internal static void Register(IServiceCollection services)
    {
        var methods=typeof(DmTools).GetMethods(BindingFlags.Public|BindingFlags.Instance)
            .Select(m=>(method:m,attribute:m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(m=>m.attribute is not null).ToArray();
        var declared=Groups.Values.SelectMany(n=>n).ToArray();
        var actual=methods.Select(m=>m.attribute!.Name!).ToArray();
        if(declared.Length!=actual.Length||!declared.ToHashSet(StringComparer.Ordinal).SetEquals(actual))
            throw new InvalidOperationException("DM-MCP tool grouping must cover every tool exactly once.");
        var selected=Selection();
        var enabled=new HashSet<string>(Groups["core"],StringComparer.Ordinal);
        foreach(var group in selected)
        {
            if(group.Equals("all",StringComparison.OrdinalIgnoreCase))enabled.UnionWith(declared);
            else enabled.UnionWith(Groups[group]);
        }
        if(Mode=="explore")
        {
            if(!Exploration.IsSubsetOf(actual))throw new InvalidOperationException("Unknown exploration operation.");
            enabled.IntersectWith(Exploration);
            services.AddSingleton(provider=>
            {
                var workspace=provider.GetRequiredService<Workspace>();
                var target=new DmTools(workspace);
                var operations=methods.Where(m=>enabled.Contains(m.attribute!.Name!))
                    .ToDictionary(m=>m.attribute!.Name!,m=>McpServerTool.Create(m.method,target,new(){Services=provider}),StringComparer.Ordinal);
                return new ExploreTools(workspace,operations);
            });
            foreach(var method in typeof(ExploreTools).GetMethods(BindingFlags.Public|BindingFlags.Instance)
                .Where(m=>m.IsDefined(typeof(McpServerToolAttribute))))
                services.AddSingleton<McpServerTool>(provider=>McpServerTool.Create(method,
                    provider.GetRequiredService<ExploreTools>(),new(){Services=provider}));
            return;
        }
        foreach(var entry in methods.Where(m=>enabled.Contains(m.attribute!.Name!)))
        {
            var method=entry.method;
            services.AddSingleton<McpServerTool>(provider=>McpServerTool.Create(method,
                new DmTools(provider.GetRequiredService<Workspace>()),new(){Services=provider}));
        }
    }
}
