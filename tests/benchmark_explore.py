"""Compare full and explore MCP catalogs and three read-only tasks over stdio."""
import argparse
import json
import platform
import shutil
import tempfile
import time
from pathlib import Path

from benchmark_incremental import Mcp


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def unpack(value):
    """Restore compact arrays before comparing source rows and coverage fields."""
    if isinstance(value, list):
        return [unpack(item) for item in value]
    if not isinstance(value, dict):
        return value
    if "$columns" in value and "$rows" in value:
        columns = value["$columns"]
        shared = unpack(value.get("$shared", {}))
        assert len(set(columns)) == len(columns) and not set(columns).intersection(shared)
        return [{**shared, **dict(zip(columns, unpack(row), strict=True))} for row in value["$rows"]]
    return {key: unpack(item) for key, item in value.items()}


def sizes(text, encoder):
    metrics = {"bytes": len(text.encode("utf-8"))}
    if encoder:
        metrics["tokens"] = len(encoder.encode_ordinary(text))
    return metrics


def measure(host, stats, encoder, name, **args):
    params = {"name": name, "arguments": args}
    start = time.perf_counter()
    reply = host.request("tools/call", params)
    elapsed = (time.perf_counter() - start) * 1000
    if reply.get("isError"):
        raise RuntimeError(f"{name}: {reply}")
    assert len(reply["content"]) == 1 and reply["content"][0]["type"] == "text", name
    text = reply["content"][0]["text"]
    stats["calls"] = stats.get("calls", 0) + 1
    stats["wall_ms"] = stats.get("wall_ms", 0) + elapsed
    for side, content in (("request", compact(params)), ("result", text)):
        for unit, count in sizes(content, encoder).items():
            key = f"{side}_{unit}"
            stats[key] = stats.get(key, 0) + count
    if name == "dm_read_source":
        return text
    data = json.loads(text)
    assert not data.get("error"), data
    if name == "dm_query":
        steps = data["steps"]
        assert steps[-1]["op"] == args["steps"][-1]["op"]
        assert all(step.get("result") is None for step in steps[:-1]), "Intermediate payload emitted"
        last = steps[-1]
        result = unpack(last["result"]) if last.get("packed") else last["result"]
        return (result, last["summary"], data["revision"]) if "select" in args["steps"][-1] else result
    return data


