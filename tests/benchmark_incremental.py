"""Reproduce the fixture edit matrix against current and baseline MCP builds."""
import argparse
import json
import os
import platform
import queue
import subprocess
import tempfile
import threading
import time
from pathlib import Path


class Mcp:
    def __init__(self, exe, root, cache):
        self.exe = exe
        self.env = {key: value for key, value in os.environ.items() if not key.startswith("DM_MCP_")}
        self.env.update(DM_MCP_ROOT=str(root), DM_MCP_REFERENCE_CACHE_DIR=str(cache))
        self.responses = queue.Queue()
        self.sequence = 0

    def __enter__(self):
        self.process = subprocess.Popen(
            [self.exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            text=True, encoding="utf-8", env=self.env,
        )
        threading.Thread(target=self.read, daemon=True).start()
        self.request("initialize", {
            "protocolVersion": "2025-03-26", "capabilities": {},
            "clientInfo": {"name": "incremental-benchmark", "version": "1"},
        })
        self.send({"method": "notifications/initialized"})
        return self

    def __exit__(self, *_):
        self.process.stdin.close()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)

    def read(self):
        try:
            for line in self.process.stdout:
                self.responses.put(json.loads(line))
        finally:
            self.responses.put(None)

    def send(self, message):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        self.process.stdin.flush()

    def request(self, method, params):
        self.sequence += 1
        self.send({"id": self.sequence, "method": method, "params": params})
        while True:
            response = self.responses.get(timeout=320)
            if response is None:
                raise RuntimeError("MCP exited before replying")
            if response.get("id") == self.sequence:
                return response["result"]

    def call(self, tool, **args):
        started = time.perf_counter()
        result = self.request("tools/call", {"name": tool, "arguments": args})
        if result.get("isError"):
            raise RuntimeError(f"{tool}: {result}")
        return json.loads(result["content"][0]["text"]), (time.perf_counter() - started) * 1000

    def references(self, **page):
        return self.call("dm_find_references", file="leaf.dm", line=4, column=16,
                         referenceFiles=["bulk.dm"], limit=100, **page)

    def all_references(self, first):
        rows = list(first["items"])
        offset = first["nextOffset"]
        while offset is not None:
            page, _ = self.references(offset=offset, expectedRevision=first["revision"])
            assert page["total"] == first["total"] and page["offset"] == len(rows), page
            rows.extend(page["items"])
            offset = page["nextOffset"]
        assert len(rows) == first["total"] and not first["oversizedItem"], first
        return {**semantics(first), "items": rows}

    def usage(self):
        performance, _ = self.call("dm_get_performance")
        return {"startup": performance["startup"], "processes": performance["processes"]}


BASE = {
    "probe.dme": "".join(f'#include "{name}.dm"\n' for name in ("macros", "base", "leaf", "bulk")),
    "macros.dm": "#define EDIT_DELTA 1\n",
    "base.dm": "/datum/bench_base\n    var/marker = 1\n    proc/value()\n        return marker\n"
               "/datum/bench_parent\n    var/marker = 2\n",
    "leaf.dm": "/datum/bench_leaf\n    parent_type = /datum/bench_base\n    proc/read()\n"
               "        return marker + EDIT_DELTA\n",
    "bulk.dm": "/datum/bench_base\n" + "".join(
        f"    proc/bulk_{i}(input)\n        var/result = input + marker\n        return result + marker\n"
        for i in range(600)
    ),
}

EDITS = {
    "procedure_body": {"leaf.dm": BASE["leaf.dm"].replace("marker +", "marker -")},
    "declaration": {"base.dm": BASE["base.dm"].replace("var/marker = 1", "var/const/marker = 1")},
    "procedure_signature": {"base.dm": BASE["base.dm"].replace("proc/value()", "proc/value(input)")},
    "macro": {"macros.dm": "#define EDIT_DELTA 2\n"},
    "inheritance": {"leaf.dm": BASE["leaf.dm"].replace("= /datum/bench_base", "= /datum/bench_parent")},
    "bulk_sources": {
        "bulk.dm": BASE["bulk.dm"].replace("result + marker", "result - marker"),
        "base.dm": BASE["base.dm"].replace("var/marker = 1", "var/marker = 5"),
        **{f"new_{i}.dm": f"/datum/bench_extra_{i}\n" for i in range(128)},
    },
}


def write(root, files):
    for name, contents in files.items():
        (root / name).write_bytes(contents.encode())


def semantics(result):
    return {key: result.get(key) for key in ("status", "symbol", "items", "total", "accessCounts")}


