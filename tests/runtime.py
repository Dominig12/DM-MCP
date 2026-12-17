# Cross-platform lifecycle test with a controlled subprocess, or real BYOND on Linux CI.
import json, os, queue, subprocess, sys, tempfile, threading, time
from pathlib import Path

exe = str(Path(sys.argv[1]).resolve())
real = "--real" in sys.argv[2:]
def process_alive(pid):
    if os.name=="nt":
        result=subprocess.run(["tasklist","/FO","CSV","/NH","/FI","PID eq "+str(pid)],
            capture_output=True,text=True)
        return ('"'+str(pid)+'"') in result.stdout
    try:
        os.kill(pid,0);return True
    except OSError:return False
with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    artifact = root / "probe.dmb"
    if not real:
        (root / "probe.dme").write_text('#include "probe.dm"\n', encoding="utf-8")
        (root / "probe.dm").write_text('/datum/proc/runtime_probe()\n    return 1\n', encoding="utf-8")
    if real:
        fixture = Path(__file__).resolve().parent / "fixtures" / "control_flow_labels.dm"
        (root / fixture.name).write_bytes(fixture.read_bytes())
        exceptions_fixture = Path(__file__).resolve().parent / "fixtures" / "interprocedural_exceptions.dm"
        (root / exceptions_fixture.name).write_bytes(exceptions_fixture.read_bytes())
        spawn_fixture = Path(__file__).resolve().parent / "fixtures" / "spawn_semantics.dm"
        (root / spawn_fixture.name).write_bytes(spawn_fixture.read_bytes())
        (root / "probe.dm").write_text('/datum/proc/runtime_probe()\n    return 1\n\n/proc/profile_probe()\n    var/total = 0\n    for(var/i in 1 to 1000)\n        total += i\n    return total\n\n/world/New()\n    ..()\n    if(control_flow_labels_verified() != 1)\n        CRASH("DM_MCP_LABELS_FAILED verification did not return")\n    world.log << "DM_MCP_LABELS_VERIFIED"\n    world.Profile(PROFILE_START)\n    for(var/i in 1 to 20)\n        profile_probe()\n    var/profile_data = world.Profile(PROFILE_STOP, format="json")\n    text2file(profile_data, "native_profile.json")\n    world.log << "DM_MCP_RUNTIME_READY"\n    spawn(1)\n        var/datum/missing = null\n        missing.runtime_probe()\n', encoding="utf-8")
        probe_source = (root / "probe.dm").read_text(encoding="utf-8")
        probe_source = probe_source.replace('    world.log << "DM_MCP_LABELS_VERIFIED"', '    if(interprocedural_exceptions_verified() != 1)\n        CRASH("DM_MCP_EXCEPTIONS_FAILED verification did not return")\n    world.log << "DM_MCP_LABELS_VERIFIED"', 1)
        probe_source = probe_source.replace('    if(interprocedural_exceptions_verified() != 1)', '    if(spawn_semantics_verified() != 1)\n        CRASH("DM_MCP_SPAWN_FAILED verification did not return")\n    if(interprocedural_exceptions_verified() != 1)', 1)
        (root / "probe.dm").write_text(probe_source, encoding="utf-8")
        (root / "probe.dme").write_text('#include "control_flow_labels.dm"\n#include "interprocedural_exceptions.dm"\n#include "spawn_semantics.dm"\n#include "probe.dm"\n', encoding="utf-8")
        subprocess.run(["DreamMaker", "probe.dme"], cwd=root, check=True, timeout=60)
        assert artifact.is_file()
    else:
        artifact.write_text('import sys,time\nprint("DM_MCP_RUNTIME_READY",flush=True)\nfor i in range(4100): print("fill",file=sys.stderr,flush=True)\nprint("x"*3000,file=sys.stderr,flush=True)\nprint("runtime error: probe failure",file=sys.stderr,flush=True)\nprint("proc name: runtime_probe (/datum/proc/runtime_probe)",file=sys.stderr,flush=True)\nprint("source file: probe.dm,2",file=sys.stderr,flush=True)\nprint("call stack:",file=sys.stderr,flush=True)\nprint("/datum/proc/runtime_probe()",file=sys.stderr,flush=True)\nprint("DM_MCP_INCIDENT_DONE",file=sys.stderr,flush=True)\nprint("DM_MCP_FILL_DONE",flush=True)\nwhile True: time.sleep(0.1)\n', encoding="utf-8")
    env=dict(os.environ,DM_MCP_ROOT=str(root),DM_MCP_ALLOW_RUNTIME="1")
    for key in ("DM_MCP_CONFIG","DM_MCP_DME","DM_MCP_ALLOW_TRUSTED_RUNTIME","DM_MCP_DREAMDAEMON","DM_MCP_ALLOW_TESTS","DM_MCP_TEST_CONFIG"):
        env.pop(key,None)
    if not real: env["DM_MCP_DREAMDAEMON"]=sys.executable
    else: env["DM_MCP_ALLOW_BUILD"]="1"
    p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
    q=queue.Queue()
    def reader():
        try:
            for line in p.stdout:q.put(json.loads(line))
        finally:q.put(None)
    threading.Thread(target=reader,daemon=True).start()
    sequence=0
    def request(method,params=None):
        global sequence
        sequence+=1
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=sequence,method=method,params=params or {}))+"\n")
        p.stdin.flush()
        while True:
            result=q.get(timeout=60)
            assert result is not None, "MCP exited"
            if result.get("id")==sequence:
                assert "error" not in result,result
                return result["result"]
    def call(name,**args):
        result=request("tools/call",dict(name=name,arguments=args))
        assert not result.get("isError"),result
        return json.loads(result["content"][0]["text"])
    def deny(name,**args):
        result=request("tools/call",dict(name=name,arguments=args))
        assert result.get("isError"),result
    def wait_logs(session,query,stream="all"):
        for _ in range(150):
            data=call("dm_runtime_logs",expectedSession=session,query=query,stream=stream)
            if data["items"]:return data
            time.sleep(.1)
        raise AssertionError("Missing runtime log: "+query)
    try:
        request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="runtime-smoke",version="1")))
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
        assert call("dm_build_artifact_status")["status"]=="no_observed_build"
        assert not call("dm_test_info")["enabled"]
        deny("dm_run_tests",profile="anything")
        deny("dm_runtime_start",file="probe.dmb",expectedBuildId="unknown")
        assert call("dm_runtime_status")["state"]=="idle"
        build_id=None
        if real:
            artifact.unlink()
            compiled=call("dm_compile",profile="direct",trackArtifact=True,timeoutSeconds=60)
            assert compiled["exitCode"]==0 and compiled["buildEvidence"]["status"]=="observed",compiled
            build_id=compiled["buildEvidence"]["evidence"]["id"]
            observed_build=call("dm_build_artifact_status",expectedBuildId=build_id)
            assert observed_build["status"]=="observed_inputs_match" and observed_build["sourceMatches"] and observed_build["artifactMatches"],observed_build
            assert not observed_build["complete"],observed_build
            assert call("dm_build_artifact_status",expectedBuildId="wrong")["status"]=="build_id_mismatch"
            source=root/"probe.dm";original=source.read_bytes()
            source.write_bytes(original+b"\\n// changed after build\\n")
            # Source writes and watcher delivery are independent. Require
            # the exact changed-content result once observation stabilizes.
            for _ in range(20):
                changed=call("dm_build_artifact_status",expectedBuildId=build_id)
                if changed["status"]!="changed_during_inspection":break
                time.sleep(.1)
            assert changed["status"]=="observed_inputs_changed" and not changed["sourceMatches"] and changed["artifactMatches"],changed
            deny("dm_runtime_start",file="probe.dmb",expectedBuildId=build_id)
            assert call("dm_runtime_status")["state"]=="idle"
            source.write_bytes(original)
            time.sleep(.3)
        info=call("dm_runtime_info",file="probe.dmb")
        assert info["enabled"] and info["plan"]["arguments"][-1]=="-safe",info
        assert info["plan"]["arguments"][2:4]==["-ip","127.0.0.1"],info
        deny("dm_runtime_start",file="probe.dmb",security="trusted")
        deny("dm_runtime_start",file="../probe.dmb")
        deny("dm_runtime_start",file="probe.dmb",port=80)
        if real:
            other=root/"other.dmb"
            other.write_bytes(artifact.read_bytes())
            deny("dm_runtime_start",file="other.dmb",expectedBuildId=build_id)
            saved_dmb=artifact.read_bytes()
            artifact.write_bytes(saved_dmb+b"corrupt")
            deny("dm_runtime_start",file="probe.dmb",expectedBuildId=build_id)
            artifact.write_bytes(saved_dmb)
        start=call("dm_runtime_start",file="probe.dmb",**({"expectedBuildId":build_id} if real else {}))
        sid=start["sessionId"]
        if real:
            assert start["buildLinkStatus"]=="observed_before_launch" and start["buildLink"]["buildId"]==build_id,start
            assert not start["buildLink"]["complete"],start
        else:
            assert start["buildLink"] is None and start["buildLinkStatus"]=="untracked",start
        deny("dm_runtime_start",file="probe.dmb")
        if real:
            wait_logs(sid,"DM_MCP_LABELS_VERIFIED")
            wait_logs(sid,"DM_MCP_RUNTIME_READY")
            assert (root / "native_profile.json").is_file(), "Native profile export missing"
            native_profile=call("dm_profile_read",file="native_profile.json",query="profile_probe")
            assert native_profile["procedures"]["total"]>0,native_profile
            print("Native BYOND profile format:",native_profile["profile"]["format"],flush=True)
            observed=call("dm_profile_coverage",file="native_profile.json",scope="/",descendants=False,query="profile_probe")
            assert observed["analysis"]["summary"]["observed"]==1,observed
            for _ in range(150):
                errors=call("dm_runtime_errors",expectedSession=sid)
                if errors["items"]:break
                time.sleep(.1)
            assert errors["items"],errors
            incidents=call("dm_runtime_incidents",sessionId=sid)
            assert incidents["buildLink"]==start["buildLink"],incidents
        else:
            wait_logs(sid,"DM_MCP_FILL_DONE")
            # The stdout marker does not order the separate stderr pump.
            # Wait for the stderr end marker before inspecting its contents.
            wait_logs(sid,"DM_MCP_INCIDENT_DONE",stream="stderr")
            long_line=call("dm_runtime_logs",expectedSession=sid,query="x"*40,stream="stderr")
            assert long_line["items"][0]["truncated"] and len(long_line["items"][0]["text"])==2048,long_line
            for _ in range(50):
                errors=call("dm_runtime_errors",expectedSession=sid)
                if errors["items"]:break
                time.sleep(.1)
            assert errors["items"][0]["message"]=="probe failure",errors
            incidents=call("dm_runtime_incidents",sessionId=sid)
            assert incidents["retainedIncidents"]==1,incidents
            incident=incidents["items"][0]
            assert incident["frames"][0]["procedure"]=="/datum/proc/runtime_probe",incident
            assert incident["frames"][0]["file"]=="probe.dm" and incident["frames"][0]["line"]==2,incident
            analysis=call("dm_runtime_analyze",sessionId=sid,sequence=incident["sequence"],through=incidents["through"])
            matches=analysis["semantic"]["procedures"]
            assert matches[0]["status"]=="owner_match" and matches[0]["candidates"][0]["name"]=="runtime_probe",analysis
            assert matches[0]["candidates"][0]["location"]["file"].endswith("probe.dm"),analysis
            assert not any(v["stream"]!="stderr" for v in analysis["incident"]["context"]),analysis
            assert analysis["through"]==incidents["through"],analysis
            assert analysis["buildLink"] is None and analysis["observedBuildLaunchRevisionMatches"] is None,analysis
            empty=call("dm_runtime_incidents",sessionId=sid,after=incident["sequence"],through=incidents["through"])
            assert not empty["items"],empty
            assert "error" in call("dm_runtime_analyze",sessionId=sid,sequence=1)
            call("dm_refresh_index")
            stale=call("dm_runtime_analyze",sessionId=sid,sequence=incident["sequence"],through=incidents["through"])
            assert not stale["sourceRevisionMatches"],stale
            logs=call("dm_runtime_logs",expectedSession=sid,limit=1)
            assert logs["droppedBeforeCursor"] and logs["hasMore"] and logs["retainedLines"]<=4000,logs
            next_page=call("dm_runtime_logs",expectedSession=sid,after=logs["nextAfter"],limit=1)
            assert next_page["items"][0]["sequence"]>logs["items"][0]["sequence"],next_page
        status=call("dm_runtime_status")
        assert status["state"]=="running" and status["pid"]==start["pid"],status
        deny("dm_runtime_stop",expectedSession="stale")
        if real:
            source.write_bytes(original+b"\\n// changed before restart\\n")
            deny("dm_runtime_restart",expectedSession=sid)
            assert call("dm_runtime_status")["sessionId"]==sid
            source.write_bytes(original)
            time.sleep(.3)
        restarted=call("dm_runtime_restart",expectedSession=sid)
        assert restarted["sessionId"]!=sid,restarted
        if real:
            assert restarted["buildLink"]["buildId"]==build_id,restarted
        deny("dm_runtime_logs",expectedSession=sid)
        stopped=call("dm_runtime_stop",expectedSession=restarted["sessionId"])
        assert stopped["state"] in ("stopped","exited"),stopped
        if os.name=="nt":
            # On Windows all host-owned child processes share a
            # KILL_ON_JOB_CLOSE job object. Force-killing the MCP Host while a
            # managed runtime is running must terminate the runtime child too.
            contained=call("dm_runtime_start",file="probe.dmb")
            contained_pid=contained["pid"]
            status=call("dm_runtime_status")
            assert status["state"]=="running" and status["pid"]==contained_pid,status
            p.kill();p.wait(timeout=5)
            deadline=time.monotonic()+5
            while time.monotonic()<deadline and process_alive(contained_pid):time.sleep(.05)
            if process_alive(contained_pid):
                subprocess.run(["taskkill","/F","/PID",str(contained_pid)],capture_output=True)
                raise AssertionError("managed runtime child survived forced MCP host termination")
        print("Runtime lifecycle passed", "native BYOND" if real else "controlled process",flush=True)
    finally:
        if p.poll() is None:
            try:call("dm_runtime_stop")
            except Exception:pass
            p.stdin.close()
            try:p.wait(timeout=10)
            except subprocess.TimeoutExpired:p.kill();p.wait(timeout=5)
