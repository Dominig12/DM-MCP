"""Measure full Object Tree startup versus bounded one-file annotation branching.

This is diagnostic evidence for derived annotation reuse. It is not an
incremental Object Tree benchmark and never authorizes semantic row reuse.
"""
import argparse
import json
import platform
import statistics
import tempfile
from pathlib import Path

from benchmark_incremental import BASE, Mcp, write


def semantic(value):
    """Drop timing/revision fields before exact output comparison."""
    if isinstance(value, dict):
        return {k: semantic(v) for k, v in value.items()
                if k not in ("revision", "lastAnnotationLoad")}
    if isinstance(value, list):
        return [semantic(v) for v in value]
    return value


def source_point(document):
    for item in document.get("items", []):
        if item.get("location") and item.get("kind") in ("type", "var", "proc"):
            return item["location"]
    raise AssertionError("No source-backed document symbol found")


def configure(host, dme):
    host.env.update(DM_MCP_NAVIGATION_BACKEND="native", DM_MCP_SEMANTIC_RESIDENCY="single")
    if dme:
        host.env["DM_MCP_DME"] = dme


def run_pair(exe, root, dme, file_name, type_path, cache_root):
    warm_cache = cache_root / "warm"
    fresh_cache = cache_root / "fresh"
    warm_cache.mkdir(parents=True, exist_ok=True)
    fresh_cache.mkdir(parents=True, exist_ok=True)

    with Mcp(exe, root, warm_cache) as warm:
        configure(warm, dme)
        _, full_parse_rpc_ms = warm.call("dm_preprocessor_info")
        status, _ = warm.call("dm_index_status")
        assert status["graphStarts"] == 1, status
        if not file_name:
            tree, _ = warm.call("dm_get_type", path=type_path, limit=10)
            file_name = tree["location"]["file"]
        document, document_rpc_ms = warm.call("dm_document_symbols", file=file_name, limit=50)
        assert document["lastAnnotationLoad"]["cacheHit"] is False, document
        assert document["lastAnnotationLoad"]["totalLoads"] == 1, document
        branch_ms = document["lastAnnotationLoad"]["branchMs"]
        performance, _ = warm.call("dm_get_performance")
        point = source_point(document)
        origin, origin_rpc_ms = warm.call(
            "dm_get_source_origin", file=file_name, line=point["line"],
            startColumn=max(1, point["column"]), endColumnExclusive=max(1, point["column"]) + 1,
        )
        assert origin["lastAnnotationLoad"]["cacheHit"] is True, origin
        assert origin["lastAnnotationLoad"]["branchMs"] == 0, origin
        assert origin["lastAnnotationLoad"]["totalLoads"] == 1, origin
        repeated, repeated_rpc_ms = warm.call("dm_document_symbols", file=file_name, limit=50)
        assert semantic(repeated) == semantic(document), repeated
        after_repeat, _ = warm.call("dm_get_performance")
        warm_result = {
            "full_parse_rpc_ms": full_parse_rpc_ms,
            "full_parse_worker_ms": performance["startup"]["lastSemanticWorkerMs"],
            "document_rpc_ms": document_rpc_ms,
            "annotation_branch_ms": branch_ms,
            "source_origin_rpc_ms": origin_rpc_ms,
            "repeated_document_rpc_ms": repeated_rpc_ms,
            "annotation_cache_hit": origin["lastAnnotationLoad"]["cacheHit"],
            "annotation_cached_ms": origin["lastAnnotationLoad"]["branchMs"],
            "annotation_loads": document["lastAnnotationLoad"]["totalLoads"],
            "annotation_count": document.get("annotationCount"),
            "document_total": document.get("total"),
            "graph_cache_hits_after_repeat": after_repeat["cache"]["graphHits"],
            "graph_cache_hits_before_repeat": performance["cache"]["graphHits"],
            "worker_peak_rss_bytes": performance["processes"]["semanticWorker"]["peakWorkingSetBytes"],
            "document": document,
            "source_origin": origin,
        }

    with Mcp(exe, root, fresh_cache) as fresh:
        configure(fresh, dme)
        fresh_document, fresh_document_rpc_ms = fresh.call("dm_document_symbols", file=file_name, limit=50)
        fresh_status, _ = fresh.call("dm_index_status")
        assert fresh_status["graphStarts"] == 1, fresh_status
        fresh_performance, _ = fresh.call("dm_get_performance")
        assert fresh_document["lastAnnotationLoad"]["cacheHit"] is False, fresh_document
        assert fresh_document["lastAnnotationLoad"]["totalLoads"] == 1, fresh_document
        fresh_point = source_point(fresh_document)
        fresh_origin, fresh_origin_rpc_ms = fresh.call(
            "dm_get_source_origin", file=file_name, line=fresh_point["line"],
            startColumn=max(1, fresh_point["column"]), endColumnExclusive=max(1, fresh_point["column"]) + 1,
        )
        assert fresh_origin["lastAnnotationLoad"]["cacheHit"] is True, fresh_origin
        assert fresh_origin["lastAnnotationLoad"]["branchMs"] == 0, fresh_origin
        assert semantic(fresh_document) == semantic(document), (fresh_document, document)
        assert semantic(fresh_origin) == semantic(origin), (fresh_origin, origin)
        fresh_result = {
            "document_rpc_ms": fresh_document_rpc_ms,
            "worker_startup_parse_ms": fresh_performance["startup"]["lastSemanticWorkerMs"],
            "annotation_branch_ms": fresh_document["lastAnnotationLoad"]["branchMs"],
            "source_origin_rpc_ms": fresh_origin_rpc_ms,
            "annotation_count": fresh_document.get("annotationCount"),
            "document_total": fresh_document.get("total"),
            "worker_peak_rss_bytes": fresh_performance["processes"]["semanticWorker"]["peakWorkingSetBytes"],
        }
    return {
        "file": file_name,
        "warm": {k: v for k, v in warm_result.items() if k not in ("document", "source_origin")},
        "fresh": fresh_result,
        "equivalence": {"documents": True, "source_origin": True},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--root", type=Path, help="Existing read-only project")
    parser.add_argument("--dme", help="Relative DME for --root (default tgstation.dme if present)")
    parser.add_argument("--file", help="Target .dm file; discovered from --type-path when omitted")
    parser.add_argument("--type-path", default="/datum/bench_leaf")
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs must be positive")
    with tempfile.TemporaryDirectory(prefix="dm-mcp-annotation-bench-") as directory:
        base = Path(directory)
        if args.root:
            root = args.root.resolve()
            dme = args.dme or ("tgstation.dme" if (root / "tgstation.dme").is_file() else None)
            if not dme:
                parser.error("--dme is required when --root has no tgstation.dme")
        else:
            root = base / "fixture"
            root.mkdir()
            write(root, BASE)
            dme = "probe.dme"
            args.type_path = "/datum/bench_leaf"
        samples = []
        for i in range(args.runs):
            cache_root = base / f"run-{i}"
            sample = run_pair(args.executable.resolve(), root, dme, args.file, args.type_path, cache_root)
            samples.append(sample)
            print(f"Finished sample {i + 1}/{args.runs}: "
                  f"annotation branch {sample['warm']['annotation_branch_ms']:.3f} ms, "
                  f"full worker {sample['warm']['full_parse_worker_ms']:.3f} ms", flush=True)
    report = {
        "platform": platform.platform(),
        "python": platform.python_version(),
        "project": "fixture" if args.root is None else str(root),
        "dme": dme,
        "samples": samples,
    }
    if len(samples) > 1:
        report["medians"] = {
            "warm_annotation_branch_ms": statistics.median(s["warm"]["annotation_branch_ms"] for s in samples),
            "warm_document_rpc_ms": statistics.median(s["warm"]["document_rpc_ms"] for s in samples),
            "warm_full_parse_worker_ms": statistics.median(s["warm"]["full_parse_worker_ms"] for s in samples),
            "fresh_document_rpc_ms": statistics.median(s["fresh"]["document_rpc_ms"] for s in samples),
        }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report.get("medians", samples[-1]["warm"]), indent=2), flush=True)


if __name__ == "__main__":
    main()