def benchmark(args, root, cache, encoder):
    if args.root:
        file, needle, proc = "code/controllers/subsystem.dm", "/datum/controller/subsystem", "fire"
    else:
        file, needle, proc = "probe.dm", "/datum", "probe_action"
    lines = (root / file).read_text(encoding="utf-8-sig").splitlines()
    expected = [(i, line) for i, line in enumerate(lines, 1) if needle in line]
    assert 0 < len(expected) <= 100, "Expected a nonempty single page of matches"
    search = dict(patterns=[needle], include=[file], mode="matches")
    symbols = dict(query=f"proc/{proc}", matchMode="exact", compact=True, limit=1, file=file)
    types = dict(query=needle, matchMode="prefix", compact=True, limit=30)
    report = {
        "platform": platform.platform(), "python": platform.python_version(),
        "project": str(root) if args.root else "fixture", "dme": args.dme,
        "encoding": encoder.name if encoder else None, "file": file, "matching_lines": len(expected),
        "measurement": "Compact UTF-8 tools array and name/arguments, actual content[0].text, "
                       "summed RPC wall time excluding initialization and tokenization. One fresh host per mode.",
    }
    for mode in ("full", "explore"):
        stats = report[mode] = {"search": {}, "symbol_read": {}, "type_paths": {}}
        client = Mcp(args.executable.resolve(), root, cache)
        client.env.update(DM_MCP_TOOL_MODE=mode, DM_MCP_NAVIGATION_BACKEND="native")
        if args.usage_dir:
            client.env["DM_MCP_USAGE_DIR"] = str(args.usage_dir.resolve())
        if args.dme:
            client.env["DM_MCP_DME"] = args.dme
        with client as host:
            start = time.perf_counter()
            catalog = host.request("tools/list", {})
            elapsed = (time.perf_counter() - start) * 1000
            tools = catalog["tools"]
            assert not catalog.get("nextCursor"), "Expected an unpaginated catalog"
            stats["catalog"] = {"tools": len(tools), "wall_ms": elapsed, **sizes(compact(tools), encoder)}
            if mode == "full":
                full_search = measure(host, stats["search"], encoder, "dm_search_text", **search)
                assert full_search["complete"] and full_search["patternTotals"] == [len(expected)]
                page = full_search["results"]
                assert page["nextOffset"] is None and page["total"] == len(expected)
                assert [(row["file"], row["line"], row["text"]) for row in page["items"]] == [
                    (file, i, line) for i, line in expected]
                found = measure(host, stats["symbol_read"], encoder, "dm_search_symbols", **symbols)
                row, = found["items"]
                first = row["line"]
                assert Path(row["file"]).as_posix() == file and row["name"] == proc
                assert f"{proc}(" in lines[first - 1], "Definition does not match source"
                excerpt = measure(host, stats["symbol_read"], encoder, "dm_read_source",
                                  file=row["file"], startLine=first, count=8)
                assert excerpt.splitlines()[1:9] == [f"{i}: {lines[i - 1]}" for i in range(first, first + 8)]
                report["definition_line"] = first
                page = measure(host, stats["type_paths"], encoder, "dm_search_symbols", **types)
                paths = [row["path"] for row in page["items"]]
                assert len(paths) > 1 and all(p == needle or p.startswith(needle + "/") for p in paths)
                report["type_paths"] = len(paths)
            else:
                assert sorted(t["name"] for t in tools) == ["dm_discover", "dm_query"]
                stats["discovery"] = {}
                discovery = measure(host, stats["discovery"], encoder, "dm_discover",
                                    query="dm_search_symbols", schema=True)
                assert "dm_search_symbols" in compact(discovery) and "matchMode" in compact(discovery)
                matches = measure(host, stats["search"], encoder, "dm_query",
                                  steps=[dict(op="dm_search_text", args=search)])
                assert matches == full_search, "Expanded search differs from the full MCP result"
                result = measure(host, stats["symbol_read"], encoder, "dm_query", steps=[
                    dict(op="dm_search_symbols", args=symbols),
                    dict(op="dm_read_source", args={"file": {"$ref": "0.items.0.file"},
                                                    "startLine": {"$ref": "0.items.0.line"}, "count": 8}),
                ])
                assert result == excerpt, "Composed read differs from the direct source excerpt"
                selected, summary, revision = measure(host, stats["type_paths"], encoder, "dm_query",
                    steps=[dict(op="dm_search_symbols", args=types, select=["items.*.path"])])
                assert selected["items.*.path"] == paths and revision == page["revision"]
                for key in ("total", "offset", "nextOffset", "oversizedItem", "partial", "parseErrors"):
                    assert summary[key] == page[key], (key, summary, page)
            # Cross-check the server's measured text bytes with the client.
            # Performance reads are excluded from both workloads.
            if mode == "full":
                usage = host.call("dm_get_performance", view="usage")[0]
            else:
                usage = host.call("dm_query", steps=[dict(op="dm_get_performance", args=dict(view="usage"))])[0]["steps"][0]["result"]
            assert usage["totalCalls"] == sum(task.get("calls", 0) for task in stats.values())
            assert usage["totalBytes"] == sum(task.get("result_bytes", 0) for task in stats.values())
            assert usage["totalErrors"] == 0
    return {**report, "equivalent": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--root", type=Path, help="Read-only BlueMoon checkout. Default uses a temporary fixture.")
    parser.add_argument("--dme", help="Workspace-relative DME override")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--usage-dir", type=Path, help="Export session counters to an existing external directory")
    parser.add_argument("--tokens", action="store_true", help="Use tiktoken o200k_base (may fetch encoding data)")
    args = parser.parse_args()
    encoder = None
    if args.tokens:
        import tiktoken
        encoder = tiktoken.get_encoding("o200k_base")
    with tempfile.TemporaryDirectory(prefix="dm-mcp-explore-") as directory:
        cache = Path(directory) / "cache"
        cache.mkdir()
        root = args.root.resolve() if args.root else Path(directory) / "fixture"
        if not args.root:
            shutil.copytree(Path(__file__).with_name("fixture"), root)
        report = benchmark(args, root, cache, encoder)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    output = json.dumps(report, indent=2)
    args.output.write_text(output + "\n", encoding="utf-8")
    print(output, flush=True)


if __name__ == "__main__":
    main()
