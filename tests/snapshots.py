import json, os, queue, subprocess, sys, tempfile, threading, time
from pathlib import Path
exe=str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory() as temp:
    root=Path(temp)/"project";root.mkdir()
    storage=Path(temp)/"snapshots";storage.mkdir()
    cache=Path(temp)/"reference-cache";cache.mkdir()
    (root/"probe.dme").write_text('#include "macros.dm"\n#include "other.dm"\n',encoding="utf-8")
    (root/"macros.dm").write_text('#define PROBE_VALUE 1\n#include "nested.dm"\n',encoding="utf-8")
    (root/"nested.dm").write_text('/datum/probe\n    var/value = PROBE_VALUE\n    proc/read()\n        return value\n',encoding="utf-8")
    (root/"other.dm").write_text('// removable source\n',encoding="utf-8")
    env=dict(os.environ,DM_MCP_ROOT=str(root),DM_MCP_SNAPSHOT_DIR=str(storage),DM_MCP_REFERENCE_CACHE_DIR=str(cache),DM_MCP_TOOL_GROUPS="dependencies,semantic")
    for key in ("DM_MCP_CONFIG","DM_MCP_DME","DM_MCP_TREE"):env.pop(key,None)
    class Host:
        def __enter__(self):
            self.p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
            self.q=queue.Queue();self.seq=0
            def reader():
                try:
                    for line in self.p.stdout:self.q.put(json.loads(line))
                finally:self.q.put(None)
            threading.Thread(target=reader,daemon=True).start()
            self.request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="snapshots",version="1")))
            self.p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");self.p.stdin.flush()
            return self
        def request(self,method,params=None):
            self.seq+=1
            self.p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=self.seq,method=method,params=params or {}))+"\n");self.p.stdin.flush()
            while True:
                result=self.q.get(timeout=320)
                assert result is not None,"MCP exited"
                if result.get("id")==self.seq:return result
        def call(self,name,**args):
            result=self.request("tools/call",dict(name=name,arguments=args))
            assert "result" in result and not result["result"].get("isError"),result
            return json.loads(result["result"]["content"][0]["text"])
        def deny(self,name,**args):
            result=self.request("tools/call",dict(name=name,arguments=args))
            assert "error" in result or result["result"].get("isError"),result
        def __exit__(self,*args):
            if self.p.poll() is None:
                self.p.stdin.close()
                try:self.p.wait(timeout=10)
                except subprocess.TimeoutExpired:self.p.kill();self.p.wait(timeout=5)
    with Host() as h:
        assert not h.call("dm_snapshot_info")["exists"]
        fingerprint=h.call("dm_get_semantic_fingerprint",limit=100)
        assert len(fingerprint["fingerprint"])==64 and not fingerprint["semanticReuseAllowed"],fingerprint
        assert fingerprint["sourceFiles"]==4 and fingerprint["trackedObservedFiles"]>=3,fingerprint
        assert fingerprint["externalObservedFiles"]==0 and fingerprint["untrackedObservedFiles"]==0,fingerprint
        assert any(v["file"]=="macros.dm" and v["status"]=="hashed" and len(v["sha256"])==64 for v in fingerprint["observedFiles"]["items"]),fingerprint
        page=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fingerprint["fingerprint"],offset=1,limit=1)
        assert page["fingerprint"]==fingerprint["fingerprint"] and page["observedFiles"]["items"]==fingerprint["observedFiles"]["items"][1:2],page
        assert not h.call("dm_reference_cache_info")["exists"]
        bundle=h.call("dm_reference_cache_capture",files=["nested.dm"])["bundle"]
        assert bundle["fingerprint"]==fingerprint["fingerprint"] and not bundle["semanticReuseAllowed"],bundle
        assert bundle["shards"][0]["file"]=="nested.dm" and bundle["shards"][0]["uses"]>=1,bundle
        assert bundle["schema"]==2 and bundle["hasDependencyManifest"],bundle
        plan=h.call("dm_reference_cache_plan",expectedBundleId=bundle["id"])
        assert plan["status"]=="planned" and plan["changedFiles"]["total"]==0 and not plan["semanticReuseAllowed"],plan
        assert plan["shards"][0]["status"] in ("unchanged_candidate","revalidation_required"),plan
        assert h.call("dm_index_status")["graphStarts"]==0,plan
        assert h.call("dm_reference_cache_info")["bundle"]["id"]==bundle["id"]
        h.deny("dm_reference_cache_capture",files=["nested.dm"])
        saved=h.call("dm_snapshot_capture")["snapshot"]
        assert saved["files"]==4 and saved["includeEdges"]>=3 and saved["macroEdges"]>=1,saved
        h.deny("dm_snapshot_capture")
        same=h.call("dm_snapshot_compare")
        assert same["files"]["total"]==0 and same["analyzerMatches"] and not same["semanticReuseAllowed"],same
    # New host: verify persisted rows and retain the SAME fresh worker.
    with Host() as h:
        assert h.call("dm_index_status")["graphStarts"]==0
        warmed=h.call("dm_reference_cache_validate",expectedBundleId=bundle["id"])
        assert warmed["status"]=="verified_and_warmed" and warmed["workerAdopted"] and warmed["rowsMatch"],warmed
        assert warmed["retainedShards"]==1 and not warmed["persistedRowsImported"] and not warmed["semanticReuseAllowed"],warmed
        assert h.call("dm_index_status")["graphStarts"]==1
        refs=h.call("dm_find_references",file="nested.dm",line=4,column=17)
        assert refs["total"]==1 and refs["annotationFreeFiles"]==1 and refs["referenceScanAnnotationLoads"]==0,refs
        assert h.call("dm_index_status")["graphStarts"]==1
        h.deny("dm_reference_cache_validate",expectedBundleId="wrong")
    old=root/"macros.dm";before=old.stat()
    old.write_text(old.read_text(encoding="utf-8").replace("VALUE 1","VALUE 2"),encoding="utf-8")
    os.utime(old,ns=(before.st_atime_ns,before.st_mtime_ns))
    (root/"other.dm").unlink()
    (root/"added.dm").write_text("// new source\n",encoding="utf-8")
    with Host() as h:
        assert h.call("dm_snapshot_info")["snapshot"]["id"]==saved["id"]
        assert h.call("dm_reference_cache_info")["bundle"]["id"]==bundle["id"]
        plan=h.call("dm_reference_cache_plan",expectedBundleId=bundle["id"],limit=1)
        assert plan["changedFiles"]["total"]==3 and plan["summary"]["rebuildRequired"]==1,plan
        shard=plan["shards"][0]
        assert shard["file"]=="nested.dm" and "historical_dependency_changed" in shard["reasons"],plan
        assert shard["previousSha256"]==shard["currentSha256"] and not shard["semanticReuseAllowed"],plan
        next_plan=h.call("dm_reference_cache_plan",expectedBundleId=bundle["id"],
            expectedSourceFingerprint=plan["sourceFingerprint"],offset=1,limit=1)
        assert next_plan["changedFiles"]["offset"]==1 and next_plan["shards"]==plan["shards"],next_plan
        stale_plan=h.call("dm_reference_cache_plan",expectedBundleId=bundle["id"],expectedSourceFingerprint="bad")
        assert stale_plan["status"]=="source_fingerprint_mismatch",stale_plan
        diff=h.call("dm_snapshot_compare",expectedSnapshot=saved["id"])
        assert diff["summary"]["modified"]==1 and diff["summary"]["removed"]==1 and diff["summary"]["added"]==1,diff
        rows={v["file"].lower():v for v in diff["files"]["items"]}
        assert rows["nested.dm"]["macroUseSites"]>=1 and rows["probe.dme"]["includeDistance"]==1,diff
        assert h.call("dm_index_status")["graphStarts"]==0,"Comparison unexpectedly parsed the AST"
        h.deny("dm_snapshot_compare",expectedFingerprint="bad")
        h.deny("dm_snapshot_capture",expectedSnapshot=saved["id"])
        assert h.call("dm_snapshot_info")["snapshot"]["id"]==saved["id"]
        (root/"other.dm").write_text("// restored\n",encoding="utf-8")
        time.sleep(.3)
        rejected=h.call("dm_reference_cache_validate",expectedBundleId=bundle["id"])
        assert rejected["status"]=="fingerprint_mismatch" and not rejected["workerAdopted"],rejected
        assert h.call("dm_index_status")["graphStarts"]==0
        changed_fingerprint=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fingerprint["fingerprint"])
        assert "error" in changed_fingerprint and changed_fingerprint["fingerprint"]!=fingerprint["fingerprint"],changed_fingerprint
        new=h.call("dm_snapshot_capture",expectedSnapshot=saved["id"])["snapshot"]
        assert new["id"]!=saved["id"],new
        h.deny("dm_snapshot_compare",expectedSnapshot=saved["id"])
        assert h.call("dm_snapshot_compare")["files"]["total"]==0
        replacement=h.call("dm_reference_cache_capture",files=["nested.dm"],expectedBundleId=bundle["id"])["bundle"]
        assert replacement["fingerprint"]!=bundle["fingerprint"] and replacement["id"]!=bundle["id"],replacement
        # A newly added unrelated file has no historical edge. It is still
        # not safe to reuse the existing shard without semantic validation.
        (root/"unobserved.dm").write_text("// new candidate source\\n",encoding="utf-8")
        time.sleep(.3)
        uncertain=h.call("dm_reference_cache_plan",expectedBundleId=replacement["id"])
        assert uncertain["changedFiles"]["total"]==1 and uncertain["summary"]["rebuildRequired"]==0,uncertain
        assert uncertain["shards"][0]["status"]=="revalidation_required" and not uncertain["semanticReuseAllowed"],uncertain
        stored=next(cache.glob("dm-mcp-references-*.json"))
        tampered=json.loads(stored.read_text(encoding="utf-8"))
        tampered["payload"]["fingerprint"]="corrupt"
        stored.write_text(json.dumps(tampered),encoding="utf-8")
        h.deny("dm_reference_cache_info")
        h.deny("dm_reference_cache_validate",expectedBundleId=replacement["id"])
    print("Persistent snapshot cross-process content and dependency checks passed",flush=True)
