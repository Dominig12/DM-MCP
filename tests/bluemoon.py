import json, os, queue, subprocess, sys, tempfile, threading, time
from pathlib import Path

root = Path(sys.argv[1]).resolve()
reference_cache = "--reference-cache" in sys.argv[3:]
native_navigation = "--native-navigation" in sys.argv[3:] or reference_cache
semantic_only = "--semantic-only" in sys.argv[3:] or native_navigation
compile_only = "--compile-only" in sys.argv[3:]
auto_dme = "--auto-dme" in sys.argv[3:]
expected_byond = next((arg.split("=", 1)[1] for arg in sys.argv[3:]
                       if arg.startswith("--expected-byond=")), "516.1689")
env = dict(os.environ, DM_MCP_ROOT=str(root), DM_MCP_DME="tgstation.dme", DM_MCP_ALLOW_BUILD="0" if semantic_only else "1")
if auto_dme:
    env.pop("DM_MCP_DME", None)
    env.pop("DM_MCP_CONFIG", None)
storage = tempfile.TemporaryDirectory(prefix="dm-mcp-bluemoon-cache-") if reference_cache else None
if storage is not None:
    env["DM_MCP_REFERENCE_CACHE_DIR"] = storage.name
if native_navigation:
    env.update(DM_MCP_NAVIGATION_BACKEND="native",DM_MCP_SEMANTIC_RESIDENCY="single")
else:
    env.update(DM_MCP_NAVIGATION_BACKEND="lsp",DM_MCP_SEMANTIC_RESIDENCY="dual")
