import hashlib, json, os, queue, re, subprocess, sys, tempfile, threading, time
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
        def call(self,tool,**args):
            result=self.request("tools/call",dict(name=tool,arguments=args))
            assert "result" in result and not result["result"].get("isError"),result
            return json.loads(result["result"]["content"][0]["text"])
        def deny(self,tool,**args):
            result=self.request("tools/call",dict(name=tool,arguments=args))
            assert "error" in result or result["result"].get("isError"),result
        def __exit__(self,*args):
            if self.p.poll() is None:
                self.p.stdin.close()
                try:self.p.wait(timeout=10)
                except subprocess.TimeoutExpired:self.p.kill();self.p.wait(timeout=5)
    env["DM_MCP_SNAPSHOT_HASH_CONCURRENCY"]="1"
    with Host() as h:
        assert not h.call("dm_snapshot_info")["exists"]
        fingerprint=h.call("dm_get_semantic_fingerprint",limit=100)
        assert len(fingerprint["fingerprint"])==64 and not fingerprint["semanticReuseAllowed"],fingerprint
        assert not fingerprint["observationReused"] and fingerprint["observationAgeMs"] is None,fingerprint
        assert fingerprint["sourceFiles"]==4 and fingerprint["trackedObservedFiles"]>=3,fingerprint
        assert fingerprint["externalObservedFiles"]==0 and fingerprint["untrackedObservedFiles"]==0,fingerprint
        assert any(v["file"]=="macros.dm" and v["status"]=="hashed" and len(v["sha256"])==64 for v in fingerprint["observedFiles"]["items"]),fingerprint
        page=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fingerprint["fingerprint"],offset=1,limit=1)
        assert page["fingerprint"]==fingerprint["fingerprint"] and page["observedFiles"]["items"]==fingerprint["observedFiles"]["items"][1:2],page
        assert page["observationReused"] and 0<=page["observationAgeMs"]<30000 and not page["semanticReuseAllowed"],page
        assert not h.call("dm_reference_cache_info")["exists"]
        bundle=h.call("dm_reference_cache_capture",files=["nested.dm"])["bundle"]
        assert bundle["fingerprint"]==fingerprint["fingerprint"] and not bundle["semanticReuseAllowed"],bundle
        assert bundle["shards"][0]["file"]=="nested.dm" and bundle["shards"][0]["uses"]>=1,bundle
        assert bundle["schema"]==4 and bundle["hasDependencyManifest"] and len(bundle["macroCandidateFingerprint"])==64,bundle
        assert len(bundle["semanticDependencyFingerprint"])==64,bundle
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
    # Change hashing concurrency across processes: fingerprints and saved
    # semantic rows must remain identical regardless of completion order.
    env["DM_MCP_SNAPSHOT_HASH_CONCURRENCY"]="4"
    with Host() as h:
        parallel=h.call("dm_get_semantic_fingerprint",limit=100,expectedFingerprint=fingerprint["fingerprint"])
        assert parallel["fingerprint"]==fingerprint["fingerprint"] and parallel["sourceFingerprint"]==fingerprint["sourceFingerprint"],parallel
        assert parallel["observedFiles"]==fingerprint["observedFiles"],parallel
        assert parallel["hostMetrics"]["hashConcurrency"]==4 and not parallel["observationReused"],parallel
        h.call("dm_get_macro_dependencies",name="PROBE_VALUE")
        prior=h.call("dm_index_status")
        cached=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fingerprint["fingerprint"],offset=1,limit=1)
        assert cached["observationReused"] and not cached["semanticReuseAllowed"],cached
        status=h.call("dm_index_status")
        assert status["graphStarts"]==prior["graphStarts"] and status["graphRevision"]==prior["graphRevision"] and not status["graphDirty"],status
        fresh=h.call("dm_get_semantic_fingerprint",limit=100)
        assert not fresh["observationReused"] and fresh["fingerprint"]==fingerprint["fingerprint"],fresh
        source=root/"macros.dm"
        raw=source.read_bytes();stat=source.stat()
        try:
            changed=raw.replace(b"PROBE_VALUE 1",b"PROBE_VALUE 2")
            assert changed!=raw and len(changed)==len(raw)
            source.write_bytes(changed)
            os.utime(source,ns=(stat.st_atime_ns,stat.st_mtime_ns))
            # Wait for the write and timestamp-change notifications before
            # asking for a deterministic stale-fingerprint result.
            time.sleep(.3)
            stale=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fresh["fingerprint"])
            assert "error" in stale and not stale["observationReused"] and stale["fingerprint"]!=fresh["fingerprint"],stale
        finally:
            source.write_bytes(raw)
            os.utime(source,ns=(stat.st_atime_ns,stat.st_mtime_ns))
    # Explicitly keep a verified fresh Object Tree, not cached semantic
    # rows. The next graph query must use the same worker.
    with Host() as h:
        retained=h.call("dm_get_semantic_fingerprint",retainWorker=True)
        assert retained["observationWorkerAdopted"] and not retained["observationReused"],retained
        assert not retained["semanticReuseAllowed"],retained
        status=h.call("dm_index_status")
        assert status["graphStarts"]==1 and status["snapshotParseStarts"]==1 and not status["graphDirty"],status
        h.call("dm_get_macro_dependencies",name="PROBE_VALUE")
        assert h.call("dm_index_status")["graphStarts"]==1
        page=h.call("dm_get_semantic_fingerprint",expectedFingerprint=retained["fingerprint"],offset=1,limit=1)
        assert page["observationReused"] and not page["observationWorkerAdopted"],page
        status=h.call("dm_index_status")
        assert status["graphStarts"]==1 and status["snapshotParseStarts"]==1,status
        # A stale pin must never adopt the candidate worker.
        rejected=h.call("dm_get_semantic_fingerprint",expectedFingerprint="0"*64,retainWorker=True)
        assert "error" in rejected and not rejected["observationReused"],rejected
        status=h.call("dm_index_status")
        assert status["graphStarts"]==1 and status["graphDirty"],status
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
    with Host() as h:
        restored=h.call("dm_reference_cache_validate",expectedBundleId=bundle["id"],restore=True)
        assert restored["status"]=="restored" and restored["persistedRowsImported"],restored
        assert restored["retainedShards"]==1 and restored["metrics"]["shardBuilds"]==0,restored
        assert all(restored["hostMetrics"][key]>=0 for key in ("beforeScanMs","afterScanMs","verificationMs")),restored
        assert 1<=restored["hostMetrics"]["hashConcurrency"]<=8,restored
        assert restored["metrics"]["projectionAssemblyMs"]>=0,restored
        traffic=restored["metrics"]["ipc"]
        assert traffic["queryCount"]>=2 and traffic["requestBytes"]>0 and traffic["responseBytes"]>0 and traffic["maxFrameBytes"]==32*1024*1024,restored
        restored_refs=h.call("dm_find_references",file="nested.dm",line=4,column=17)
        assert restored_refs["items"]==refs["items"] and restored_refs["symbol"]==refs["symbol"],restored_refs
        assert restored_refs["semanticReferenceIndex"]["restoredFiles"]==1,restored_refs
        assert restored_refs["semanticReferenceIndex"]["builds"]==0 and restored_refs["referenceScanAnnotationLoads"]==0,restored_refs
        assert h.call("dm_index_status")["graphStarts"]==1
    with Host() as h:
        # Preserve the JSON encoding and refresh both digests. The invalid
        # source coordinate must still fail the native restore validator.
        original_path=next(cache.glob("dm-mcp-references-*.json"))
        raw=original_path.read_bytes()
        payload=raw.split(b',"payload":',1)[1][:-1]
        start=payload.index(b'"shards":[')+len(b'"shards":[')
        end=start+json.JSONDecoder().raw_decode(payload[start:].decode("ascii"))[1]
        shard=payload[start:end]
        corrupt=re.sub(rb'("start":\{"column":\d+,"line":)\d+',rb'\g<1>99999999',shard,count=1)
        assert corrupt!=shard
        tampered=(payload[:start]+corrupt+payload[end:]).replace(
            hashlib.sha256(shard).hexdigest().encode(),hashlib.sha256(corrupt).hexdigest().encode())
        tampered_id=hashlib.sha256(tampered).hexdigest()
        original_path.write_bytes(b'{"sha256":"'+tampered_id.encode()+b'","payload":'+tampered+b"}")
        try:
            h.deny("dm_reference_cache_validate",expectedBundleId=tampered_id,restore=True)
            assert h.call("dm_index_status")["graphStarts"]==0
        finally:
            original_path.write_bytes(raw)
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
        rejected_restore=h.call("dm_reference_cache_validate",expectedBundleId=bundle["id"],restore=True)
        assert rejected_restore["status"]=="fingerprint_mismatch" and not rejected_restore["persistedRowsImported"],rejected_restore
        assert h.call("dm_index_status")["graphStarts"]==0
        changed_fingerprint=h.call("dm_get_semantic_fingerprint",expectedFingerprint=fingerprint["fingerprint"])
        assert "error" in changed_fingerprint and changed_fingerprint["fingerprint"]!=fingerprint["fingerprint"],changed_fingerprint
        new=h.call("dm_snapshot_capture",expectedSnapshot=saved["id"])["snapshot"]
        assert new["id"]!=saved["id"],new
        h.deny("dm_snapshot_compare",expectedSnapshot=saved["id"])
        assert h.call("dm_snapshot_compare")["files"]["total"]==0
        old_path=next(cache.glob("dm-mcp-references-*.json"))
        abandoned=cache/(old_path.name+"."+("a"*32)+".tmp")
        recent=cache/(old_path.name+"."+("b"*32)+".tmp")
        abandoned.write_bytes(b"old")
        recent.write_bytes(b"recent")
        two_days_ago=time.time()-2*86400
        os.utime(abandoned,(two_days_ago,two_days_ago))
        replacement=h.call("dm_reference_cache_capture",files=["nested.dm"],expectedBundleId=bundle["id"])["bundle"]
        assert not abandoned.exists() and recent.read_bytes()==b"recent"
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

    # Independent provider, inheritance and call paths. Only selected files
    # contribute resolved reference/call edges, including negative evidence.
    graph_cache=Path(temp)/"graph-cache";graph_cache.mkdir()
    env["DM_MCP_REFERENCE_CACHE_DIR"]=str(graph_cache)
    graph_files=("base","middle","leaf","grandchild","global","unrelated","with_include")
    (root/"probe.dme").write_text("".join(f'#include "{name}.dm"\n' for name in graph_files)+
                                 '#include "included.dmm"\n',encoding="utf-8")
    (root/"included.dmm").write_bytes(b"initial included map")
    (root/"unobserved.dmm").write_bytes(b"initial unobserved map")
    (root/"base.dm").write_text(
        "/datum/planner_base\n    var/marker = 1\n    proc/sample()\n        return marker\n",encoding="utf-8")
    (root/"middle.dm").write_text(
        "/datum/planner_middle\n    parent_type = /datum/planner_base\n    marker = 2\n    sample()\n        return ..()\n",
        encoding="utf-8")
    (root/"leaf.dm").write_text(
        "/datum/planner_leaf\n    parent_type = /datum/planner_middle\n    proc/read(datum/planner_base/peer)\n"
        "        var/type_path = /datum/planner_base\n        call(src, \"dynamic\")()\n"
        "        return marker + peer.sample() + planner_global()\n",encoding="utf-8")
    (root/"global.dm").write_text("/proc/planner_global()\n    return 3\n",encoding="utf-8")
    (root/"grandchild.dm").write_text("/datum/planner_grandchild\n    parent_type = /datum/planner_leaf\n",encoding="utf-8")
    (root/"unrelated.dm").write_text("/datum/planner_unrelated\n",encoding="utf-8")
    (root/"with_include.dm").write_text('#include "extra_include.dm"\n/datum/planner_includer\n',encoding="utf-8")
    (root/"extra_include.dm").write_text("/datum/planner_extra\n",encoding="utf-8")
    with Host() as h:
        graph_capture=h.call("dm_reference_cache_capture",files=["leaf.dm","unrelated.dm","grandchild.dm","with_include.dm"])
        graph_bundle=graph_capture["bundle"]
        fingerprints=graph_capture["editObservation"]
        assert fingerprints["version"]==1 and len(fingerprints["declarations"])==64,fingerprints
        args=dict(expectedBundleId=graph_bundle["id"])
        providers=h.call("dm_reference_cache_plan",**args,dependencyFile="leaf.dm",limit=100)
        assert providers["semanticDependencies"]["unresolvedCalls"]>=1,providers
        edges=providers["dependencyEdges"]["items"]
        kinds={edge["kind"] for edge in edges}
        assert {"inheritance","resolved_reference","call_candidate","call_exact"}<=kinds,edges
        identity=next(edge["providerSymbol"] for edge in edges if edge["kind"]=="call_exact")
        reverse=h.call("dm_reference_cache_plan",**args,dependencySymbolId=identity,dependencyDirection="dependents")
        assert any(edge["dependent"]=="leaf.dm" and edge["kind"]=="call_exact" for edge in reverse["dependencyEdges"]["items"]),reverse
        middle=h.call("dm_reference_cache_plan",**args,dependencyFile="middle.dm",limit=100)["dependencyEdges"]["items"]
        assert {"field_override","procedure_override"}<={edge["kind"] for edge in middle},middle
        base=h.call("dm_reference_cache_plan",**args,dependencyFile="base.dm",limit=100)["dependencyEdges"]["items"]
        assert any(edge["provider"]=="middle.dm" and edge["kind"]=="dispatch_override_candidate" for edge in base),base
        first=h.call("dm_reference_cache_plan",**args,dependencyFile="leaf.dm",limit=1)
        second=h.call("dm_reference_cache_plan",**args,dependencyFile="leaf.dm",limit=1,
                      dependencyOffset=first["dependencyEdges"]["nextOffset"],expectedSourceFingerprint=first["sourceFingerprint"])
        assert first["dependencyEdges"]["items"]+second["dependencyEdges"]["items"]==edges[:2],second
        h.deny("dm_reference_cache_plan",**args,dependencyFile="../leaf.dm")
        h.deny("dm_reference_cache_plan",**args,dependencyFile="leaf.dm",dependencySymbolId=identity)

        (root/"unobserved.dmm").write_bytes(b"changed unobserved map")
        time.sleep(.3)
        map_restore=h.call("dm_reference_cache_validate",**args,restore=True)
        assert map_restore["persistedRowsImported"] and map_restore["retainedShards"]==4,map_restore
        assert not map_restore["wholeWorkspaceFingerprintMatches"],map_restore
        (root/"included.dmm").write_bytes(b"changed included map")
        time.sleep(.3)
        included=h.call("dm_reference_cache_validate",**args,restore=True)
        assert included["status"]=="fingerprint_mismatch" and not included["workerAdopted"],included
        (root/"included.dmm").write_bytes(b"initial included map")
        (root/"unobserved.dmm").write_bytes(b"initial unobserved map")

        # A changed provider must invalidate a byte-identical consumer. A
        # file outside observed edges can still acquire a new binding.
        started_workers=h.call("dm_index_status")["graphStarts"]
        (root/"global.dm").write_text("/proc/planner_global()\n    return 4\n",encoding="utf-8")
        time.sleep(.3)
        edited=h.call("dm_reference_cache_plan",**args)
        shard_by_file={shard["file"]:shard for shard in edited["shards"]}
        leaf,unrelated=shard_by_file["leaf.dm"],shard_by_file["unrelated.dm"]
        assert leaf["status"]=="rebuild_required" and leaf["previousSha256"]==leaf["currentSha256"],edited
        assert leaf["historicalWitness"]["via"]["kind"]=="call_exact",edited
        assert shard_by_file["grandchild.dm"]["historicalWitness"]["distance"]==2,edited
        assert shard_by_file["grandchild.dm"]["historicalWitness"]["changedProvider"]=="global.dm",edited
        assert unrelated["status"]=="revalidation_required" and edited["nextSemanticAction"]=="full_reparse",edited
        assert h.call("dm_index_status")["graphStarts"]==started_workers,edited

        provider_only=h.call("dm_reference_cache_validate",**args,restore=True,selective=True)
        assert provider_only["status"]=="selective" and provider_only["retainedShards"]==3,provider_only
        assert provider_only["selectiveInvalidation"]["invalidatedShards"]==["with_include.dm"],provider_only
        assert provider_only["selectiveInvalidation"]["changedImplementationFiles"]==["global.dm"],provider_only
        assert provider_only["editObservation"]["declarations"]==fingerprints["declarations"],provider_only
        assert provider_only["editObservation"]["implementationScope"]=="selected_and_changed",provider_only

        leaf_source=(root/"leaf.dm").read_bytes()
        (root/"leaf.dm").write_bytes(leaf_source.replace(b"return marker +",b"return peer.marker +"))
        time.sleep(.3)
        selective=h.call("dm_reference_cache_validate",**args,restore=True,selective=True)
        assert selective["status"]=="selective" and selective["retainedShards"]==2,selective
        assert selective["metrics"]["shardBuilds"]==0 and selective["selectiveInvalidation"]["invalidatedShards"]==[
            "leaf.dm","with_include.dm"],selective
        assert [1,"proc","/datum/planner_leaf","read",0] in [
            json.loads(identity) for identity in selective["selectiveInvalidation"]["changedProcedures"]
        ],selective
        retained=h.call("dm_export_reference_shard",file="grandchild.dm",limit=100,expectedRevision=selective["revision"])
        rebuilt=h.call("dm_export_reference_shard",file="leaf.dm",limit=100,expectedRevision=selective["revision"])
        assert retained["cacheHit"] and not rebuilt["cacheHit"],(retained,rebuilt)
        assert rebuilt["semanticReferenceIndex"]["builds"]==1 and rebuilt["semanticReferenceIndex"]["restoredFiles"]==2,rebuilt
        with Host() as clean:
            for path, observed in (("leaf.dm",rebuilt),("grandchild.dm",retained)):
                rebuilt_clean=clean.call("dm_export_reference_shard",file=path,limit=100)
                assert observed["uses"]==rebuilt_clean["uses"] and observed["candidateCounts"]==rebuilt_clean["candidateCounts"],path

        (root/"middle.dm").write_text("/datum/planner_middle\n    parent_type = /datum\n    var/marker = 2\n",encoding="utf-8")
        time.sleep(.3)
        started_workers=h.call("dm_index_status")["graphStarts"]
        edited=h.call("dm_reference_cache_plan",**args)
        leaf=next(shard for shard in edited["shards"] if shard["file"]=="leaf.dm")
        assert leaf["status"]=="rebuild_required" and h.call("dm_index_status")["graphStarts"]==started_workers,edited
        incompatible=h.call("dm_reference_cache_validate",**args,restore=True,selective=True)
        assert incompatible["status"]=="rebuild_required" and incompatible["workerAdopted"],incompatible
        assert not incompatible["persistedRowsImported"] and h.call("dm_index_status")["graphStarts"]==started_workers+1,incompatible
        assert incompatible["editObservation"]["declarations"]!=fingerprints["declarations"],incompatible

        (root/"unrelated.dm").unlink()
        dme=root/"probe.dme"
        dme.write_bytes(dme.read_bytes().replace(b'#include "unrelated.dm"',b''))
        time.sleep(.3)
        removed=h.call("dm_reference_cache_validate",**args,restore=True,selective=True)
        assert removed["status"]=="rebuild_required" and not removed["persistedRowsImported"],removed
        assert removed["editObservationStatus"]=="source_set_or_config_changed",removed

        # Changing a schema-valid graph while recomputing the envelope
        # checksum must still fail the independent dependency fingerprint.
        graph_path=next(graph_cache.glob("dm-mcp-references-*.json"))
        raw=graph_path.read_bytes()
        payload=raw.split(b',"payload":',1)[1][:-1]
        changed_payload=payload.replace(b'"kind":"call_exact"',b'"kind":"call_candidate"',1)
        assert changed_payload!=payload
        def rewrap(payload):
            bundle_id=hashlib.sha256(payload).hexdigest()
            graph_path.write_bytes(b'{"sha256":"'+bundle_id.encode()+b'","payload":'+payload+b"}")
            return bundle_id
        changed_id=rewrap(changed_payload)
        assert h.call("dm_reference_cache_info")["bundle"]["id"]==changed_id
        h.deny("dm_reference_cache_plan",expectedBundleId=changed_id)
        legacy_id=rewrap(payload.replace(b'"schema":4',b'"schema":3',1))
        h.deny("dm_reference_cache_plan",expectedBundleId=legacy_id)
        h.deny("dm_reference_cache_validate",expectedBundleId=legacy_id,restore=True)
    # Separate project: changed macro provider has no direct physical use
    # in the consumer; its dependent macro does. Keep the historical worker.
    root=Path(temp)/"macro-impact";root.mkdir()
    (root/"probe.dme").write_text('#include "provider.dm"\n#include "wrapper.dm"\n#include "consumer.dm"\n',encoding="utf-8")
    (root/"provider.dm").write_text("#define IMPACT_LEAF 7\n",encoding="utf-8")
    (root/"wrapper.dm").write_text("#define IMPACT_MIDDLE IMPACT_LEAF\n#define IMPACT_ROOT IMPACT_MIDDLE\n",encoding="utf-8")
    (root/"consumer.dm").write_text("/datum/impact_probe\n    var/value = IMPACT_ROOT\n",encoding="utf-8")
    env["DM_MCP_ROOT"]=str(root)
    with Host() as h:
        saved_impact=h.call("dm_snapshot_capture")["snapshot"]
        macro_bundle=h.call("dm_reference_cache_capture",files=["consumer.dm"])["bundle"]
        assert saved_impact["schema"]==2,saved_impact
        projection=saved_impact["replacementCandidates"]
        assert projection["definitions"]>=3 and projection["uses"]>=1 and projection["edges"]>=2,projection
        assert len(projection["fingerprint"])==64,projection
    with Host() as h:
        baseline=h.call("dm_get_macro_dependencies",name="IMPACT_LEAF",direction="incoming")
        revision=baseline["revision"]
        started=h.call("dm_index_status")["graphStarts"]
        (root/"provider.dm").write_text("#define IMPACT_LEAF 8\n",encoding="utf-8")
        for _ in range(50):
            journal=h.call("dm_get_index_changes",after=revision)
            if any(row["file"]=="provider.dm" for row in journal["events"]):break
            time.sleep(.1)
        assert any(row["file"]=="provider.dm" for row in journal["events"]),journal
        impact=h.call("dm_get_index_change_impact",expectedBaseRevision=revision)
        candidate=impact["analysis"]["replacementCandidateImpact"]
        assert impact["historicalSnapshot"] and impact["fullReparseRequired"],impact
        assert candidate["rootMacroNames"]==1 and candidate["candidateDependentNames"]==2,candidate
        assert not candidate["complete"] and not candidate["semanticReuseAllowed"],candidate
        assert not candidate["walkLimited"] and not candidate["useScanLimited"],candidate
        row=next(row for row in candidate["files"]["items"] if Path(row["file"]).name=="consumer.dm")
        assert row["candidateUseAnnotations"]==1 and row["witness"]==["IMPACT_LEAF","IMPACT_MIDDLE","IMPACT_ROOT"],row
        assert all(not edge["targetDefinitionResolved"] for edge in row["witnessEdges"]),row
        assert h.call("dm_index_status")["graphStarts"]==started,impact
    with Host() as h:
        assert h.call("dm_index_status")["graphStarts"]==0
        plan=h.call("dm_reference_cache_plan",expectedBundleId=macro_bundle["id"])
        shard=plan["shards"][0]
        assert "historical_macro_candidate_changed" in shard["reasons"] and not shard["semanticReuseAllowed"],plan
        assert shard["status"] in ("revalidation_required","rebuild_required"),shard
        assert shard["macroCandidateWitness"]["witness"]==["IMPACT_LEAF","IMPACT_MIDDLE","IMPACT_ROOT"],shard
        assert plan["macroCandidateImpact"]["affectedFiles"]>=1 and not plan["macroCandidateImpact"]["semanticReuseAllowed"],plan
        assert h.call("dm_index_status")["graphStarts"]==0,plan
        diff=h.call("dm_snapshot_compare",expectedSnapshot=saved_impact["id"])
        candidate=diff["replacementCandidateImpact"]
        assert candidate["rootMacroNames"]==1 and candidate["candidateDependentNames"]==2,candidate
        assert not candidate["complete"] and not candidate["semanticReuseAllowed"] and not diff["semanticReuseAllowed"],diff
        row=next(row for row in candidate["files"]["items"] if row["file"]=="consumer.dm")
        assert row["candidateUseAnnotations"]==1 and row["witness"]==["IMPACT_LEAF","IMPACT_MIDDLE","IMPACT_ROOT"],row
        assert h.call("dm_index_status")["graphStarts"]==0,diff
        snapshot_path=next(path for path in storage.glob("dm-mcp-*.json")
            if Path(json.loads(path.read_bytes())["root"]).samefile(root))
        raw=snapshot_path.read_bytes()
        tampered=json.loads(raw)
        tampered["replacementCandidates"]["edges"][0]["to"]="ALTERED_MACRO"
        snapshot_path.write_text(json.dumps(tampered),encoding="utf-8")
        try:
            h.deny("dm_snapshot_compare")
        finally:
            snapshot_path.write_bytes(raw)
        for malformed in ("old_schema","missing_projection"):
            incompatible=json.loads(raw)
            if malformed=="old_schema":incompatible["schema"]=1
            else:
                del incompatible["replacementCandidates"]
                del incompatible["replacementCandidateFingerprint"]
            snapshot_path.write_text(json.dumps(incompatible),encoding="utf-8")
            try:
                h.deny("dm_snapshot_compare")
            finally:
                snapshot_path.write_bytes(raw)
    # A replacement value edit alone need not alter the candidate graph.
    with Host() as h:
        fresh=h.call("dm_snapshot_compare",expectedSnapshot=saved_impact["id"],compareFresh=True)
        comparison=fresh["freshReplacementComparison"]
        assert comparison["status"]=="compared" and comparison["observedProjectionEqual"],comparison
        assert not comparison["semanticReuseAllowed"] and not fresh["semanticReuseAllowed"],fresh
        combined=next(row for row in comparison["combinedCandidateImpact"]["items"] if row["file"]=="consumer.dm")
        assert combined["previousCandidate"]==combined["currentCandidate"] and combined["previousCandidate"]["candidateUseAnnotations"]==1,combined
    # Change graph edges and usage counts without replacing the saved baseline.
    (root/"wrapper.dm").write_text("#define IMPACT_MIDDLE IMPACT_LEAF\n#define IMPACT_ROOT IMPACT_LEAF\n#define IMPACT_NEW IMPACT_LEAF\n",encoding="utf-8")
    (root/"consumer.dm").write_text("/datum/impact_probe\n    var/value = IMPACT_ROOT\n    var/second = IMPACT_ROOT\n    var/third = IMPACT_NEW\n",encoding="utf-8")
    with Host() as h:
        fresh=h.call("dm_snapshot_compare",expectedSnapshot=saved_impact["id"],compareFresh=True,limit=100)
        comparison=fresh["freshReplacementComparison"]
        assert comparison["status"]=="compared" and not comparison["observedProjectionEqual"],comparison
        assert not comparison["complete"] and not comparison["semanticReuseAllowed"],comparison
        edges={(e["from"],e["to"],e["status"]) for e in comparison["edges"]["items"]}
        assert ("IMPACT_ROOT","IMPACT_MIDDLE","removed_from_projection") in edges,edges
        assert ("IMPACT_ROOT","IMPACT_LEAF","added_to_projection") in edges,edges
        assert ("IMPACT_NEW","IMPACT_LEAF","added_to_projection") in edges,edges
        assert any(d["name"]=="IMPACT_NEW" and d["file"]=="wrapper.dm" and d["status"]=="added_to_projection" for d in comparison["definitions"]["items"]),comparison
        uses={(u["name"],u["file"],u["beforeSites"],u["afterSites"]) for u in comparison["uses"]["items"]}
        assert ("IMPACT_ROOT","consumer.dm",1,2) in uses and ("IMPACT_NEW","consumer.dm",0,1) in uses,uses
        page=h.call("dm_snapshot_compare",expectedSnapshot=saved_impact["id"],expectedFingerprint=fresh["currentFingerprint"],
            compareFresh=True,expectedFreshProjectionFingerprint=comparison["freshProjectionFingerprint"],offset=1,limit=1)
        assert page["freshReplacementComparison"]["edges"]["items"]==comparison["edges"]["items"][1:2],page
        h.deny("dm_snapshot_compare",compareFresh=True,expectedFreshProjectionFingerprint="bad")
        assert h.call("dm_snapshot_info")["snapshot"]["id"]==saved_impact["id"]
    print("Persistent snapshot, semantic dependency and cross-process invalidation checks passed",flush=True)