def query_stats(result, milliseconds):
    index = result["semanticReferenceIndex"]
    attempts = index["hits"] + index["builds"]
    return {"query_ms": milliseconds, "reference_builds": index["builds"],
            "reference_hits": index["hits"], "reference_hit_fraction": index["hits"] / attempts if attempts else None,
            "reference_batch_hit": result.get("referenceCache", {}).get("hit"),
            "restored_shards": index.get("restoredFiles", 0), "resident_shards": index["files"],
            "annotation_loads": result["referenceScanAnnotationLoads"]}


def run(exe, repeats, restore):
    with tempfile.TemporaryDirectory(prefix="dm-mcp-bench-") as directory:
        root = Path(directory) / "project"
        cache = Path(directory) / "cache"
        root.mkdir()
        cache.mkdir()
        write(root, BASE)
        with Mcp(exe, root, cache) as host:
            first, latency = host.references()
            cold = {**query_stats(first, latency), **host.usage()}
            queries = [host.references() for _ in range(repeats)]
            assert all(semantics(result) == semantics(first) for result, _ in queries)
            repeated = [query_stats(result, ms) for result, ms in queries]
            captured, capture_ms = host.call("dm_reference_cache_capture", files=["leaf.dm", "bulk.dm"])
        bundle = captured["bundle"]
        warm_args = {"restore": True} if restore else {}
        with Mcp(exe, root, cache) as host:
            warm, warm_ms = host.call("dm_reference_cache_validate", expectedBundleId=bundle["id"], **warm_args)
            assert warm["workerAdopted"], warm
            result, latency = host.references()
            assert semantics(result) == semantics(first)
            warmed_query = {**query_stats(result, latency), **host.usage()}
        changes = {}
        for scenario, edit in EDITS.items():
            with Mcp(exe, root, cache) as host:
                warmup, _ = host.call("dm_reference_cache_validate", expectedBundleId=bundle["id"], **warm_args)
                assert warmup["workerAdopted"], warmup
                write(root, edit)
                # Exclude filesystem notification settling from RPC timings.
                time.sleep(0.35)
                plan, plan_ms = host.call("dm_reference_cache_plan", expectedBundleId=bundle["id"])
                validation, validation_ms = (None, None)
                if restore:
                    validation, validation_ms = host.call("dm_reference_cache_validate",
                                                          expectedBundleId=bundle["id"], restore=True, selective=True)
                result, latency = host.references()
                changes[scenario] = {"plan_ms": plan_ms, "plan": plan["summary"], "changed_files": plan["changedFiles"]["total"],
                                     "validation_ms": validation_ms, "validation": validation,
                                     **query_stats(result, latency), **host.usage()}
                actual_rows = host.all_references(result)
            with Mcp(exe, root, cache) as clean:
                clean_result, clean_ms = clean.references()
                assert actual_rows == clean.all_references(clean_result), scenario
                changes[scenario]["clean"] = query_stats(clean_result, clean_ms)
            if restore and captured.get("editObservation") is not None:
                if scenario == "procedure_body":
                    assert validation["status"] == "selective" and validation["retainedShards"] == 1, validation
                    assert validation["selectiveInvalidation"]["invalidatedShards"] == ["leaf.dm"], validation
                    assert changes[scenario]["reference_builds"] == 1 and changes[scenario]["clean"]["reference_builds"] == 2
                else:
                    assert validation["status"] == "rebuild_required" and not validation["persistedRowsImported"], validation
                    assert validation["workerAdopted"] and changes[scenario]["reference_builds"] == 2, validation
                    reason = {"macro": "preprocessor_changed", "bulk_sources": "source_set_or_config_changed"}.get(
                        scenario, "declaration_changed")
                    assert validation["editObservationStatus"] == reason, validation
            write(root, {name: BASE[name] for name in edit if name in BASE})
            for name in edit.keys() - BASE.keys():
                (root / name).unlink()
        return {"cold": cold, "repeated": repeated, "bundle_bytes": bundle["bytes"], "capture_ms": capture_ms,
                "capture_metrics": captured.get("metrics"), "capture_host_metrics": captured.get("hostMetrics"), "warm_ms": warm_ms, "warm_metrics": warm.get("metrics"), "warm_host_metrics": warm.get("hostMetrics"),
                "warm_query": warmed_query, "edit_matrix": changes}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--baseline", type=Path, help="Local build of the previous revision")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--repeats", type=int, default=5)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.runs < 1 or args.repeats < 1:
        parser.error("--runs and --repeats must be positive")
    report = {"platform": platform.platform(), "python": platform.python_version(), "samples": {}}
    for i in range(args.runs):
        if args.baseline:
            report["samples"].setdefault("baseline", []).append(run(args.baseline.resolve(), args.repeats, False))
        report["samples"].setdefault("current", []).append(run(args.executable.resolve(), args.repeats, True))
        args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        print(f"Finished sample {i + 1}/{args.runs}", flush=True)


if __name__ == "__main__":
    main()
