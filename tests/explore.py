"""Read-only exploration contracts, exercised through the public stdio transport."""
import json
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from benchmark_explore import compact, unpack
from benchmark_incremental import Mcp


def query(host, *steps, error=False, **options):
    reply = host.request("tools/call", dict(name="dm_query", arguments=dict(steps=steps, **options)))
    assert bool(reply.get("isError")) == error, reply
    text = reply["content"][0]["text"]
    assert len(text.encode()) <= max(1024, options.get("maxBytes", 12288))
    data = json.loads(text)
    assert ("error" in data) == error, data
    return data


def direct_denied(host, name):
    host.sequence += 1
    host.send(dict(id=host.sequence, method="tools/call", params=dict(name=name, arguments={})))
    while True:
        reply = host.responses.get(timeout=10)
        assert reply is not None
        if reply.get("id") == host.sequence:
            assert "error" in reply or reply["result"]["isError"], reply
            return


def check_catalog(host, full):
    published = host.request("tools/list", {})["tools"]
    assert {t["name"] for t in published} == {"dm_discover", "dm_query"}
    assert all(t["annotations"]["readOnlyHint"] for t in published)
    assert len(compact(published).encode()) * 10 < len(compact(full).encode())
    names = host.call("dm_discover")[0]["items"]
    assert names == sorted(set(names)) and len(names) == 50, names
    assert {"dm_query_pipeline", "dm_read_source", "dm_get_diagnostics", "dm_get_map_info",
            "dm_get_procedure_summary", "dm_find_subtypes"} <= set(names)
    assert host.call("dm_discover", query="read_source")[0]["items"][0].startswith("dm_read_source(")
    assert "query!" in host.call("dm_discover", query="dm_search_symbols")[0]["items"][0]
    schema_page = host.call("dm_discover", schema=True)[0]
    assert schema_page["nextOffset"] == 3
    schemas = []
    while True:
        schemas.extend(schema_page["items"])
        if schema_page["nextOffset"] is None:
            break
        schema_page = host.call("dm_discover", schema=True, offset=schema_page["nextOffset"])[0]
    assert [t["op"] for t in schemas] == names
    for schema in schemas:
        tool = full[schema["op"]]
        assert tool["inputSchema"] == schema["inputSchema"] and tool["description"] == schema["description"]
    assert host.call("dm_discover", query="dm_search_symbols", schema=True)[0]["total"] == 1
    assert host.call("dm_discover", query="dm_search_symbols", offset=1)[0]["items"] == []
    for name in ("dm_query", "dm_discover", "dm_refresh_index", "dm_git_inspect", "dm_runtime_start",
                 "dm_debug_open", "dm_compile", "dm_validate_changes", "dm_run_tests", "dm_apply_rename_patch",
                 "dm_snapshot_capture", "dm_prepare_rename_patch", "dm_reference_cache_capture"):
        assert name not in names
        query(host, dict(op=name), error=True)
    direct_denied(host, "dm_index_status")
    direct_denied(host, "dm_compile")
    state = query(host, dict(op="dm_index_status"))["steps"][0]["result"]
    assert state["graphStarts"] == state["workerStarts"] == state["resourceStarts"] == 0


