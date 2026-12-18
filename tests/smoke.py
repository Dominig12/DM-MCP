import json, os, queue, signal, subprocess, sys, threading, tempfile, shutil, time
from pathlib import Path

def kill_pid(pid):
    if os.name=="nt":
        subprocess.run(["taskkill","/F","/PID",str(pid)],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True)
    else:
        os.kill(pid,signal.SIGKILL)

temp = tempfile.TemporaryDirectory()
root = Path(temp.name) / "fixture"
shutil.copytree(Path(__file__).resolve().parent / "fixture", root)
import struct, zlib
def chunk(tag, data):
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff)
description = b'# BEGIN DMI\nversion = 4.0\n\twidth = 1\n\theight = 1\nstate = "idle"\n\tdirs = 4\n\tframes = 1\nstate = "run"\n\tdirs = 1\n\tframes = 2\n\tdelay = 1,2\n\tmovement = 1\nstate = "idle"\n\tdirs = 1\n\tframes = 1\n# END DMI\n'
png = b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack(">IIBBBBB", 4, 2, 8, 6, 0, 0, 0))
png += chunk(b'tEXt', b'Description\0' + description)
png += chunk(b'IDAT', zlib.compress((b'\0' + b'\0'*16)*2)) + chunk(b'IEND', b'')
(root / "probe.dmi").write_bytes(png)
config_file = Path(temp.name) / "dm-mcp.json"
config_file.write_text(json.dumps(dict(root="fixture", dme="probe.dme", maxIndexAgeSeconds=900, editSettleMilliseconds=80, defaultBuildProfile="auto")), encoding="utf-8")
env = dict(os.environ, DM_MCP_CONFIG=str(config_file), DM_MCP_INDEX_MAX_AGE_SECONDS="600", DM_MCP_TOOL_GROUPS="all", DM_MCP_NAVIGATION_BACKEND="lsp", DM_MCP_SEMANTIC_RESIDENCY="dual")
for key in ("DM_MCP_ROOT","DM_MCP_DME","DM_MCP_EDIT_SETTLE_MS","DM_MCP_BUILD_PROFILE","DM_MCP_ALLOW_BUILD","DM_MCP_ALLOW_RUNTIME","DM_MCP_ALLOW_TRUSTED_RUNTIME","DM_MCP_ALLOW_DEBUG","DM_MCP_DEBUG_PORT","DM_MCP_ALLOW_REFACTOR_WRITE"):
    env.pop(key, None)
