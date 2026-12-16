"""Measure fresh vs retained Object Tree and pinned observation pagination."""
import argparse
import json
import platform
import statistics
import tempfile
from pathlib import Path

from benchmark_incremental import BASE, Mcp, write


def run(exe, root, cache, retain, dme, type_path, concurrency, strict):
    with_host = Mcp(exe, root, cache)
    with_host.env.update(DM_MCP_NAVIGATION_BACKEND="native",
                         DM_MCP_SNAPSHOT_HASH_CONCURRENCY=str(concurrency))
    if dme:
        with_host.env["DM_MCP_DME"] = dme
    with with_host as host:
        initial, first_ms = host.call("dm_get_semantic_fingerprint", limit=1, retainWorker=retain)
        assert not initial.get("error") and not initial["semanticReuseAllowed"], initial
        assert not initial["observationReused"], initial
        after_first, _ = host.call("dm_index_status")
        assert after_first["snapshotParseStarts"] == 1, after_first
        assert initial["observedFiles"]["nextOffset"] == 1, initial
        params = {"expectedFingerprint": initial["fingerprint"]} if retain else {}
        page, page_ms = host.call("dm_get_semantic_fingerprint", offset=1, limit=1, **params)
        assert not page.get("error") and not page["semanticReuseAllowed"], page
        assert page["fingerprint"] == initial["fingerprint"], page
        assert page["observedFiles"]["offset"] == 1 and page["observedFiles"]["returned"] == 1, page
        after_page, _ = host.call("dm_index_status")
        result, query_ms = host.call("dm_get_type", path=type_path, limit=10)
        assert not result.get("error"), result
        final, _ = host.call("dm_index_status")
        assert not final["graphDirty"], final
        query_starts = final["graphStarts"] - after_page["graphStarts"]
        parses = final["snapshotParseStarts"] + query_starts
        if not retain:
            assert not page["observationReused"] and not initial["observationWorkerAdopted"], page
            assert parses == 3, final
        elif strict:
            assert initial["observationWorkerAdopted"] and page["observationReused"], (initial, page)
            assert parses == 1 and query_starts == 0, final
        else:
            # Large projects may lack closed inputs or exceed the observation
            # lifetime. Record the fallback, not an artificial speedup.
            assert final["snapshotParseStarts"] == (1 if page["observationReused"] else 2), final
        return {
            "first_ms": first_ms, "page_ms": page_ms, "query_ms": query_ms,
            "total_ms": first_ms + page_ms + query_ms, "native_parse_starts": parses,
            "snapshot_parse_starts": final["snapshotParseStarts"],
            "query_parse_starts": query_starts,
            "worker_adopted": initial["observationWorkerAdopted"],
            "page_reused": page["observationReused"],
            "first_host_metrics": initial["hostMetrics"], "page_host_metrics": page["hostMetrics"],
            "usage": host.usage(),
        }, {
            "fingerprint": initial["fingerprint"], "sourceFingerprint": initial["sourceFingerprint"],
            "first": initial["observedFiles"], "page": page["observedFiles"],
            "type": {key: value for key, value in result.items() if key != "revision"},
        }


def benchmark(args, root, cache, strict):
    samples = []
    for i in range(args.runs):
        # Alternate order to reduce systematic warm filesystem bias.
        pair = {}
        evidence = {}
        for retained in ([False, True] if i % 2 == 0 else [True, False]):
            key = "retained" if retained else "fresh"
            pair[key], evidence[key] = run(args.executable.resolve(), root, cache, retained,
                args.dme, args.type_path, args.hash_concurrency, strict)
        assert evidence["fresh"] == evidence["retained"], "Optimized observation differs from fresh analysis"
        samples.append(pair)
        print(f"Observation pair {i+1}: {pair['fresh']['total_ms']:.1f} vs {pair['retained']['total_ms']:.1f} ms; "
              f"parses {pair['fresh']['native_parse_starts']} vs {pair['retained']['native_parse_starts']}", flush=True)
    medians = {mode: {key: statistics.median(pair[mode][key] for pair in samples)
                     for key in ("first_ms", "page_ms", "query_ms", "total_ms", "native_parse_starts")}
               for mode in ("fresh", "retained")}
    return {"platform": platform.platform(), "python": platform.python_version(),
            "hash_concurrency": args.hash_concurrency, "project": "fixture" if strict else str(root),
            "semantic_equivalence": True, "samples": samples, "medians": medians}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--root", type=Path, help="Existing read-only project (coverage fallback allowed)")
    parser.add_argument("--dme")
    parser.add_argument("--type-path", default="/datum/bench_base")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--hash-concurrency", type=int, default=4, choices=range(1, 9))
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs must be positive")
    with tempfile.TemporaryDirectory(prefix="dm-mcp-observation-bench-") as directory:
        cache = Path(directory) / "cache"
        cache.mkdir()
        root = args.root.resolve() if args.root else Path(directory) / "fixture"
        if not args.root:
            root.mkdir()
            write(root, BASE)
        report = benchmark(args, root, cache, strict=args.root is None)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report["medians"], indent=2), flush=True)


if __name__ == "__main__":
    main()