p = subprocess.Popen([sys.argv[2]], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", env=env)
q = queue.Queue()
def reader():
    try:
        for line in p.stdout:
            q.put(json.loads(line))
    finally:
        q.put(None)
threading.Thread(target=reader, daemon=True).start()
def send(message):
    p.stdin.write(json.dumps(dict(jsonrpc="2.0", **message)) + "\n")
    p.stdin.flush()
def request(i, method, params, timeout=360):
    send(dict(id=i, method=method, params=params))
    while True:
        r = q.get(timeout=timeout)
        if r is None:
            raise RuntimeError("MCP server exited")
        if r.get("id") == i:
            assert "error" not in r, r
            return r["result"]
def call(i, name, args, timeout=360):
    r = request(i, "tools/call", dict(name=name, arguments=args), timeout)
    assert not r.get("isError"), r
    return json.loads(r["content"][0]["text"])
try:
    request(1, "initialize", dict(protocolVersion="2025-03-26", capabilities={}, clientInfo=dict(name="bluemoon-ci", version="1")))
    send(dict(method="notifications/initialized"))
    plan = call(2, "dm_build_info", {})
    assert plan["backend"] == "ss13" and plan["profile"] == "low-memory", plan
    assert plan["dependencies"]["BYOND"] == expected_byond, plan
    print("Build plan:", plan, flush=True)
    if not semantic_only:
        build = call(3, "dm_compile", dict(profile="low-memory", timeoutSeconds=1800), timeout=1860)
        Path("bluemoon-mcp-build.json").write_text(json.dumps(build, indent=2), encoding="utf-8")
        print(build["result"]["stdout"], flush=True)
        print(build["result"]["stderr"], flush=True)
        assert build["exitCode"] == 0, build
        assert (root / "tgstation.dmb").is_file() and (root / "tgstation.rsc").is_file()
    if native_navigation:
        found=call(40,"dm_search_symbols",dict(query="/datum/controller/subsystem",limit=10))
        assert found["backend"]=="native" and found["total"]>100,found
        tree=call(41,"dm_get_type",dict(path="/datum/controller/subsystem",limit=10))
        assert tree["backend"]=="native" and tree["pages"]["children"]["total"]>0,tree
        context=call(42,"dm_get_type_context",dict(path="/datum/controller/subsystem",limit=10))
        assert context["ancestry"][0]["path"]=="/datum/controller/subsystem",context
        assert call(43,"dm_get_type",dict(path="/datum/controller/subsystem",limit=10))==tree
        source_file=tree["location"]["file"]
        if auto_dme:
            config=call(400,"dm_get_project_config",{})
            assert config["selectedDme"]=="tgstation.dme",config
            print("BlueMoon automatic DME selection:",config,flush=True)
        relative_source=Path(source_file)
        if relative_source.is_absolute():
            relative_source=relative_source.relative_to(root)
        relative_source=relative_source.as_posix()
        needle="/datum/controller/subsystem"
        expected_lines=sum(needle in line for line in (root/relative_source).read_text(encoding="utf-8-sig").splitlines())
        survey=call(401,"dm_search_text",dict(patterns=[needle],include=[relative_source],mode="count",ignoreCase=False))
        assert survey["complete"] and survey["patternTotals"]==[expected_lines],survey
        print("BlueMoon source search parity:",relative_source,expected_lines,flush=True)
        doc=call(46,"dm_document_symbols",dict(file=source_file,limit=10))
        assert doc["backend"]=="native" and doc["total"]>0,doc
        print("BlueMoon native document annotations:",doc["annotationCount"],"symbols:",doc["total"],flush=True)
        status=call(44,"dm_index_status",{})
        assert status["graphStarts"]==1 and status["workerStarts"]==0 and status["graphCacheHits"]>=1,status
        perf=call(45,"dm_get_performance",{})
        assert perf["processes"]["languageServer"] is None and perf["processes"]["semanticWorker"]["workingSetBytes"]>0,perf
        print("BlueMoon native navigation performance:",perf["startup"],perf["processes"],flush=True)
        if reference_cache:
            started=time.perf_counter()
            captured=call(47,"dm_reference_cache_capture",dict(files=[source_file]))
            print("BlueMoon reference capture:",
                  {"rpcMs":(time.perf_counter()-started)*1000,**captured},flush=True)
            started=time.perf_counter()
            restored=call(48,"dm_reference_cache_validate",dict(expectedBundleId=captured["bundle"]["id"],restore=True))
            print("BlueMoon reference restoration:",
                  {"rpcMs":(time.perf_counter()-started)*1000,**restored},flush=True)
            assert restored["persistedRowsImported"] and restored["metrics"]["shardBuilds"]==0,restored
            page=call(49,"dm_export_reference_shard",dict(file=source_file,limit=1,expectedRevision=restored["revision"]))
            assert page["cacheHit"] and page["semanticReferenceIndex"]["restoredFiles"]==1,page
            assert page["uses"]["total"]==captured["bundle"]["shards"][0]["uses"],page
    if not compile_only and not native_navigation:
        found = call(4, "dm_search_symbols", dict(query="/datum/controller/subsystem", limit=10))
        assert found["total"] > 0, found
        tree = call(5, "dm_get_type", dict(path="/datum/controller/subsystem"))
        assert tree.get("name") and "procs" in tree and "pages" in tree, tree
        assert tree["pages"]["children"]["total"] > 0, tree["pages"]
        if tree["pages"]["children"]["nextOffset"] is not None:
            next_page = call(9, "dm_get_type", dict(path="/datum/controller/subsystem", childrenOffset=tree["pages"]["children"]["nextOffset"], expectedRevision=tree["revision"]))
            assert next_page["children"][0]["name"] != tree["children"][0]["name"], next_page["pages"]
        assert call(6, "dm_get_type", dict(path="/datum/controller/subsystem")) == tree
        status = call(7, "dm_index_status", {})
        assert status["workerStarts"] == 1 and status["cacheHits"] >= 1, status
        context = call(8, "dm_get_type_context", dict(path="/datum/controller/subsystem", limit=20))
        assert context["ancestry"][0]["path"] == "/datum/controller/subsystem", context
        assert context["members"]["total"] > 0, context
        proc = call(10, "dm_get_proc_context", dict(path="/datum/controller/subsystem", name="fire", limit=5))
        assert proc["implementations"]["total"] > 0, proc
        calls = call(11, "dm_get_callees", dict(path="/datum/controller/subsystem", name="fire", limit=10))
        assert "calls" in calls and "coverage" in calls, calls
        incoming = call(12, "dm_get_callers", dict(path="/datum/controller/subsystem", name="fire", limit=5))
        assert incoming["index"]["ready"] and incoming["index"]["scannedProcedures"] > 1000, incoming["index"]
        impact = call(13, "dm_get_change_impact", dict(path="/datum/controller/subsystem", name="fire", depth=2, maxAffected=10))
        assert impact["index"]["builds"] == 1 and impact["index"]["hits"] >= 1, impact["index"]
        stats = impact["index"]
        assert stats["source"]=="dreamchecker" and stats["callSites"]==stats["exactSites"]+stats["staticCandidateSites"],stats
        assert stats["callSites"]>0 and incoming["checkerRuns"]==impact["checkerRuns"]==1,impact
        print("BlueMoon DreamChecker reverse:",stats,"checkerElapsedMs:",impact["checkerElapsedMs"],flush=True)
        pp = call(14, "dm_preprocessor_info", {})
        assert pp["definitions"] > 1000 and pp["includeSites"] > 1000 and pp["macroUseSites"] > 1000, pp
        includes = call(15, "dm_get_includes", dict(file="tgstation.dme", direction="outgoing", limit=5))
        assert includes["includes"]["total"] > 1000, includes
        parsed = call(16, "dm_get_diagnostics", dict(mode="parse", limit=5))
        assert "summary" in parsed and not parsed["fatalParse"], parsed
        checked = call(17, "dm_get_diagnostics", dict(mode="check", limit=5, timeoutSeconds=900), timeout=960)
        assert checked["checkerRan"] and checked["checkerRuns"] == 1, checked
        again = call(18, "dm_get_diagnostics", dict(mode="check", severity="error", limit=5))
        assert again["checkerRuns"] == 1, again
        variables = call(19, "dm_list_variables", dict(path="/datum/controller/subsystem", query="wait", limit=10))
        assert variables["variables"]["total"] > 0, variables
        wait = call(20, "dm_get_var_context", dict(path="/datum/controller/subsystem", name="wait"))
        assert wait["declaration"] and wait["effective"]["state"] == "available", wait
        dispatch = call(21, "dm_get_dispatch_targets", dict(path="/datum/controller/subsystem", name="fire", limit=5))
        assert dispatch["targets"]["total"] > 1, dispatch
        maps = sorted((root / "_maps").rglob("*.dmm"))
        icons = sorted((root / "icons").rglob("*.dmi"))
        assert maps and icons
        map_info = call(22, "dm_get_map_info", dict(file=str(maps[0].relative_to(root)), limit=5))
        assert map_info["tileCount"] > 0, map_info
        tile = call(23, "dm_get_tile", dict(file=str(maps[0].relative_to(root)), x=1, y=1, limit=5))
        assert tile["objects"]["total"] > 0, tile
        icon_info = call(24, "dm_get_icon_states", dict(file=str(icons[0].relative_to(root)), limit=5))
        assert icon_info["bitmapWidth"] > 0, icon_info
        repeated = call(25, "dm_get_map_info", dict(file=str(maps[0].relative_to(root)), limit=5))
        assert repeated["cache"]["hit"], repeated
        refs = call(26, "dm_find_resource_references", dict(query=".dmi", limit=5))
        assert refs["index"]["sites"] > 1000 and refs["references"]["total"] > 0, refs
        validated = call(27, "dm_validate_map_types", dict(file=str(maps[0].relative_to(root)), limit=5))
        assert len(validated["types"]["items"]) > 0, validated
        deps = call(28, "dm_get_file_dependencies", dict(file="tgstation.dme", limit=5))
        assert deps["dependencies"]["total"] > 1000, deps
        inventory = call(29, "dm_list_project_files", dict(extension="dm", classifyIncludes=True, limit=5))
        assert inventory["files"]["total"] > 1000, inventory
        paths = call(30, "dm_validate_resource_paths", dict(query=".dmi", limit=5))
        assert paths["resources"]["total"] > 1000, paths
        perf = call(31, "dm_get_performance", {})
        assert perf["processes"]["semanticWorker"]["workingSetBytes"] > 0, perf
        assert perf["processes"]["resourceWorker"]["workingSetBytes"] > 0, perf
        import time as clock
        start=clock.perf_counter()
        first=call(32,"dm_get_file_dependencies",dict(file="tgstation.dme",limit=7))
        uncached_ms=(clock.perf_counter()-start)*1000
        start=clock.perf_counter()
        again=call(33,"dm_get_file_dependencies",dict(file="tgstation.dme",limit=7))
        cached_ms=(clock.perf_counter()-start)*1000
        assert first==again,again
        perf_after=call(34,"dm_get_performance",{})
        assert perf_after["cache"]["graphHits"]>perf["cache"]["graphHits"],perf_after
        print("BlueMoon dependency benchmark:",{"uncachedMs":uncached_ms,"cachedMs":cached_ms,"graphStartupMs":perf["startup"]["lastSemanticWorkerMs"]},flush=True)
        print("BlueMoon performance:", perf["startup"], perf["processes"], flush=True)
        print("BlueMoon inventory:", inventory["files"]["total"], "include dependencies:", deps["dependencies"]["total"], "DMI paths:", paths["resources"]["total"], flush=True)
        print("BlueMoon resource index:", refs["index"], flush=True)
        print("BlueMoon resources:", maps[0].name, map_info["tileCount"], icons[0].name, icon_info["stateCount"], flush=True)
        print("BlueMoon dispatch targets:", dispatch["targets"]["total"], "receiver types:", dispatch["receiverTypesExamined"], flush=True)
        print("BlueMoon variable context:", wait["effective"], flush=True)
        print("BlueMoon diagnostics:", checked["summary"], "checker ms:", checked["checkerElapsedMs"], flush=True)
        print("BlueMoon preprocessor:", pp, flush=True)
        print("BlueMoon reverse index:", stats, flush=True)
        print("BlueMoon semantic queries passed:", status, flush=True)
finally:
    p.stdin.close()
    try:
        p.wait(timeout=10)
    except subprocess.TimeoutExpired:
        p.terminate()
        try:
            p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            p.kill()
            p.wait(timeout=5)
    if storage is not None:
        storage.cleanup()