test_config=Path(temp.name)/"test-profiles.json"
test_config.write_text(json.dumps({"profiles":[
    {"name":"pass","executable":str(Path(sys.executable).absolute()),"arguments":["-c","print('DM_MCP_TEST_PASSED')"],"timeoutSeconds":20},
    {"name":"fail","executable":str(Path(sys.executable).absolute()),"arguments":["-c","import sys; sys.exit(7)"],"timeoutSeconds":20},
    {"name":"timeout","executable":str(Path(sys.executable).absolute()),"arguments":["-c","import time; time.sleep(60)"],"timeoutSeconds":1}
]}),encoding="utf-8")
env.update(DM_MCP_TEST_CONFIG=str(test_config),DM_MCP_ALLOW_TESTS="1")
p = subprocess.Popen(sys.argv[1:], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", env=env)
q = queue.Queue()
def reader():
    for line in p.stdout:
        q.put(json.loads(line))
threading.Thread(target=reader, daemon=True).start()
def send(message):
    p.stdin.write(json.dumps(dict(jsonrpc="2.0", **message)) + "\n")
    p.stdin.flush()
def request(i, method, params):
    send(dict(id=i, method=method, params=params))
    while True:
        r = q.get(timeout=90)
        if r.get("id") == i:
            assert "error" not in r, r
            return r["result"]
def call(i, name, args):
    r = request(i, "tools/call", dict(name=name, arguments=args))
    assert not r.get("isError"), r
    return json.loads(r["content"][0]["text"])
try:
    request(1, "initialize", dict(protocolVersion="2025-03-26", capabilities={}, clientInfo=dict(name="smoke", version="1")))
    send(dict(method="notifications/initialized"))
    tools = request(2, "tools/list", {})["tools"]
    names = {t["name"] for t in tools}
    assert {"dm_get_ssa","dm_get_reaching_definitions","dm_get_interprocedural_flow"}.isdisjoint(names),names
    assert {"dm_get_data_flow","dm_get_dominators","dm_get_virtual_callers"}.isdisjoint(names),names
    assert len(names)==116,names
    assert {"dm_search_symbols", "dm_get_type", "dm_find_references", "dm_check_errors", "dm_compile"} <= names, names
    info = call(3, "dm_workspace_info", {})
    assert "probe.dme" in info["environments"], info
    assert call(319,"dm_build_artifact_status",{})["status"]=="no_observed_build"
    runtime = call(320, "dm_runtime_info", {})
    assert not runtime["enabled"] and not runtime["trustedEnabled"], runtime
    assert call(321, "dm_runtime_status", {})["state"] == "idle"
    denied_runtime = request(322, "tools/call", dict(name="dm_runtime_start", arguments={}))
    assert denied_runtime.get("isError"), denied_runtime
    assert not call(323,"dm_debug_info",{})["enabled"]
    denied_debug=request(324,"tools/call",dict(name="dm_debug_open",arguments={}))
    assert denied_debug.get("isError"),denied_debug
    config = call(310, "dm_get_project_config", {})
    assert Path(config["root"]).samefile(root) and config["selectedDme"] == "probe.dme", config
    assert config["maxIndexAgeSeconds"] == 600 and config["editSettleMilliseconds"] == 80 and config["defaultBuildProfile"] == "auto", config
    before = call(311, "dm_get_performance", {})
    assert before["processes"]["host"]["pid"] == p.pid, before
    assert before["processes"]["semanticWorker"] is None and before["processes"]["languageServer"] is None, before
    # Repository intelligence is independent of the native worker.
    (root/"survey").mkdir()
    (root/"survey"/"a.dm").write_text("needle needle\nneedle\nother\n",encoding="utf-8")
    (root/"survey"/"b.dm").write_text("other\nneedle\n",encoding="utf-8")
    (root/"survey"/"notes.md").write_text("Кириллица\nneedle\n",encoding="utf-8")
    (root/"survey"/"build.yaml").write_text("needle: true\n",encoding="utf-8")
    (root/"survey"/"binary.dat").write_bytes(b"needle\x00")
    inventory=call(1700,"dm_list_repository",dict(include=["survey/**/*"],groupBy="directory"))
    assert inventory["filesMatched"]==5 and inventory["entries"]["items"][0]["files"]==5,inventory
    survey=call(1701,"dm_search_text",dict(patterns=["needle","other"],include=["survey/**/*.dm"],groupBy="file"))
    assert survey["patternTotals"]==[3,2] and survey["complete"],survey
    assert survey["results"]["items"][0]=={"path":"survey/a.dm","pattern":0,"count":2},survey
    grouped=call(1702,"dm_search_text",dict(patterns=["needle"],include=["survey/**/*"],exclude=["**/*.dat"],groupBy="topDirectory"))
    assert grouped["patternTotals"]==[5] and grouped["complete"],grouped
    matched=call(1703,"dm_search_text",dict(patterns=["needle"],include=["survey/notes.md"],mode="matches",context=1))
    row=matched["results"]["items"][0]
    assert row["line"]==2 and row["before"]==["Кириллица"],matched
    binary=call(1704,"dm_search_text",dict(patterns=["needle"],include=["survey/*.dat"]))
    assert binary["skippedText"]==1 and not binary["complete"] and binary["countsAreLowerBounds"],binary
    assert "lower bounds" in binary["warning"] and "zero matches" in binary["warning"],binary
    (root/"survey"/"generated").mkdir()
    (root/"survey"/"generated"/"ignore.dm").write_text("needle\n",encoding="utf-8")
    pruned=call(1790,"dm_list_repository",dict(include=["survey/**/*"],exclude=["survey/generated/**"]))
    assert pruned["complete"] and pruned["filesMatched"]==5 and pruned["skipped"]>=1,pruned
    shutil.rmtree(root/"survey"/"generated")
    page=call(1710,"dm_search_text",dict(patterns=["needle","other"],include=["survey/**/*.dm"],limit=1,offset=1))
    assert page["results"]["items"]==survey["results"]["items"][1:2] and page["patternTotals"]==survey["patternTotals"],page
    range_args=dict(patterns=["needle","other"],include=["survey/**/*.dm"],mode="ranges",rangeBefore=1,rangeAfter=1)
    ranges=call(1770,"dm_search_text",range_args)
    assert ranges["complete"] and ranges["patternTotals"]==survey["patternTotals"],ranges
    assert ranges["results"]["total"]==5 and ranges["results"]["representedMatches"]==5 and ranges["results"]["nextOffset"] is None,ranges
    assert len(ranges["results"]["items"])==2,ranges
    first_range=ranges["results"]["items"][0]
    assert first_range["file"]=="survey/a.dm" and first_range["startLine"]==1 and first_range["endLine"]==3,first_range
    assert first_range["lines"]==["needle needle","needle","other"],first_range
    assert first_range["matches"]==[dict(line=1,pattern=0),dict(line=2,pattern=0),dict(line=3,pattern=1)],first_range
    range_page=call(1771,"dm_search_text",dict(range_args,limit=2))
    assert range_page["results"]["representedMatches"]==2 and range_page["results"]["nextOffset"]==2,range_page
    range_next=call(1772,"dm_search_text",dict(range_args,offset=2))
    assert range_next["results"]["representedMatches"]==3 and range_next["results"]["items"][0]["matches"]==[dict(line=3,pattern=1)],range_next
    overlapping=call(1773,"dm_search_text",dict(patterns=["needle","need"],include=["survey/a.dm"],mode="ranges",rangeBefore=0,rangeAfter=0))
    assert overlapping["results"]["representedMatches"]==4 and len(overlapping["results"]["items"])==1,overlapping
    unicode_range=call(1774,"dm_search_text",dict(patterns=["needle"],include=["survey/notes.md"],mode="ranges",rangeBefore=1))
    assert unicode_range["results"]["items"][0]["lines"]==["Кириллица","needle"],unicode_range
    no_ranges=call(1775,"dm_search_text",dict(range_args,patterns=["nonexistent"]))
    assert no_ranges["results"]["total"]==0 and no_ranges["results"]["items"]==[] and not no_ranges["results"]["oversizedItem"],no_ranges
    invalid_window=request(1776,"tools/call",dict(name="dm_search_text",arguments=dict(range_args,rangeAfter=101)))
    assert invalid_window.get("isError") and "rangeBefore and rangeAfter" in invalid_window["content"][0]["text"],invalid_window
    (root/"survey"/"many.txt").write_text(("hit\n\n")*20,encoding="utf-8")
    capped=call(1777,"dm_search_text",dict(patterns=["hit"],include=["survey/many.txt"],mode="ranges",rangeBefore=0,rangeAfter=0))
    assert capped["results"]["total"]==20 and capped["results"]["representedMatches"]==16 and capped["results"]["nextOffset"]==16,capped
    (root/"survey"/"many.txt").unlink()
    (root/"survey"/"huge.txt").write_text(("x"*4000+"\n")*30+"hit\n",encoding="utf-8")
    huge_range=call(1778,"dm_search_text",dict(patterns=["hit"],include=["survey/huge.txt"],mode="ranges",rangeBefore=30))
    assert huge_range["complete"] and huge_range["results"]["oversizedItem"] and huge_range["results"]["representedMatches"]==0,huge_range
    (root/"survey"/"huge.txt").unlink()
    pipeline_steps=[
        dict(id="files",operation="list",include=["survey/**/*.dm"],limit=10),
        dict(id="hits",operation="search",from_="files",patterns=["needle"],mode="matches",limit=10),
        dict(id="source",operation="read",from_="hits",before=0,count=1)]
    for step in pipeline_steps:
        if "from_" in step:step["from"]=step.pop("from_")
    pipeline=call(1780,"dm_query_pipeline",dict(steps=pipeline_steps))
    assert pipeline["status"]=="ok" and pipeline["coverageComplete"] and pipeline["bytesRead"]>0,pipeline
    assert len(pipeline["steps"])==3 and "result" not in pipeline["steps"][0] and "result" not in pipeline["steps"][1],pipeline
    assert pipeline["steps"][1]["inputsUsed"]==2 and pipeline["steps"][2]["inputsUsed"]==3,pipeline
    sections=pipeline["steps"][2]["result"]["sections"]
    assert [(s["file"],s["startLine"]) for s in sections]==[("survey/a.dm",1),("survey/a.dm",2),("survey/b.dm",2)],pipeline
    assert sections[0]["lines"][0]["text"]=="needle needle",pipeline
    scoped=call(1781,"dm_query_pipeline",dict(steps=[
        dict(id="files",operation="list",include=["survey/**/*.dm"],limit=1,emit=True),
        dict(id="hits",operation="search",**{"from":"files"},patterns=["needle"],mode="count")]))
    assert scoped["status"]=="ok" and not scoped["coverageComplete"] and scoped["steps"][1]["sourceLimited"],scoped
    assert scoped["steps"][1]["result"]["patternTotals"]==[2] and scoped["warning"] and scoped["steps"][1]["warning"] and scoped["steps"][1]["countsAreLowerBounds"],scoped
    empty=call(1782,"dm_query_pipeline",dict(steps=[
        dict(id="files",operation="list",include=["no-such-folder/**/*"]),
        dict(id="hits",operation="search",**{"from":"files"},patterns=["needle"]),
        dict(id="read",operation="read",**{"from":"hits"})]))
    assert empty["status"]=="ok" and empty["steps"][1]["inputsUsed"]==0 and empty["steps"][2]["result"]["sections"]==[],empty
    limited=call(1783,"dm_query_pipeline",dict(steps=[
        dict(id="hits",operation="search",include=["survey/**/*.dm"],patterns=["needle"],mode="matches"),
        dict(id="read",operation="read",**{"from":"hits"},maxInputs=1)]))
    assert limited["steps"][1]["inputsTruncated"] and not limited["coverageComplete"],limited
    chained=call(1784,"dm_query_pipeline",dict(steps=[
        dict(id="read",operation="read",ranges=[dict(file="survey/b.dm",startLine=1,count=1)]),
        dict(id="search",operation="search",**{"from":"read"},patterns=["needle"],mode="count")]))
    assert chained["steps"][1]["result"]["patternTotals"]==[1],chained
    default_scope=call(1791,"dm_query_pipeline",dict(steps=[dict(id="hits",operation="search",patterns=["Кириллица"])]))
    default_result=default_scope["steps"][0]["result"]
    assert default_result["effectiveInclude"]==["**/*.dm"] and all(row["file"].endswith(".dm") for row in default_result["results"]["items"]),default_scope
    text_chain=call(1792,"dm_query_pipeline",dict(steps=[
        dict(id="hits",operation="search",include=["survey/notes.md"],patterns=["needle"]),
        dict(id="read",operation="read",**{"from":"hits"},before=1,count=2,format="text",emit=True),
        dict(id="again",operation="search",**{"from":"read"},patterns=["Кириллица"],mode="count")]))
    text_result=text_chain["steps"][1]["result"]
    assert text_chain["coverageComplete"] and text_result["format"]=="text" and "1: Кириллица" in text_result["text"],text_chain
    assert text_chain["steps"][2]["result"]["patternTotals"]==[1],text_chain
    partial=call(1793,"dm_query_pipeline",dict(steps=[dict(id="hits",operation="search",include=["survey/*.dat"],patterns=["never"])]))
    assert not partial["coverageComplete"] and partial["warning"] and partial["steps"][0]["result"]["patternTotals"]==[0],partial
    all_scope=call(1794,"dm_query_pipeline",dict(steps=[dict(id="hits",operation="search",include=["**/*"],patterns=["Кириллица"])]))
    assert all_scope["steps"][0]["result"]["effectiveInclude"]==["**/*"] and any(row["file"]=="survey/notes.md" for row in all_scope["steps"][0]["result"]["results"]["items"]),all_scope
    for invalid_steps in [
        [dict(id="x",operation="search",**{"from":"future"},patterns=["needle"])],
        [dict(id="x",operation="compile")],
        [dict(id="x",operation="list"),dict(id="x",operation="read",**{"from":"x"})],
        [dict(id="x",operation="list",groupBy="directory"),dict(id="y",operation="read",**{"from":"x"})],
        [dict(id="x",operation="list"),dict(id="y",operation="search",patterns=["needle"])],
        [dict(id="x",operation="list"),dict(id="y",operation="search",**{"from":"x"},patterns=["needle"],include=["**/*"])]]:
        rejected_pipeline=request(1785,"tools/call",dict(name="dm_query_pipeline",arguments=dict(steps=invalid_steps)))
        assert rejected_pipeline.get("isError"),rejected_pipeline
    denied_path=call(1786,"dm_query_pipeline",dict(steps=[dict(id="read",operation="read",ranges=[dict(file="../dm-mcp.json")])]))
    assert denied_path["status"]=="error" and not denied_path["coverageComplete"],denied_path
    bad_regex=request(1711,"tools/call",dict(name="dm_search_text",arguments=dict(patterns=["needle","["])))
    assert bad_regex.get("isError") and "patterns[1]" in bad_regex["content"][0]["text"] and "offset" in bad_regex["content"][0]["text"],bad_regex
    bad_format=request(1795,"tools/call",dict(name="dm_query_pipeline",arguments=dict(steps=[
        dict(id="read",operation="read",ranges=[dict(file="survey/b.dm")],format="xml")])))
    assert bad_format.get("isError") and "format must be text or json" in bad_format["content"][0]["text"],bad_format
    pipeline_regex=call(1796,"dm_query_pipeline",dict(steps=[dict(id="bad",operation="search",patterns=["["])]))
    assert pipeline_regex["status"]=="error" and "patterns[0]" in pipeline_regex["steps"][0]["error"],pipeline_regex
    if os.name!="nt":
        (root/"survey"/"outside.md").symlink_to(config_file)
        linked=request(1712,"tools/call",dict(name="dm_read_source",arguments=dict(file="survey/outside.md")))
        assert linked.get("isError"),linked
        skipped=call(1713,"dm_list_repository",dict(include=["survey/**/*.md"]))
        assert skipped["filesMatched"]==1 and skipped["skipped"]>=1,skipped
        (root/"survey"/"outside.md").unlink()
    raw=request(1705,"tools/call",dict(name="dm_read_source",arguments=dict(ranges=[dict(file="survey/notes.md",startLine=1,count=1),dict(file="survey/b.dm",startLine=2,count=1)])))
    assert not raw.get("isError") and "Кириллица" in raw["content"][0]["text"] and "2: needle" in raw["content"][0]["text"],raw
    source=call(4,"dm_read_source",dict(file="probe.dm",format="json"))
    assert "dm_mcp_probe" in source["sections"][0]["lines"][0]["text"],source
    rejected=request(1706,"tools/call",dict(name="dm_read_source",arguments=dict(file="../dm-mcp.json")))
    assert rejected.get("isError"),rejected
    if shutil.which("git"):
        subprocess.run(["git","init","-q",str(root)],check=True)
        subprocess.run(["git","-C",str(root),"add","survey/notes.md"],check=True)
        git_status=call(1707,"dm_git_inspect",{})
        assert git_status["exitCode"]==0 and "survey/notes.md" in git_status["stdout"],git_status
        git_diff=call(1708,"dm_git_inspect",dict(operation="diff",staged=True,file="survey/notes.md"))
        assert git_diff["exitCode"]==0 and "+needle" in git_diff["stdout"],git_diff
    shutil.rmtree(root/"survey")
    after_survey=call(1709,"dm_get_performance",{})
    assert after_survey["processes"]["semanticWorker"] is None and after_survey["processes"]["languageServer"] is None,after_survey
    cold_constant=call(1797,"dm_evaluate_constant",dict(expression="(1 << 5) | (1 << 8)"))
    assert cold_constant["evaluated"] and cold_constant["value"]["data"]["value"]==288,cold_constant
    cold_perf=call(1798,"dm_get_performance",{})
    assert cold_perf["processes"]["semanticWorker"] is None and cold_perf["processes"]["languageServer"] is None,cold_perf
    assert cold_perf["startup"]["semanticWorkerStarts"]==0 and cold_perf["startup"]["resourceWorkerStarts"]==1,cold_perf
    assert cold_perf["processes"]["resourceWorker"]["pid"]>0,cold_perf
    repeated=call(1799,"dm_evaluate_constant",dict(expression="1+2*3<<1"))
    assert repeated["value"]["data"]["value"]==14 and call(1800,"dm_index_status",{})["resourceStarts"]==1,repeated
    result = call(5, "dm_search_symbols", dict(query="dm_mcp_probe"))
    assert result["total"] > 0, result
    tree = call(6, "dm_get_type", dict(path="/datum/dm_mcp_probe"))
    assert any(v["name"] == "value" for v in tree["vars"]), tree
    status = call(60, "dm_index_status", {})
    assert status["workerStarts"] == 1 and not status["dirty"], status
    assert status["semanticRequests"] == 2, status
    assert status["cacheEntries"] == 2 and status["cacheBackend"]=="MemoryCache", status
    assert 2*15625<=status["cacheChargedChars"]<=2_000_000,status
    again = call(66, "dm_get_type", dict(path="/datum/dm_mcp_probe"))
    assert again == tree
    assert call(67, "dm_index_status", {})["cacheHits"] == 1
    perf = call(312, "dm_get_performance", {})
    ops = {v["operation"]:v for v in perf["operations"]}
    assert perf["processes"]["languageServer"]["workingSetBytes"] > 0, perf
    assert perf["startup"]["languageServerStarts"] == 1 and perf["startup"]["lastLanguageServerMs"] > 0, perf
    assert ops["lsp/experimental/dreammaker/objectTree2"]["completed"] == 2, perf
    plan = call(68, "dm_build_info", {})
    assert plan["backend"] == "dreammaker" and plan["profile"] == "direct", plan
    assert not plan["enabled"], plan
    source_file = root / "probe.dm"
    with source_file.open("a", encoding="utf-8") as f:
        f.write("\n/datum/dm_mcp_added\n    var/added_value = 2\n")
    for i in range(50):
        status = call(100+i, "dm_index_status", {})
        if status["dirty"]:
            break
        time.sleep(0.1)
    assert status["dirty"], status
    updated = call(61, "dm_get_type", dict(path="/datum/dm_mcp_added"))
    assert any(v["name"] == "added_value" for v in updated["vars"]), updated
    assert call(69, "dm_index_status", {})["cacheEntries"] == 1
    status = call(62, "dm_index_status", {})
    assert status["workerStarts"] >= 2 and not status["dirty"], status
    before = status["workerStarts"]
    refreshed = call(63, "dm_refresh_index", {})
    assert refreshed["dirty"] and refreshed["workerPid"] is None, refreshed
    result = call(64, "dm_search_symbols", dict(query="dm_mcp_added"))
    assert result["total"] > 0, result
    assert call(65, "dm_index_status", {})["workerStarts"] == before + 1
    context = call(80, "dm_get_type_context", dict(path="/datum/dm_mcp_reparented", limit=100))
    assert context["ancestry"][1]["path"] == "/datum/dm_mcp_probe", context
    assert context["ancestry"][0]["parentPath"] == "/datum", context
    assert context["symbolId"] and all(v["symbolId"] for v in context["ancestry"]), context
    assert any(v["name"] == "value" and v["owner"] == "/datum/dm_mcp_probe" for v in context["members"]["items"]), context
    assert any(v["name"] == "probe_action" and v["owner"] == "/datum/dm_mcp_reparented" for v in context["members"]["items"]), context
    assert next(v for v in context["members"]["items"] if v["name"] == "value")["symbolId"], context
    assert next(v for v in context["members"]["items"] if v["name"] == "probe_action")["symbolId"], context
    subtypes = call(81, "dm_find_subtypes", dict(path="/datum/dm_mcp_probe"))
    assert [v["path"] for v in subtypes["matches"]["items"]] == ["/datum/dm_mcp_reparented"], subtypes
    assert subtypes["symbolId"] and all(v["symbolId"] for v in subtypes["matches"]["items"]), subtypes
    overrides = call(82, "dm_find_overrides", dict(path="/datum/dm_mcp_probe", name="probe_action"))
    assert [v["owner"] for v in overrides["matches"]["items"]] == ["/datum/dm_mcp_reparented"], overrides
    assert overrides["symbolId"] and all(v["symbolId"] for v in overrides["matches"]["items"]), overrides
    assert call(83, "dm_index_status", {})["graphStarts"] == 1
    call(84, "dm_refresh_index", {})
    assert call(85, "dm_index_status", {})["graphDirty"]
    assert call(86, "dm_get_type_context", dict(path="/datum/dm_mcp_reparented"))["ancestry"][1]["path"] == "/datum/dm_mcp_probe"
    assert call(87, "dm_index_status", {})["graphStarts"] == 2
    proc = call(88, "dm_get_proc_context", dict(path="/datum/dm_mcp_reparented", name="probe_action"))
    chain = proc["implementations"]["items"]
    assert proc["effectiveOwner"] == "/datum/dm_mcp_reparented", proc
    assert proc["symbolId"] and all(v["symbolId"] for v in chain), proc
    assert [v["owner"] for v in chain] == ["/datum/dm_mcp_reparented", "/datum/dm_mcp_reparented", "/datum/dm_mcp_probe"], proc
    assert chain[0]["parameters"][0]["name"] == "amount" and chain[0]["parameters"][0]["hasDefault"], proc
    assert chain[0]["parentTarget"]["definitionIndex"] == chain[1]["definitionIndex"], proc
    assert chain[1]["parentTarget"]["owner"] == "/datum/dm_mcp_probe", proc
    assert call(89, "dm_get_proc_context", dict(path="/datum/dm_mcp_reparented", name="probe_action", offset=1, limit=1))["implementations"]["items"] == [chain[1]]
    calls = call(200, "dm_get_callees", dict(path="/datum/dm_mcp_call_probe", name="entry"))["calls"]["items"]
    assert any(v["kind"] == "unqualified" and v["target"]["name"] == "helper" and v["resolution"] == "static_candidate" for v in calls), calls
    assert any(v["kind"] == "global" and v["target"]["owner"] == "/" and v["resolution"] == "exact" for v in calls), calls
    assert any(v["kind"] == "member" and v["target"] is None for v in calls), calls
    assert any(v["kind"] == "dynamic" and v["target"] is None for v in calls), calls
    parent_calls = call(201, "dm_get_callees", dict(path="/datum/dm_mcp_reparented", name="probe_action"))["calls"]["items"]
    assert any(v["kind"] == "parent" and v["target"]["owner"] == "/datum/dm_mcp_reparented" and v["target"]["definitionIndex"] == 0 for v in parent_calls), parent_calls
    callers = call(202, "dm_get_callers", dict(path="/datum/dm_mcp_call_probe", name="helper"))
    assert callers["source"]=="dreamchecker" and callers["checkerRuns"]==1 and not callers["complete"],callers
    assert any(v["source"]["name"]=="entry" and v["target"]["name"]=="helper" for v in callers["calls"]["items"]),callers
    assert callers["revision"] > 0 and callers["procedure"]["symbolId"], callers
    candidates = call(203, "dm_get_callers", dict(path="/datum/dm_mcp_call_probe", name="helper", includeUnresolved=True))
    assert candidates["calls"]==callers["calls"] and candidates["syntaxCalls"]["total"]==4,candidates
    assert len([v for v in candidates["syntaxCalls"]["items"] if v["target"] is not None])==3,candidates
    assert any(v["target"] is None for v in candidates["syntaxCalls"]["items"]),candidates
    assert callers["index"]["builds"] == candidates["index"]["builds"] == 1, candidates
    assert candidates["index"]["hits"] == callers["index"]["hits"] + 1, candidates
    assert callers["index"]["callSites"] > 0, callers
    idx = callers["index"]
    assert idx["callSites"] == idx["exactSites"] + idx["staticCandidateSites"],idx
    syntax_idx=candidates["syntaxIndex"]
    assert syntax_idx["source"]=="syntax" and syntax_idx["callSites"]==syntax_idx["exactSites"]+syntax_idx["staticCandidateSites"]+syntax_idx["unresolvedSites"],syntax_idx
    assert syntax_idx["typedMemberSites"]>0 and syntax_idx["receiverTypes"]>0,syntax_idx
    assert any(v["kind"]=="member" and v["receiverType"]=="/datum/dm_mcp_call_probe" for v in candidates["syntaxCalls"]["items"]),candidates
    caller_page = call(205, "dm_get_callers", dict(path="/datum/dm_mcp_call_probe", name="helper", offset=1, limit=1, expectedRevision=callers["revision"]))
    assert caller_page["calls"]["items"] == callers["calls"]["items"][1:2], caller_page
    impact = call(206, "dm_get_change_impact", dict(path="/datum/dm_mcp_call_probe", name="helper", depth=3))
    affected = {v["procedure"]["name"]: v for v in impact["impact"]["affected"]}
    assert affected["entry"]["distance"] == 1 and affected["top_entry"]["distance"] == 2, impact
    assert affected["top_entry"]["witnessResolution"] == "static_candidate", impact
    assert impact["source"]=="dreamchecker" and impact["checkerRuns"]==1 and impact["impact"]["unknownTargetsPossible"],impact
    assert "unresolvedSameNameSites" not in impact["impact"],impact
    assert impact["index"]["builds"] == 1, impact
    exact = call(207, "dm_get_change_impact", dict(path="/datum/dm_mcp_call_probe", name="helper", includeStaticCandidates=False))
    assert all(v["witnessResolution"]=="exact" for v in exact["impact"]["affected"]),exact
    global_impact = call(208, "dm_get_change_impact", dict(path="/", name="dm_mcp_global_helper", includeStaticCandidates=False))
    assert any(v["procedure"]["name"] == "dm_mcp_global_caller" and v["witnessResolution"] == "exact" for v in global_impact["impact"]["affected"]), global_impact
    bounded = call(209, "dm_get_change_impact", dict(path="/datum/dm_mcp_call_probe", name="helper", depth=3, maxAffected=1))
    assert len(bounded["impact"]["affected"]) == 1 and bounded["impact"]["truncated"], bounded
    graph = call(204, "dm_get_call_graph", dict(path="/datum/dm_mcp_call_probe", name="entry", depth=3))
    assert graph["source"]=="dreamchecker" and graph["checkerRuns"]==1 and not graph["complete"],graph
    assert {"entry","helper"} <= {v["name"] for v in graph["nodes"]} and not graph["truncated"],graph
    assert all(v["source"]["symbolId"] for v in graph["edges"]),graph
    call(210, "dm_refresh_index", {})
    rebuilt = call(211, "dm_get_callers", dict(path="/datum/dm_mcp_call_probe", name="helper"))
    assert rebuilt["index"]["builds"] == 1 and rebuilt["index"]["hits"] == 0, rebuilt
    assert rebuilt["calls"]["items"] == callers["calls"]["items"], rebuilt
    typed = call(212, "dm_get_callees", dict(path="/datum/dm_mcp_receiver_holder/child", name="typed_calls", limit=100))["calls"]["items"]
    pings = [v for v in typed if v["name"] == "ping"]
    assert len(pings) == 10, pings
    resolved = [v for v in pings if v["resolution"] == "static_candidate"]
    assert len(resolved) == 7, pings
    assert all(v["target"]["owner"] == "/datum/dm_mcp_receiver" and v["receiverType"] == "/datum/dm_mcp_receiver" for v in resolved), resolved
    assert len([v for v in pings if v["target"] is None]) == 3, pings
    typed_incoming = call(213, "dm_get_callers", dict(path="/datum/dm_mcp_receiver", name="ping", limit=100,includeUnresolved=True))
    typed_syntax=[v for v in typed_incoming["syntaxCalls"]["items"] if v["target"] is not None]
    assert len(typed_syntax)==7 and all(v["receiverType"]=="/datum/dm_mcp_receiver" for v in typed_syntax),typed_incoming
    assert any(v["source"]["name"]=="typed_calls" for v in typed_incoming["calls"]["items"]),typed_incoming
    pp = call(220, "dm_preprocessor_info", {})
    assert pp["definitions"] > 0 and pp["macroUseSites"] > 0 and pp["includeSites"] == 3, pp
    macros = call(221, "dm_find_macros", dict(query="DM_MCP_TEST"))
    assert {"DM_MCP_TEST_VALUE", "DM_MCP_TEST_ADD"} <= {v["name"] for v in macros["macros"]["items"]}, macros
    defs = call(222, "dm_get_macro", dict(name="DM_MCP_TEST_VALUE"))
    assert defs["definitions"]["total"] == 2, defs
    assert defs["useCount"] == 2, defs
    uses = call(223, "dm_find_macro_uses", dict(name="DM_MCP_TEST_VALUE", file="nested.dm"))
    assert uses["uses"]["total"] == 2, uses
    assert len({v["definition"]["line"] for v in uses["uses"]["items"]}) == 2 or len({v["definition"]["file"] for v in uses["uses"]["items"]}) == 2, uses
    function = call(224, "dm_get_macro", dict(name="DM_MCP_TEST_ADD"))
    assert function["definitions"]["items"][0]["parameters"] == ["x"], function
    assert function["useCount"] == 1, function
    includes = call(225, "dm_get_includes", dict(file="probe.dme", direction="outgoing"))
    assert includes["includes"]["total"] == 2, includes
    incoming = call(226, "dm_get_includes", dict(file="nested.dm", direction="incoming"))
    assert incoming["includes"]["total"] == 1 and incoming["includes"]["items"][0]["location"]["file"].endswith("macros.dm"), incoming
    assert call(227, "dm_get_includes", dict(file="inactive.dm"))["includes"]["total"] == 0
    val = call(240, "dm_get_var_context", dict(path="/datum/dm_mcp_values/child", name="amount"))
    assert val["declaration"]["owner"] == "/datum/dm_mcp_values", val
    assert val["symbolId"] and val["declaration"]["symbolId"] == val["symbolId"], val
    assert val["effective"]["owner"] == "/datum/dm_mcp_values/child", val
    assert val["effective"]["symbolId"] == val["symbolId"], val
    assert val["effective"]["initialValue"]["data"]["value"] == 8, val
    assert val["definitions"]["total"] == 2, val
    assert all(v["symbolId"] == val["symbolId"] for v in val["definitions"]["items"]), val
    assert val["definitions"]["items"][1]["initialValue"]["data"]["value"] == 4, val
    projection = call(1740,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fields=["amount","mask","dm_mcp_missing_projection"],limit=100))
    child = next(v for v in projection["matches"]["items"] if v["path"]=="/datum/dm_mcp_values/child")
    projected = {v["name"]:v for v in child["fields"]}
    assert projected["amount"]["owner"]==val["effective"]["owner"] and projected["amount"]["initialValue"]==val["effective"]["initialValue"],projection
    assert projected["amount"]["symbolId"]==val["symbolId"] and projected["amount"]["declarationOwner"]=="/datum/dm_mcp_values",projection
    assert projected["mask"]["owner"]=="/datum/dm_mcp_values" and projected["mask"]["initialValue"]["data"]["value"]==10,projection
    assert projected["dm_mcp_missing_projection"]["state"]=="missing",projection
    local = call(1741,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fields=["amount","mask"],fieldScope="local"))
    local_fields={v["name"]:v for v in next(v for v in local["matches"]["items"] if v["path"]==child["path"])["fields"]}
    assert local_fields["amount"]["state"]=="available" and local_fields["mask"]["state"]=="outside_scope",local
    declared = call(1742,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fields=["amount"],fieldScope="declared"))
    assert next(v for v in declared["matches"]["items"] if v["path"]==child["path"])["fields"][0]["state"]=="outside_scope",declared
    paged = call(1743,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fields=projection["fields"],limit=1,expectedRevision=projection["revision"]))
    assert paged["matches"]["items"]==projection["matches"]["items"][:1] and paged["matches"]["total"]==projection["matches"]["total"],paged
    stale = call(1744,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fields=["amount"],expectedRevision=projection["revision"]+1))
    assert "error" in stale,stale
    reparented_projection = call(1745,"dm_find_subtypes",dict(path="/datum/dm_mcp_probe",direct=True,fields=["value"]))
    assert reparented_projection["matches"]["items"][0]["path"]=="/datum/dm_mcp_reparented",reparented_projection
    invalid_projection=request(1746,"tools/call",dict(name="dm_find_subtypes",arguments=dict(path="/datum/dm_mcp_values",fields=["amount","amount"])))
    assert invalid_projection.get("isError"),invalid_projection
    filter_args=dict(path="/datum/dm_mcp_values",fields=["amount"],filters=[dict(field="amount",op="ge",value=4),dict(field="mask",op="eq",value=10)],sortField="amount",descending=True)
    filtered=call(1747,"dm_find_subtypes",filter_args)
    assert [v["path"] for v in filtered["matches"]["items"]]==["/datum/dm_mcp_values/child","/datum/dm_mcp_values/inherited"],filtered
    assert filtered["descendantsScanned"]==4 and filtered["filterUnknownCounts"]==[1,0],filtered
    descending=call(1748,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",sortField="amount",descending=True,limit=1))
    assert descending["matches"]["items"][0]["path"]=="/datum/dm_mcp_values/text_value",descending
    following=call(1749,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",sortField="amount",descending=True,offset=1,limit=1,expectedRevision=descending["revision"]))
    assert following["matches"]["items"][0]["path"]==child["path"],following
    state_filter=call(1750,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",fieldScope="local",filters=[dict(field="amount",op="state",value="outside_scope")]))
    assert [v["path"] for v in state_filter["matches"]["items"]]==["/datum/dm_mcp_values/inherited"],state_filter
    unknown_filter=call(1751,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",filters=[dict(field="nonexistent",op="ne",value=0)]))
    assert unknown_filter["matches"]["total"]==0 and unknown_filter["filterUnknownCounts"]==[4],unknown_filter
    invalid_filter=call(1752,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",filters=[dict(field="amount",op="state",value="bogus")]))
    assert "error" in invalid_filter,invalid_filter
    count=call(1753,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",mode="count",filters=filter_args["filters"]))
    assert count["matchedCount"]==2 and count["descendantsScanned"]==4 and "matches" not in count,count
    aggregate=call(1754,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",mode="count",aggregateField="amount",groupField="mask"))
    assert aggregate["matchedCount"]==4 and aggregate["aggregate"]==dict(numericCount=3,excludedCount=1,sum=14,min=2,max=8,mean=14/3),aggregate
    assert aggregate["groups"]["total"]==1 and aggregate["groups"]["items"][0]["count"]==4,aggregate
    assert aggregate["groups"]["items"][0]["key"]["value"]==10 and aggregate["groups"]["items"][0]["aggregate"]==aggregate["aggregate"],aggregate
    group_args=dict(path="/datum/dm_mcp_values",mode="count",groupField="amount",fieldScope="local")
    grouped_values=call(1755,"dm_find_subtypes",group_args)
    assert grouped_values["groups"]["total"]==4 and sum(v["count"] for v in grouped_values["groups"]["items"])==4,grouped_values
    assert any(v["key"]["state"]=="outside_scope" for v in grouped_values["groups"]["items"]),grouped_values
    group_page=call(1756,"dm_find_subtypes",dict(group_args,limit=1,offset=1,expectedRevision=grouped_values["revision"]))
    assert group_page["groups"]["items"]==grouped_values["groups"]["items"][1:2] and group_page["groups"]["nextOffset"]==2,group_page
    absent=call(1757,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",mode="count",groupField="nonexistent",aggregateField="nonexistent"))
    assert absent["groups"]["items"][0]["key"]["state"]=="missing" and absent["groups"]["items"][0]["count"]==4,absent
    assert absent["aggregate"]==dict(numericCount=0,excludedCount=4,sum=None,min=None,max=None,mean=None),absent
    empty_count=call(1758,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",mode="count",aggregateField="amount",filters=[dict(field="amount",op="gt",value=100)]))
    assert empty_count["matchedCount"]==0 and empty_count["aggregate"]["sum"] is None,empty_count
    invalid_count=request(1759,"tools/call",dict(name="dm_find_subtypes",arguments=dict(path="/datum/dm_mcp_values",mode="count",fields=["amount"])))
    assert invalid_count.get("isError"),invalid_count
    def list_filter(op,value,field="values",**kwargs):
        return call(1760,"dm_find_subtypes",dict(path="/datum/dm_mcp_values",filters=[dict(field=field,op=op,value=value)],**kwargs))
    key_list=list_filter("has_key","alpha")
    assert key_list["matches"]["total"]==3 and key_list["filterUnknownCounts"]==[0],key_list
    positional=list_filter("has_key","beta")
    assert positional["matches"]["total"]==3,positional
    associated=list_filter("has_value",2)
    assert associated["matches"]["total"]==3,associated
    not_associated=list_filter("has_value","beta")
    assert not_associated["matches"]["total"]==0,not_associated
    null_key=list_filter("has_key",None)
    assert null_key["matches"]["total"]==3,null_key
    type_key=list_filter("has_type_key","/datum/dm_mcp_receiver")
    assert [v["path"] for v in type_key["matches"]["items"]]==[child["path"]],type_key
    string_key=list_filter("has_key","/datum/dm_mcp_receiver")
    assert [v["path"] for v in string_key["matches"]["items"]]==["/datum/dm_mcp_values/low"],string_key
    type_value=list_filter("has_type_value","/datum/dm_mcp_probe",mode="count")
    assert type_value["matchedCount"]==1 and type_value["listEntriesExamined"]>0,type_value
    incompatible=list_filter("has_key","alpha",field="amount")
    assert incompatible["matches"]["total"]==0 and incompatible["filterUnknownCounts"]==[4],incompatible
    local_list=list_filter("has_key","alpha",fieldScope="local")
    assert local_list["matches"]["total"]==1 and local_list["filterUnknownCounts"]==[2],local_list
    malformed=list_filter("has_type_key","not/a/type")
    assert "error" in malformed,malformed
    constants = call(241, "dm_list_variables", dict(path="/datum/dm_mcp_values/child", onlyConst=True, query="mask"))
    assert constants["variables"]["total"] == 1, constants
    assert constants["variables"]["items"][0]["symbolId"], constants
    mask = call(242, "dm_get_var_context", dict(path="/datum/dm_mcp_values/child", name="mask"))
    assert mask["declaration"]["isConst"] and mask["effective"]["initialValue"]["data"]["value"] == 10, mask
    global_mask = call(243, "dm_get_var_context", dict(path="/", name="dm_mcp_global_mask"))
    assert global_mask["effective"]["initialValue"]["data"]["value"] == 19, global_mask
    listing = call(244, "dm_get_var_context", dict(path="/datum/dm_mcp_values", name="values"))
    entries = listing["effective"]["initialValue"]["data"]["entries"]
    assert entries["total"] == 3 and entries["items"][0]["associated"], listing
    assert entries["items"][0]["key"]["value"] == "alpha" and entries["items"][0]["value"]["value"] == 2, listing
    assert entries["items"][2]["key"]["kind"] == "null", listing
    obj = call(245, "dm_get_var_context", dict(path="/datum/dm_mcp_values", name="object"))
    assert obj["effective"]["initialValue"]["data"]["kind"] == "new", obj
    calc = call(246, "dm_evaluate_constant", dict(expression="(1 << 5) | 3"))
    assert calc["evaluated"] and calc["value"]["data"]["value"] == 35 and not calc["runtimeExecuted"], calc
    invalid_calc = call(247, "dm_evaluate_constant", dict(expression="dm_mcp_missing_procedure_123()"))
    assert not invalid_calc["evaluated"], invalid_calc
    oversized = call(248, "dm_evaluate_constant", dict(expression='"' + 'x'*2100 + '"'))
    assert oversized["value"]["truncated"], oversized
    dispatch = call(250, "dm_get_dispatch_targets", dict(path="/datum/dm_mcp_dispatch_base", name="dispatch_ping"))
    dispatch_owners = {v["target"]["owner"]: v for v in dispatch["targets"]["items"]}
    assert set(dispatch_owners) == {"/datum/dm_mcp_dispatch_base", "/datum/dm_mcp_dispatch_base/child", "/datum/dm_mcp_dispatch_reparented"}, dispatch
    assert dispatch_owners["/datum/dm_mcp_dispatch_base/child"]["receiverTypeCount"] == 2, dispatch
    assert dispatch["receiverTypesExamined"] == 4, dispatch
    child_path = "/datum/dm_mcp_dispatch_base/child"
    virtual = call(251, "dm_get_callers", dict(path=child_path, name="dispatch_ping", includeVirtual=True, limit=1))
    assert virtual["virtualCalls"]["total"] == 1, virtual
    site = virtual["virtualCalls"]["items"][0]
    assert site["resolution"] == "virtual_candidate" and site["source"]["name"] == "dm_mcp_dispatch_call", site
    assert site["staticTarget"]["owner"] == "/datum/dm_mcp_dispatch_base" and site["target"]["owner"] == child_path, site
    direct = call(252, "dm_get_callers", dict(path=child_path, name="dispatch_ping", includeVirtual=True))
    assert direct["calls"]["total"] == 0 and direct["virtualCalls"]["items"] == [site], direct
    base_direct = call(253, "dm_get_callers", dict(path="/datum/dm_mcp_dispatch_base", name="dispatch_ping"))
    assert any(v["source"]["owner"]==child_path and v["dispatch"]=="exact_static" for v in base_direct["calls"]["items"]),base_direct
    virtual_impact = call(254, "dm_get_change_impact", dict(path=child_path, name="dispatch_ping", includeVirtual=True))
    deps = {v["procedure"]["name"]: v for v in virtual_impact["impact"]["affected"]}
    assert deps["dm_mcp_dispatch_call"]["witnessResolution"] == "virtual_candidate", virtual_impact
    assert deps["dm_mcp_dispatch_top"]["distance"] == 2 and deps["dm_mcp_dispatch_top"]["witnessResolution"] == "virtual_candidate", virtual_impact
    no_virtual = call(255, "dm_get_change_impact", dict(path=child_path, name="dispatch_ping"))
    assert not no_virtual["impact"]["affected"], no_virtual
    # Preview is non-mutating and never converts a mismatched point to an edit.
    original = source_file.read_bytes()
    source_lines = source_file.read_text(encoding="utf-8").splitlines()
    rename_line = next(i+1 for i, line in enumerate(source_lines) if line.strip() == "dm_mcp_rename_target()")
    rename = call(260, "dm_prepare_rename", dict(file="probe.dm", line=rename_line, column=5, newName="dm_mcp_rename_collision", limit=100))
    assert rename["resolved"] and not rename["safeToApply"] and not rename["writesPerformed"], rename
    assert rename["oldName"] == "dm_mcp_rename_target" and rename["collisionHints"]["total"] >= 1, rename
    assert rename["locations"]["total"] >= 2, rename
    assert any(v["status"] == "exact_token_candidate" and v["replacement"]["line"] == rename_line for v in rename["locations"]["items"]), rename
    for v in rename["locations"]["items"]:
        if v["replacement"] is not None:
            e = v["replacement"]
            assert source_lines[e["line"]-1][e["startColumn"]-1:e["endColumnExclusive"]-1] == e["expectedText"], v
            assert e["newText"] == "dm_mcp_rename_collision" and len(v["sha256"]) == 64, v
        else:
            assert v["status"] != "exact_token_candidate", v
    assert source_file.read_bytes() == original
    first = call(261, "dm_prepare_rename", dict(file="probe.dm", line=rename_line, column=5, newName="dm_mcp_rename_collision", limit=1, expectedRevision=rename["revision"]))
    assert first["locations"]["nextOffset"] == 1 and first["locations"]["items"] == rename["locations"]["items"][:1], first
    invalid_name = request(262, "tools/call", dict(name="dm_prepare_rename", arguments=dict(file="probe.dm", line=rename_line, column=5, newName="bad/name")))
    assert invalid_name.get("isError"), invalid_name
    call(263, "dm_refresh_index", {})
    stale_rename = call(264, "dm_prepare_rename", dict(file="probe.dm", line=rename_line, column=5, newName="dm_mcp_rename_collision", expectedRevision=rename["revision"]))
    assert "error" in stale_rename, stale_rename
    # Resource analysis uses real DMM/TGM parser and generated PNG/DMI metadata.
    prior_resource_starts=call(1801,"dm_index_status",{})["resourceStarts"]
    map_info = call(270, "dm_get_map_info", dict(file="probe.dmm"))
    assert (map_info["width"], map_info["height"], map_info["levels"]) == (2, 2, 1), map_info
    assert map_info["tileCount"] == 4 and map_info["placedObjects"] == 12, map_info
    found = call(271, "dm_find_map_objects", dict(file="probe.dmm", path="/obj/dm_mcp_map_probe", descendants=True, limit=1))
    assert found["matches"]["total"] == 4 and found["matches"]["nextOffset"] == 1, found
    assert (found["matches"]["items"][0]["x"], found["matches"]["items"][0]["y"]) == (2, 2), found
    exact = call(272, "dm_find_map_objects", dict(file="probe.dmm", path="/obj/dm_mcp_map_probe"))
    assert exact["matches"]["total"] == 2, exact
    tile = call(273, "dm_get_tile", dict(file="probe.dmm", x=2, y=2))
    assert tile["objects"]["items"][0]["overrides"][0]["name"] == "name", tile
    assert tile["objects"]["items"][0]["overrides"][0]["value"] == '"fixture"', tile
    assert "error" in call(274, "dm_get_tile", dict(file="probe.dmm", x=3, y=2))
    icon = call(275, "dm_get_icon_states", dict(file="probe.dmi"))
    assert icon["stateCount"] == 3 and icon["duplicateStates"] == 1 and icon["layoutValid"], icon
    run_state = call(276, "dm_get_icon_states", dict(file="probe.dmi", query="run"))["states"]["items"][0]
    assert run_state["frames"] == 2 and run_state["delays"] == [1, 2] and run_state["movement"], run_state
    tgm = call(277, "dm_get_map_info", dict(file="probe_tgm.dmm"))
    assert tgm["tileCount"] == 4 and tgm["placedObjects"] == 12, tgm
    (root / "invalid.dmm").write_text('"a" = (/turf,/area)\n(4000000,4000000,1) = {"\na\n"}\n', encoding="utf-8")
    assert "error" in call(278, "dm_get_map_info", dict(file="invalid.dmm"))
    (root / "invalid.dmi").write_bytes(b"not an icon")
    assert "error" in call(279, "dm_get_icon_states", dict(file="invalid.dmi"))
    call(289, "dm_get_map_info", dict(file="probe_tgm.dmm"))
    cached = call(280, "dm_get_map_info", dict(file="probe_tgm.dmm"))
    assert cached["cache"]["hit"], cached
    before_resource = call(281, "dm_index_status", {})
    assert before_resource["resourceStarts"] == prior_resource_starts+1, before_resource
    refs = call(282, "dm_find_resource_references", dict(query="probe.dmi", exact=True))
    assert any(v["kind"] == "proc_literal" and v["name"] == "dm_mcp_resource_probe" for v in refs["references"]["items"]), refs
    assert any(v["kind"] == "initial_value" and v["name"] == "resource_list" for v in refs["references"]["items"]), refs
    resource_proc = next(v for v in refs["references"]["items"] if v["kind"] == "proc_literal" and v["name"] == "dm_mcp_resource_probe")
    resource_proc_context = call(9101, "dm_get_proc_context", dict(path="/", name="dm_mcp_resource_probe"))
    assert resource_proc["symbolId"] == resource_proc_context["symbolId"], (resource_proc, resource_proc_context)
    resource_field = next(v for v in refs["references"]["items"] if v["kind"] == "initial_value" and v["name"] == "resource_list")
    resource_var_context = call(9102, "dm_get_var_context", dict(path="/obj/dm_mcp_map_probe/child", name="resource_list"))
    assert resource_field["symbolId"] == resource_var_context["symbolId"] == resource_var_context["declaration"]["symbolId"], (resource_field, resource_var_context)
    refs2 = call(283, "dm_find_resource_references", dict(query="probe.dmi", exact=True, expectedRevision=refs["revision"]))
    assert refs2["references"] == refs["references"] and refs2["index"]["hits"] == refs["index"]["hits"] + 1, refs2
    valid = call(284, "dm_validate_map_types", dict(file="probe.dmm"))
    assert valid["types"]["unknownOnPage"] == 0, valid
    bad_map = root / "unknown.dmm"
    bad_map.write_text('"a" = (/obj/dm_mcp_missing_map_type,/turf,/area)\n(1,1,1) = {"\na\n"}\n', encoding="utf-8")
    unknown = call(285, "dm_validate_map_types", dict(file="unknown.dmm"))
    assert unknown["types"]["unknownOnPage"] == 1, unknown
    bad_map.write_text('"a" = (/obj/dm_mcp_map_probe,/turf,/area)\n(1,1,1) = {"\na\n"}\n', encoding="utf-8")
    assert "error" in call(286, "dm_validate_map_types", dict(file="unknown.dmm", expectedSha256=unknown["sha256"]))
    changed = call(287, "dm_validate_map_types", dict(file="unknown.dmm"))
    assert changed["types"]["unknownOnPage"] == 0, changed
    # Transitive includes, inventory membership, resource resolution and exact DMI states.
    deps = call(290, "dm_get_file_dependencies", dict(file="probe.dme", maxDepth=8))
    by_file = {Path(v["file"]).name: v for v in deps["dependencies"]["items"]}
    assert by_file["macros.dm"]["distance"] == 1 and by_file["nested.dm"]["distance"] == 2, deps
    assert "inactive.dm" not in by_file, deps
    reverse_deps = call(291, "dm_get_file_dependencies", dict(file="nested.dm", direction="incoming"))
    assert any(Path(v["file"]).name == "probe.dme" and v["distance"] == 2 for v in reverse_deps["dependencies"]["items"]), reverse_deps
    limited = call(292, "dm_get_file_dependencies", dict(file="probe.dme", maxDepth=1))
    assert limited["depthBoundary"] and all(v["distance"] == 1 for v in limited["dependencies"]["items"]), limited
    (root / "unused.dm").write_text("// not included\n", encoding="utf-8")
    call(293, "dm_refresh_index", {})
    inventory = call(294, "dm_list_project_files", dict(extension="dm", classifyIncludes=True))
    files = {v["file"]: v["inclusion"] for v in inventory["files"]["items"]}
    assert files["probe.dm"] == "observed_in_active_includes" and files["unused.dm"] == "not_observed", inventory
    inv_page = call(295, "dm_list_project_files", dict(extension="dm", classifyIncludes=True, limit=1, expectedSnapshot=inventory["snapshot"], expectedRevision=inventory["revision"]))
    assert inv_page["files"]["items"] == inventory["files"]["items"][:1], inv_page
    glob_inventory=call(1790,"dm_list_project_files",dict(include=["*.dme"]))
    assert glob_inventory["files"]["total"]==1 and glob_inventory["files"]["items"][0]["file"]=="probe.dme",glob_inventory
    glob_dm=call(1791,"dm_list_project_files",dict(include=["*.dm"],exclude=["unused.dm"],extension="dm"))
    assert glob_dm["files"]["total"]>=1 and all(v["file"]!="unused.dm" and v["file"].endswith(".dm") for v in glob_dm["files"]["items"]),glob_dm
    assert sum(v["files"] for v in glob_dm["filteredTotals"])==glob_dm["files"]["total"],glob_dm
    no_inventory=call(1792,"dm_list_project_files",dict(include=["not-present/**"]))
    assert no_inventory["files"]["total"]==0,no_inventory
    paths = call(296, "dm_validate_resource_paths", dict(query="probe.dmi"))
    assert any(v["resource"] == "probe.dmi" and any(p["status"] == "found" for p in v["probes"]) for v in paths["resources"]["items"]), paths
    state = call(297, "dm_validate_icon_state", dict(file="probe.dmi", state="idle"))
    assert state["status"] == "ambiguous" and state["matches"] == 2, state
    assert call(298, "dm_validate_icon_state", dict(file="probe.dmi", state="run"))["status"] == "found"
    assert call(299, "dm_validate_icon_state", dict(file="probe.dmi", state="ru"))["status"] == "not_found"
    assert call(300, "dm_validate_icon_state", dict(file="probe.dmi", state=""))["status"] == "not_found"
    call(314, "dm_get_map_info", dict(file="probe.dmm", limit=1))
    # A real idle native resource worker crash must be detected on the next
    # request and replaced without serving a stale result.
    resource_starts_before_crash = call(9314, "dm_index_status", {})["resourceStarts"]
    resource_pid = call(9310, "dm_get_performance", {})["processes"]["resourceWorker"]["pid"]
    kill_pid(resource_pid)
    time.sleep(.2)
    restarted_map = call(9311, "dm_get_map_info", dict(file="probe.dmm", limit=1))
    assert "error" not in restarted_map and restarted_map["tileCount"] == 4, restarted_map
    after_resource_crash = call(9312, "dm_index_status", {})
    assert after_resource_crash["resourceStarts"] == resource_starts_before_crash + 1, after_resource_crash
    after_resource_perf = call(9313, "dm_get_performance", {})
    assert after_resource_perf["processes"]["resourceWorker"]["pid"] != resource_pid, after_resource_perf
    perf = call(313, "dm_get_performance", {})
    assert perf["processes"]["semanticWorker"]["workingSetBytes"] > 0 and perf["processes"]["resourceWorker"]["workingSetBytes"] > 0, perf
    assert perf["startup"]["semanticWorkerStarts"] > 0 and perf["startup"]["resourceWorkerStarts"] > 0, perf
    assert perf["invalidation"]["watcherEvents"] > 0 and perf["invalidation"]["manualInvalidations"] > 0, perf
    assert any(v["operation"] == "resource" and v["completed"] > 0 for v in perf["operations"]), perf
    assert any(v["operation"] == "rename-preview" and v["faulted"] > 0 for v in perf["operations"]), perf
    resolved=call(330,"dm_resolve_runtime_procedures",dict(procedures=["/proc/dm_mcp_rename_target","dm_mcp_rename_target","/datum/dm_mcp_nonexistent/proc/test","/datum/dm_mcp_probe/proc/dm_mcp_unknown_proc"]))
    assert [v["status"] for v in resolved["procedures"]]==["owner_match","unqualified_or_invalid","unknown_type","unknown_proc"],resolved
    assert resolved["procedures"][0]["candidates"][0]["owner"]=="/",resolved
    assert resolved["procedures"][0]["candidates"][0]["symbolId"],resolved
    # Cumulative procedure profiling: equivalent object and flat schemas, ranking,
    # duplicate names, normalized comparisons and stale snapshots.
    profile_rows=[
        dict(name="/proc/dm_mcp_rename_target",self=2,total=5,real=7,over=0.1,calls=4),
        dict(name="/proc/dm_mcp_rename_target",self=1,total=2,real=3,over=0.2,calls=2),
        dict(name="/datum/dm_mcp_probe/proc/missing",self=1,total=2,real=3,over=0,calls=0)]
    profile_file=root/"profile.json"
    profile_file.write_text(json.dumps(profile_rows),encoding="utf-8")
    fields=["name","self","total","real","over","calls"]
    flat=fields+ [value for row in profile_rows for value in (row[k] for k in fields)]
    (root/"profile_flat.json").write_text(json.dumps(flat),encoding="utf-8")
    prof=call(340,"dm_profile_read",dict(file="profile.json",resolve=True,limit=1))
    row=prof["procedures"]["items"][0]
    assert prof["profile"]["duplicateRows"]==1 and prof["summary"]["selfSeconds"]==4,prof
    assert row["selfSeconds"]==3 and row["calls"]==6 and row["selfMsPerCall"]==500,prof
    assert prof["semantic"]["procedures"][0]["status"]=="owner_match",prof
    assert prof["procedures"]["nextOffset"]==1,prof
    no_calls=call(345,"dm_profile_read",dict(file="profile.json",sort="selfPerCall",query="missing"))
    assert no_calls["procedures"]["items"][0]["selfMsPerCall"] is None,no_calls
    second=call(341,"dm_profile_read",dict(file="profile_flat.json",limit=1))
    assert second["procedures"]["items"]==prof["procedures"]["items"],second
    candidate=[dict(name="/proc/dm_mcp_rename_target",self=8,total=12,real=14,over=0.3,calls=20),
        dict(name="/proc/new_proc",self=1,total=1,real=1,over=0,calls=1)]
    (root/"candidate.json").write_text(json.dumps(dict(data=candidate)),encoding="utf-8")
    diff=call(342,"dm_profile_compare",dict(baseline="profile.json",candidate="candidate.json",baselineDurationSeconds=10,candidateDurationSeconds=20))
    assert diff["summary"]==dict(matched=1,added=1,removed=1),diff
    assert diff["procedures"]["items"][0]["delta"]==0.1,diff
    assert all(v["delta"] is None for v in diff["procedures"]["items"] if v["status"]!="matched"),diff
    assert abs(diff["procedures"]["items"][0]["percent"]-100/3)<0.00001,diff
    missing_rate=call(346,"dm_profile_compare",dict(baseline="profile.json",candidate="profile_flat.json",sort="selfPerCall",query="missing"))
    assert missing_rate["procedures"]["items"][0]["delta"] is None,missing_rate
    for args in [dict(file="profile.json",timeMode="average"),dict(file="profile.json",expectedSha256="bad"),dict(file="profile.json",sort="invalid")]:
        result=request(343,"tools/call",dict(name="dm_profile_read",arguments=args))
        assert result.get("isError"),result
    (root/"bad_profile.json").write_text(json.dumps([dict(name="sendmaps",value=10,calls=1)]),encoding="utf-8")
    assert request(344,"tools/call",dict(name="dm_profile_read",arguments=dict(file="bad_profile.json"))).get("isError")
    inventory=call(350,"dm_list_procedures",dict(scope="/",descendants=False,query="dm_mcp_rename"))
    assert inventory["summary"]["groups"]>=2,inventory
    observed=call(351,"dm_profile_coverage",dict(file="profile.json",scope="/",descendants=False,query="dm_mcp_rename"))
    coverage=observed["analysis"]
    assert coverage["summary"]["observed"]==1 and coverage["summary"]["notObserved"]>=1,coverage
    assert coverage["summary"]["groups"]==inventory["summary"]["groups"],coverage
    assert not observed["sourceIdentityVerified"],observed
    only=call(352,"dm_profile_coverage",dict(file="profile.json",scope="/",descendants=False,query="dm_mcp_rename",status="observed",expectedRevision=coverage["revision"],expectedSha256=observed["profile"]["sha256"]))
    assert only["analysis"]["procedures"]["total"]==1,only
    assert only["analysis"]["procedures"]["items"][0]["calls"]==6,only
    assert only["analysis"]["summary"]==coverage["summary"],only
    assert coverage["summary"]["profileNamesOutsideScopeOrUnmatched"]==1,coverage
    special=[dict(name="/datum/dm_mcp_reparented/proc/probe_action",self=1,total=1,real=1,over=0,calls=2),
        dict(name="/datum/dm_mcp_reparented/probe_action",self=1,total=1,real=1,over=0,calls=3),
        dict(name="/datum/dm_mcp_probe/proc/probe_action",self=0,total=0,real=0,over=0,calls=0),
        dict(name="/datum/dm_mcp_dispatch_base/child/leaf/dispatch_ping",self=1,total=1,real=1,over=0,calls=1),
        dict(name="unqualified",self=1,total=1,real=1,over=0,calls=1)]
    (root/"coverage_special.json").write_text(json.dumps(special),encoding="utf-8")
    alias=call(354,"dm_profile_coverage",dict(file="coverage_special.json",scope="/datum/dm_mcp_reparented",descendants=False))
    item=alias["analysis"]["procedures"]["items"][0]
    assert item["ambiguousIdentity"] and item["profileNameCount"]==2 and item["definitionCount"]==2 and item["calls"]==5,item
    zero=call(355,"dm_profile_coverage",dict(file="coverage_special.json",scope="/datum/dm_mcp_probe",descendants=False))
    assert zero["analysis"]["summary"]["zeroCalls"]==1 and zero["analysis"]["summary"]["unrecognizedProfileNames"]==1,zero
    inherited=call(356,"dm_profile_coverage",dict(file="coverage_special.json",scope="/datum/dm_mcp_dispatch_base/child",descendants=True))
    assert inherited["analysis"]["summary"]["observed"]==0 and inherited["analysis"]["summary"]["notObserved"]==1,inherited
    assert request(353,"tools/call",dict(name="dm_profile_coverage",arguments=dict(file="profile.json",expectedSha256="bad"))).get("isError")
    # Repeated pure semantic queries reuse the per-revision graph response.
    baseline=call(360,"dm_get_file_dependencies",dict(file="nested.dm",direction="incoming"))
    initial=call(361,"dm_index_status",{})
    repeated=call(362,"dm_get_file_dependencies",dict(file="nested.dm",direction="incoming",expectedRevision=baseline["revision"]))
    hit=call(363,"dm_index_status",{})
    assert repeated==baseline and hit["graphCacheHits"]==initial["graphCacheHits"]+1,hit
    # Distinct small keys force the bounded library cache to admit/evict;
    # do not assert which entries survive asynchronous compaction.
    for i in range(140):
        call(800+i,"dm_get_file_dependencies",dict(file="nested.dm",direction="incoming",offset=i,expectedRevision=baseline["revision"]))
    bounded=call(950,"dm_index_status",{})
    assert bounded["cacheBackend"]=="MemoryCache" and bounded["graphCacheEntries"]<=128,bounded
    assert 0<=bounded["graphCacheChargedChars"]<=2_000_000 and bounded["graphStarts"]==hit["graphStarts"],bounded
    assert call(951,"dm_get_file_dependencies",dict(file="nested.dm",direction="incoming",expectedRevision=baseline["revision"]))==baseline
    hit=call(952,"dm_index_status",{})
    # Change a nested include after retaining the old graph; inspect before rebuilding.
    base_revision=hit["graphRevision"]
    (root/"nested.dm").write_text((root/"nested.dm").read_text(encoding="utf-8")+"\n// changed for impact\n",encoding="utf-8")
    for i in range(50):
        journal=call(364,"dm_get_index_changes",dict(after=base_revision))
        if any(v["file"]=="nested.dm" for v in journal["events"]):break
        time.sleep(.1)
    assert any(v["file"]=="nested.dm" for v in journal["events"]),journal
    impact=call(365,"dm_get_index_change_impact",dict(expectedBaseRevision=base_revision))
    assert impact["historicalSnapshot"] and impact["fullReparseRequired"],impact
    assert impact["analysis"]["includeDependents"]>=2,impact
    assert any(Path(v["file"]).name=="probe.dme" for v in impact["analysis"]["affected"]["items"]),impact
    assert call(366,"dm_index_status",{})["graphStarts"]==hit["graphStarts"]
    (root/"macros.dm").write_text((root/"macros.dm").read_text(encoding="utf-8")+"\n// macro file changed\n",encoding="utf-8")
    for i in range(50):
        macro_journal=call(370,"dm_get_index_changes",dict(after=base_revision))
        if any(v["file"]=="macros.dm" for v in macro_journal["events"]):break
        time.sleep(.1)
    assert any(v["file"]=="macros.dm" for v in macro_journal["events"]),macro_journal
    macro_impact=call(371,"dm_get_index_change_impact",dict(expectedBaseRevision=base_revision))
    assert macro_impact["analysis"]["macroUseSites"]>=2,macro_impact
    assert any(Path(v["file"]).name=="nested.dm" and v["macroUseSites"]>=2 for v in macro_impact["analysis"]["affected"]["items"]),macro_impact
    assert "error" in call(372,"dm_get_index_change_impact",dict(expectedBaseRevision=base_revision,expectedThrough=impact["through"]))
    rebuilt=call(367,"dm_get_file_dependencies",dict(file="nested.dm",direction="incoming"))
    assert rebuilt["revision"]>base_revision,rebuilt
    assert "error" in call(368,"dm_get_index_change_impact",dict(expectedBaseRevision=base_revision))
    after_rebuild=call(369,"dm_index_status",{})
    assert after_rebuild["graphStarts"]==hit["graphStarts"]+1,after_rebuild
    check = call(7, "dm_check_errors", dict(parseOnly=True))
    assert check["exitCode"] == 0 and "Found " in check["stdout"], check
    assert "unknown argument" not in check["stderr"], check
    denied = request(8, "tools/call", dict(name="dm_compile", arguments={}))
    assert denied.get("isError"), denied
    # Reproduce the BlueMoon large-object failure using real SpacemanDMM.
    with source_file.open("a", encoding="utf-8") as file:
        file.write("\n/datum/dm_mcp_large\n")
        for i in range(250):
            file.write(f"    var/member_{i:03d} = {i}\n")
        for i in range(250):
            file.write(f"\n/datum/dm_mcp_large/child_{i:03d}\n")
        for i in range(50):
            file.write(f"\n/datum/dm_mcp_large/proc/action_{i:03d}()\n    return {i}\n")
    call(90, "dm_refresh_index", {})
    large = call(91, "dm_get_type", dict(path="/datum/dm_mcp_large", limit=20))
    assert large["name"] == "dm_mcp_large" and large["truncated"], large
    assert large["pages"]["children"]["total"] == 250 and large["pages"]["vars"]["total"] == 250 and large["pages"]["procs"]["total"] == 50, large["pages"]
    start_count = call(92, "dm_index_status", {})["workerStarts"]
    offset = 0
    names = []
    while offset is not None:
        part = call(93, "dm_get_type", dict(path="/datum/dm_mcp_large", childrenOffset=250, varsOffset=offset, procsOffset=50, limit=40, expectedRevision=large["revision"]))
        names.extend(v["name"] for v in part["vars"])
        offset = part["pages"]["vars"]["nextOffset"]
    assert len(set(names)) == len(names) == 250
    status = call(94, "dm_index_status", {})
    assert status["workerStarts"] == start_count and status["cacheHits"] > 1, status
    # A parser snapshot must not include subsequent DreamChecker diagnostics.
    clean = call(230, "dm_get_diagnostics", dict(mode="parse"))
    assert not clean["fatalParse"] and not clean["checkerRan"], clean
    validation=call(240,"dm_validate_changes",dict(mode="parse",expectedRevision=clean["revision"],limit=1))
    assert validation["status"]==("passed" if clean["summary"]["error"]==0 else "failed"),validation
    assert validation["diagnostics"]["summary"]==clean["summary"] and validation["revision"]==clean["revision"],validation
    assert validation["compilation"]["status"]=="not_requested" and not validation["runtimeTestsRun"],validation
    test_info=call(245,"dm_test_info",{})
    assert test_info["enabled"] and test_info["configured"] and {v["name"] for v in test_info["profiles"]}=={"pass","fail","timeout"},test_info
    assert "executable" not in test_info["profiles"][0],test_info
    passed=call(246,"dm_run_tests",dict(profile="pass",expectedRevision=clean["revision"]))
    assert passed["status"]=="passed" and "DM_MCP_TEST_PASSED" in passed["output"]["stdout"],passed
    failed=call(247,"dm_run_tests",dict(profile="fail"))
    assert failed["status"]=="failed" and failed["output"]["exitCode"]==7,failed
    timed=call(248,"dm_run_tests",dict(profile="timeout"))
    assert timed["status"]=="timed_out",timed
    unknown=request(249,"tools/call",dict(name="dm_run_tests",arguments=dict(profile="not-configured")))
    assert unknown.get("isError"),unknown
    stale_test=call(250,"dm_run_tests",dict(profile="pass",expectedRevision=clean["revision"]+1))
    assert stale_test["status"]=="stale" and stale_test["output"] is None,stale_test
    integrated=call(251,"dm_validate_changes",dict(mode="parse",testProfile="pass",expectedRevision=clean["revision"]))
    assert integrated["status"]=="passed" and integrated["projectTests"]["status"]=="passed",integrated
    integrated_fail=call(252,"dm_validate_changes",dict(mode="parse",testProfile="fail",expectedRevision=clean["revision"]))
    assert integrated_fail["status"]=="failed" and integrated_fail["reason"]=="project_tests_failed",integrated_fail
    denied_write=request(253,"tools/call",dict(name="dm_apply_rename_patch",arguments=dict(planId="unknown",editIds=[1],expectedAfterSha256="0"*64,acknowledgePartialRename=True,semanticValidationId="unknown")))
    assert denied_write.get("isError"),denied_write
    denied_undo=request(254,"tools/call",dict(name="dm_refactor_rollback",arguments=dict(rollbackId="unknown",expectedRevision=0,acknowledgeRollback=True)))
    assert denied_undo.get("isError"),denied_undo
    refused=request(241,"tools/call",dict(name="dm_validate_changes",arguments=dict(compile=True)))
    assert refused.get("isError"),refused
    invalid_revision=call(242,"dm_validate_changes",dict(expectedRevision=clean["revision"]+1))
    assert invalid_revision["status"]=="stale" and invalid_revision["diagnostics"] is None,invalid_revision
    with source_file.open("a", encoding="utf-8") as file:
        file.write("\n/datum/dm_mcp_probe/proc/broken_check()\n    dm_mcp_missing_procedure_123()\n"
                   "/proc/dm_mcp_fact_target() as /datum\n    return null\n"
                   "/proc/dm_mcp_fact_caller()\n    ::dm_mcp_fact_target()\n    spawn(0)\n        dm_mcp_fact_target()\n    sleep(1)\n"
                   "/proc/dm_mcp_fact_unknown(x)\n    x:unknown_dynamic()\n"
                   "/proc/dm_mcp_graph_cycle_a()\n    ::dm_mcp_graph_cycle_b()\n"
                   "/proc/dm_mcp_graph_cycle_b()\n    ::dm_mcp_graph_cycle_a()\n")
    call(231, "dm_refresh_index", {})
    parsed = call(232, "dm_get_diagnostics", dict(mode="parse"))
    # Summary-first must populate the same lazy DreamChecker pass as diagnostics.
    facts=call(700,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_caller",limit=100,expectedRevision=parsed["revision"]))
    checked = call(233, "dm_get_diagnostics", dict(mode="check", file="probe.dm", limit=100))
    assert checked["checkerRan"] and checked["checkerRuns"] == 1, checked
    assert any("dm_mcp_missing_procedure_123" in v["message"] and v["stage"] == "dreamchecker" for v in checked["diagnostics"]["items"]), checked
    # The upstream summary shares the same actual DreamChecker analysis pass.
    assert facts["source"]=="dreamchecker" and facts["checkerRuns"]==1 and not facts["complete"],facts
    assert facts["hasBody"] and facts["unknownEffectsPossible"],facts
    targets=[v for v in facts["calls"]["items"] if v["target"]["name"]=="dm_mcp_fact_target"]
    assert len(targets)==2 and {v["newContext"] for v in targets}=={True,False},facts
    assert all(v["target"]["symbolId"] for v in targets),facts
    assert {(v["newContext"],v["dispatch"],v["inheritsReceiver"]) for v in targets}=={(False,"exact_static",False),(True,"virtual_candidate",True)},facts
    target_facts=call(705,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_target"))
    assert target_facts["returnTypeEvidence"]=={"kind":"static_annotation","path":"/datum"},target_facts
    assert target_facts["procedure"]["symbolId"]==targets[0]["target"]["symbolId"] and target_facts["checkerRuns"]==1,target_facts
    assert facts["directSleepEvidence"]["total"]>0,facts
    # Public graph is the same checker evidence, not a second AST traversal.
    fact_graph=call(706,"dm_get_call_graph",dict(path="/",name="dm_mcp_fact_caller",depth=1,expectedRevision=facts["revision"]))
    assert fact_graph["source"]=="dreamchecker" and fact_graph["checkerRuns"]==1 and fact_graph["unknownTargetsPossible"],fact_graph
    assert [ {k:v for k,v in e.items() if k not in ("source","targetIncluded")} for e in fact_graph["edges"] ]==facts["calls"]["items"],fact_graph
    assert all(e["source"]["symbolId"]==facts["procedure"]["symbolId"] for e in fact_graph["edges"]),fact_graph
    assert all(not e["targetIncluded"] and e["target"]["symbolId"] is None for e in fact_graph["edges"] if e["builtin"]),fact_graph
    one=call(707,"dm_get_call_graph",dict(path="/",name="dm_mcp_fact_caller",depth=1,maxNodes=1))
    assert len(one["nodes"])==1 and one["truncated"] and not any(e["targetIncluded"] for e in one["edges"]),one
    cycle=call(708,"dm_get_call_graph",dict(path="/",name="dm_mcp_graph_cycle_a",depth=5))
    assert len(cycle["nodes"])==2 and len(cycle["edges"])==2 and not cycle["truncated"],cycle
    assert all(e["targetIncluded"] for e in cycle["edges"]),cycle
    shallow=call(709,"dm_get_call_graph",dict(path="/",name="dm_mcp_graph_cycle_a",depth=1))
    assert len(shallow["nodes"])==2 and len(shallow["edges"])==1 and shallow["depthBoundary"],shallow
    assert cycle["checkerRuns"]==shallow["checkerRuns"]==1,(cycle,shallow)
    assert call(710,"dm_get_call_graph",dict(path="/",name="dm_mcp_graph_cycle_a",depth=5))==cycle,cycle
    # Inversion of the same upstream edges, with no second checker pass.
    incoming_facts=call(711,"dm_get_callers",dict(path="/",name="dm_mcp_fact_target",limit=100,expectedRevision=facts["revision"]))
    assert incoming_facts["source"]=="dreamchecker" and incoming_facts["checkerRuns"]==1,incoming_facts
    assert "syntaxCalls" not in incoming_facts and incoming_facts["calls"]["total"]==2,incoming_facts
    assert [{k:v for k,v in e.items() if k not in ("source","name","resolution")} for e in incoming_facts["calls"]["items"]]==targets,incoming_facts
    incoming_page=call(712,"dm_get_callers",dict(path="/",name="dm_mcp_fact_target",offset=1,limit=1,expectedRevision=facts["revision"]))
    assert incoming_page["calls"]["items"]==incoming_facts["calls"]["items"][1:2],incoming_page
    assert incoming_page["index"]["builds"]==1 and incoming_page["index"]["hits"]>=1,incoming_page
    cycle_impact=call(713,"dm_get_change_impact",dict(path="/",name="dm_mcp_graph_cycle_a",depth=5))
    assert len(cycle_impact["impact"]["affected"])==1 and cycle_impact["impact"]["affected"][0]["procedure"]["name"]=="dm_mcp_graph_cycle_b",cycle_impact
    assert cycle_impact["checkerRuns"]==1 and cycle_impact["index"]["builds"]==1 and not cycle_impact["impact"]["truncated"],cycle_impact
    assert "error" in call(714,"dm_get_callers",dict(path="/",name="dm_mcp_fact_target",expectedRevision=facts["revision"]+1))
    combined=call(715,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_target",includeCallers=True,limit=100,expectedRevision=facts["revision"]))
    assert combined["definition"]["bodyRange"] and combined["definition"]["parameterCount"]==0,combined
    assert combined["callers"]==incoming_facts["calls"] and combined["checkerRuns"]==1,combined
    assert combined["callerIndex"]["builds"]==1,combined
    assert "callers" not in target_facts,target_facts
    compact_facts=call(1793,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_caller",compact=True,limit=100,expectedRevision=facts["revision"]))
    assert compact_facts["compact"] and not compact_facts["complete"] and compact_facts["calls"]["total"]==facts["calls"]["total"],compact_facts
    for compact_edge,full_edge in zip(compact_facts["calls"]["items"],facts["calls"]["items"]):
        assert compact_edge["name"]==full_edge["target"]["name"] and compact_edge["owner"]==full_edge["target"]["owner"] and compact_edge["definitionIndex"]==full_edge["target"]["definitionIndex"],compact_edge
        assert compact_edge["line"]==full_edge["location"]["line"] and compact_edge["dispatch"]==full_edge["dispatch"] and "target" not in compact_edge,compact_edge
    compact_incoming=call(1794,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_target",includeCallers=True,compact=True,limit=100,expectedRevision=facts["revision"]))
    assert compact_incoming["callers"]["total"]==combined["callers"]["total"] and compact_incoming["checkerRuns"]==1,compact_incoming
    assert all(v["name"]==e["source"]["name"] and v["line"]==e["location"]["line"] and v["resolution"]==e["resolution"] and "source" not in v and "target" not in v for v,e in zip(compact_incoming["callers"]["items"],combined["callers"]["items"])),compact_incoming
    assert len(json.dumps(compact_incoming["callers"]["items"]))<len(json.dumps(combined["callers"]["items"])),compact_incoming
    combined_page=call(716,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_target",includeCallers=True,limit=1,expectedRevision=facts["revision"]))
    assert combined_page["callers"]["items"]==incoming_facts["calls"]["items"][:1] and combined_page["callers"]["nextOffset"]==1,combined_page
    param_context=call(717,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_unknown"))
    assert [v["name"] for v in param_context["definition"]["parameters"]]==["x"],param_context
    first=call(701,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_caller",limit=1,expectedRevision=facts["revision"]))
    second=call(702,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_caller",offset=first["calls"]["nextOffset"],limit=1,expectedRevision=facts["revision"]))
    assert first["calls"]["items"]==facts["calls"]["items"][:1] and second["calls"]["items"]==facts["calls"]["items"][1:2],(first,second)
    assert first["checkerRuns"]==second["checkerRuns"]==1,(first,second)
    unknown_facts=call(703,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_unknown"))
    assert not unknown_facts["complete"] and unknown_facts["unknownEffectsPossible"],unknown_facts
    assert "cfgDifferential" not in facts and "returnParameterIndices" not in facts,facts
    stale_facts=call(704,"dm_get_procedure_summary",dict(path="/",name="dm_mcp_fact_caller",expectedRevision=facts["revision"]+1))
    assert "error" in stale_facts,stale_facts
    failed_validation=call(243,"dm_validate_changes",dict(afterRevision=clean["revision"],expectedRevision=checked["revision"],limit=100,testProfile="pass"))
    assert failed_validation["status"]=="failed" and failed_validation["reason"]=="static_errors",failed_validation
    assert failed_validation["diagnostics"]["summary"]==checked["summary"],failed_validation
    assert failed_validation["journal"]["through"]==checked["revision"],failed_validation
    assert failed_validation["projectTests"]["status"]=="not_run",failed_validation
    # The pre-edit graph was already replaced by diagnostics. The workflow
    # reports missing historical context instead of treating it as current.
    assert "error" in failed_validation["historicalImpact"],failed_validation
    again = call(234, "dm_get_diagnostics", dict(mode="check", file="probe.dm", limit=100, expectedRevision=checked["revision"]))
    assert again["diagnostics"] == checked["diagnostics"] and again["checkerRuns"] == 1, again
    parse_again = call(235, "dm_get_diagnostics", dict(mode="parse"))
    assert parse_again["diagnostics"] == parsed["diagnostics"], parse_again
    with (root / "probe.dme").open("a", encoding="utf-8") as file:
        file.write('\n#include "dm_mcp_missing_file_123.dm"\n')
    call(236, "dm_refresh_index", {})
    errors = call(237, "dm_get_diagnostics", dict(mode="parse", severity="error", limit=100))
    assert any("dm_mcp_missing_file_123" in v["message"] for v in errors["diagnostics"]["items"]), errors
    assert errors["summary"]["error"] > 0, errors
    fatal_validation=call(244,"dm_validate_changes",dict(mode="check",expectedRevision=errors["revision"]))
    assert fatal_validation["status"]=="failed" and fatal_validation["reason"]=="static_errors",fatal_validation
    stale = call(238, "dm_get_diagnostics", dict(expectedRevision=checked["revision"]))
    assert "error" in stale, stale
    # Exercise project detection and allowlisted plans without executing fixture scripts.
    (root / "tgstation.dme").write_text("", encoding="utf-8")
    (root / "dependencies.sh").write_text("export BYOND_MAJOR=516\nexport BYOND_MINOR=1689\nexport SPACEMAN_DMM_VERSION=suite-1.12\n", encoding="utf-8")
    build_dir = root / "tools" / "build"
    build_dir.mkdir(parents=True)
    for name in ("build.js", "build", "build.bat"):
        (build_dir / name).write_text("", encoding="utf-8")
    plan = call(70, "dm_build_info", {})
    assert plan["profile"] == "low-memory" and plan["backend"] == "ss13", plan
    assert plan["arguments"][-2:] == ["dm", "-DLOWMEMORYMODE"], plan
    assert plan["dependencies"]["BYOND"] == "516.1689", plan
    plan = call(71, "dm_build_info", dict(profile="test-hermetic"))
    assert "--unit-test-profile=hermetic" in plan["arguments"] and "-DLOWMEMORYMODE" not in plan["arguments"], plan
    invalid = request(72, "tools/call", dict(name="dm_build_info", arguments=dict(profile="server")))
    assert invalid.get("isError"), invalid
    print("MCP + real SpacemanDMM integration passed")
finally:
    p.terminate()
    try:
        p.wait(timeout=5)
    except subprocess.TimeoutExpired:
        p.kill()
        p.wait(timeout=5)
    temp.cleanup()