def check_results(host, root):
    search = dict(op="dm_search_text", args=dict(patterns=["/datum"], include=["probe.dm"], mode="matches"))
    original = query(host, search, tables=False)["steps"][0]
    packed = query(host, search)["steps"][0]
    assert packed["packed"] and "packed" not in original
    assert unpack(packed["result"]) == original["result"]
    assert packed["result"]["results"]["items"]["$shared"]["file"] == "probe.dm"
    assert len(compact(packed)) < len(compact(original))
    small = query(host, search, maxBytes=1024, error=True)
    assert small["code"] == "output_budget" and small["requiredBytes"] > 1024
    query(host, search, maxBytes=small["requiredBytes"])
    query(host, search, maxBytes=small["requiredBytes"] - 1, error=True)
    text = dict(op="dm_read_source", args=dict(file="notes.md", format="json", count=10))
    rows = query(host, text)["steps"][0]
    assert unpack(rows["result"])["sections"][0]["lines"][0]["text"] == "Привет 🌍"
    clipped = query(host, {**text, "select": ["sections.0.lines.0.text"]})["steps"][0]
    assert clipped["summary"]["linesTruncated"] and clipped["summary"]["nextLines"] == [None]
    assert clipped["result"]["sections.0.lines.0.text"] == "Привет 🌍"
    incomplete = dict(op="dm_search_text", args=dict(patterns=["absent"], include=["binary.txt"], mode="matches"))
    missing = query(host, incomplete, dict(op="dm_read_source", args={"file": {"$ref": "0.results.items.0.file"}}), error=True)
    assert missing["step"] == 1 and missing["sources"][0]["countsAreLowerBounds"]
    pipeline = dict(op="dm_query_pipeline", args=dict(steps=[dict(id="x", operation="list", include=["probe.dm"])]))
    assert query(host, pipeline)["steps"][0]["result"]["status"] == "ok"
    failed = dict(op="dm_query_pipeline", args=dict(steps=[
        dict(id="matches", operation="search", patterns=["/datum"], include=["probe.dm"], emit=True),
        dict(id="missing", operation="read", ranges=[dict(file="missing.dm")])]))
    failure = query(host, failed, maxBytes=1024, error=True)
    assert failure["completedSteps"] == 1 and failure["detail"]["id"] == "missing" and failure["detail"]["error"]
    # The original arguments fit. Binding a long source line must be charged too.
    expanded = dict(op="dm_search_symbols", args={"query": "x" * 64000, "file": {"$ref": "0.sections.0.lines.1.text"}})
    assert "64 KiB" in query(host, text, expanded, error=True)["error"]
    symbols = dict(op="dm_search_symbols", args=dict(query="proc/probe_action", matchMode="exact", compact=True, limit=2))
    page = query(host, {**symbols, "select": ["items.*.line", "items.*.containerName"]})
    view = page["steps"][0]
    assert view["summary"]["nextOffset"] == 2 and view["summary"]["total"] == 3
    assert view["result"]["items.*.line"] == [4, 11] and view["view"] == "selected" and page["warning"]
    # The second step sees the raw rows even if they were packed or projected away.
    for display in ({"emit": True}, {"select": ["total"]}, {}):
        read = dict(op="dm_read_source", args={"file": {"$ref": "0.items.1.file"},
                    "startLine": {"$ref": "0.items.1.line"}, "count": 1})
        data = query(host, {**symbols, **display}, read)
        assert "11: /datum/dm_mcp_reparented/probe_action" in data["steps"][1]["result"]
        if not display:
            assert "result" not in data["steps"][0] and data["steps"][0]["summary"]["nextOffset"] == 2
    context = query(host, dict(op="dm_get_type", args=dict(path="/datum", limit=1), select=["children.*.path"]))
    assert context["steps"][0]["summary"]["pages"]["children"]["nextOffset"] == 1
    definition = dict(op="dm_get_definition", args=dict(file="probe.dm", line=5, column=13))
    refs = dict(op="dm_find_symbol_references", args={"symbolHandle": {"$ref": "0.items.0.symbolHandle"},
                "expectedRevision": {"$ref": "0.revision"}}, select=["accessCounts.read"])
    found = query(host, definition, refs)
    assert found["steps"][1]["result"]["accessCounts.read"] == 1 and not found["steps"][1]["summary"]["complete"]
    assert found["revision"] == page["revision"]
    assert query(host, symbols, {**symbols, "args": {**symbols["args"], "expectedRevision": -1}}, error=True)["step"] == 1
    old = {**symbols, "args": {**symbols["args"], "expectedRevision": page["revision"]}}
    with (root / "probe.dm").open("a", encoding="utf-8") as file:
        file.write("\n/datum/added_after_query\n")
    stale = query(host, old, error=True)
    assert stale["detail"]["revision"] > page["revision"] and "restart" in stale["detail"]["error"]
    assert query(host, symbols)["revision"] > page["revision"]


def check_limits(host):
    step = dict(op="dm_index_status", select=["graphStarts"])
    assert len(query(host, *([step] * 4))["steps"]) == 4
    for bad in ([], [step] * 5, [None], [dict(op="dm_search_text")], [dict(op="dm_index_status", args={"typo": 1})],
                [dict(op="dm_read_source", args={"file": "../probe.dm"})], [dict(op="dm_list_repository")] * 2,
                [dict(op="dm_read_source", args={"file": "probe.dm", "count": "NaN"})],
                [dict(op="dm_search_symbols", args={"query": "x" * 65537})],
                [{**step, "select": ["a.*.b.*"]}], [{**step, "select": ["missing"]}], [{**step, "emit": False}],
                [dict(op="dm_read_source", args={"file": {"$ref": "0.file"}})],
                [step, dict(op="dm_read_source", args={"file": {"$ref": "0.sourceInputFreshness"}})]):
        query(host, *bad, error=True)
    for bad in (dict(maxBytes=1023), dict(maxBytes=131073), dict(timeoutSeconds=0), dict(timeoutSeconds=301)):
        query(host, step, error=True, **bad)
    assert "patterns[0]" in query(host, dict(op="dm_search_text", args=dict(patterns=["["])), error=True)["error"]


def check_cancel(exe, root, cache):
    marker = cache / "nested.signal"
    client = Mcp(exe, root, cache)
    client.env.update(DM_MCP_TOOL_MODE="explore", DM_MCP_MAX_CONCURRENT_TOOL_CALLS="1",
                      DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES="2", DM_MCP_TEST_HANG_SIGNAL_FILE=str(marker))
    with client as host:
        search = dict(op="dm_search_symbols", args=dict(query="probe", limit=1))
        assert query(host, search)["steps"][0]["result"]["total"] > 0
        status = dict(op="dm_index_status")
        host.sequence += 1
        pending = host.sequence
        host.send(dict(id=pending, method="tools/call", params=dict(name="dm_query", arguments=dict(
            steps=[status, dict(op="dm_get_diagnostics", args=dict(mode="parse"))]))))
        deadline = time.monotonic() + 10
        while not marker.exists():
            assert time.monotonic() < deadline, "Nested query never reached the worker"
            time.sleep(.03)
        assert query(host, status, error=True)["code"] == "tool_concurrency_limit"
        host.send(dict(method="notifications/cancelled", params=dict(requestId=pending, reason="cancel nested query")))
        deadline = time.monotonic() + 10
        while True:
            result = host.request("tools/call", dict(name="dm_query", arguments=dict(steps=[status])))
            data = json.loads(result["content"][0]["text"])
            if not result.get("isError"):
                break
            assert data["code"] == "tool_concurrency_limit" and time.monotonic() < deadline, data
            time.sleep(.03)
        state = data["steps"][0]["result"]
        assert state["graphStarts"] == 1 and state["graphDirty"]
        perf = query(host, dict(op="dm_get_performance", select=["processes.semanticWorker"]))
        assert perf["steps"][0]["result"]["processes.semanticWorker"] is None
        for view in ("usage", "steps"):
            rows = query(host, dict(op="dm_get_performance", args=dict(view=view)), tables=False)["steps"][0]["result"]["items"]
            assert sum(row["cancelled"] for row in rows) == 1, rows
            assert (sum(row["rejected"] for row in rows) > 0) == (view == "usage"), rows
        assert query(host, search)["steps"][0]["result"]["total"] > 0
        state = query(host, status)["steps"][0]["result"]
        assert state["graphStarts"] == 2 and not state["graphDirty"]


def main():
    exe = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory() as td:
        root, cache = Path(td) / "fixture", Path(td) / "cache"
        shutil.copytree(Path(__file__).with_name("fixture"), root)
        (root / "notes.md").write_text("Привет 🌍\n" + "я" * 4100 + "\nend\n", encoding="utf-8")
        (root / "binary.txt").write_bytes(b"\0")
        cache.mkdir()
        with Mcp(exe, root, cache) as host:
            full = {t["name"]: t for t in host.request("tools/list", {})["tools"]}
        client = Mcp(exe, root, cache)
        client.env.update(DM_MCP_TOOL_MODE="explore", DM_MCP_ALLOW_BUILD="1", DM_MCP_ALLOW_REFACTOR_WRITE="1")
        with client as host:
            check_catalog(host, full)
            check_limits(host)
            check_results(host, root)
        client = Mcp(exe, root, cache)
        client.env.update(DM_MCP_TOOL_MODE="explore", DM_MCP_TOOL_GROUPS="core")
        with client as host:
            names = host.call("dm_discover")[0]["items"]
            assert len(names) == 8 and "dm_search_symbols" not in names
            config = query(host, dict(op="dm_get_project_config"))["steps"][0]["result"]
            assert config["toolMode"] == "explore"
            assert {g["group"]: g["tools"] for g in unpack(config)["toolGroups"] if g["enabled"]} == {"core": 8}
            query(host, dict(op="dm_search_symbols", args={"query": "proc/test"}), error=True)
            direct_denied(host, "dm_search_symbols")
        invalid = subprocess.run([exe], input=b"", env={**client.env, "DM_MCP_TOOL_MODE": "unknown"},
                                 capture_output=True, timeout=15)
        assert invalid.returncode and b"DM_MCP_TOOL_MODE" in invalid.stderr
        check_cancel(exe, root, cache)
        client = Mcp(exe, root, cache)
        client.env.update(DM_MCP_TOOL_MODE="explore", DM_MCP_TEST_HANG_NATIVE_WORKER_QUERIES="1")
        with client as host:
            op = dict(op="dm_search_symbols", args={"query": "probe"})
            timed = query(host, op, timeoutSeconds=1, error=True)
            assert timed["timedOut"]
            for view in ("usage", "steps"):
                data = query(host, dict(op="dm_get_performance", args=dict(view=view)))["steps"][0]["result"]
                assert data["items"][0]["timeouts"] == 1 and data["totalErrors"] == 1, data
            assert query(host, op)["steps"][0]["result"]["total"] > 0
        print("Explore catalog, read-only groups, projections, parity, references, revision and limits passed.")


if __name__ == "__main__":
    main()
