# Real SpacemanDMM initialization on both platforms; deterministic simulated hook workflow on Linux.
import json, os, queue, subprocess, sys, tempfile, threading, time
from pathlib import Path
exe=str(Path(sys.argv[1]).resolve())
fake=r'''#!/usr/bin/env python3
import sys,json
seq=0
def send(data):
    global seq
    seq+=1
    data["seq"]=seq
    b=json.dumps(data).encode()
    sys.stdout.buffer.write(("Content-Length: %d\r\n\r\n"%len(b)).encode()+b)
    sys.stdout.buffer.flush()
def event(name,body=None):
    send(dict(type="event",event=name,body=body))
while True:
    line=sys.stdin.buffer.readline()
    if not line:break
    n=int(line.split(b":",1)[1])
    sys.stdin.buffer.readline()
    req=json.loads(sys.stdin.buffer.read(n))
    cmd=req["command"]
    a=req.get("arguments") or {}
    body=None
    ok=True
    if cmd=="initialize":body=dict(supportsConfigurationDoneRequest=True)
    elif cmd=="attach":event("initialized",dict(threadId=None))
    elif cmd=="setBreakpoints":body=dict(breakpoints=[dict(verified=True,line=x["line"]) for x in a["breakpoints"]])
    elif cmd=="setExceptionBreakpoints":pass
    elif cmd=="configurationDone":event("stopped",dict(reason="breakpoint",threadId=0))
    elif cmd=="exceptionInfo":body=dict(exceptionId="runtime",description="probe failure",breakMode="always")
    elif cmd=="threads":body=dict(threads=[dict(id=0,name="main")])
    elif cmd=="stackTrace":body=dict(stackFrames=[dict(id=1,name="probe",line=2,column=1)])
    elif cmd=="scopes":body=dict(scopes=[dict(name="locals",variablesReference=2)])
    elif cmd=="variables":body=dict(variables=[dict(name="x",value="1",variablesReference=0),dict(name="y",value="2",variablesReference=0)])
    elif cmd in ("continue","next","stepIn","stepOut"):event("continued",dict(threadId=0))
    elif cmd=="pause":event("stopped",dict(reason="pause",threadId=0))
    elif cmd=="disconnect":assert a["terminateDebuggee"] is False
    else:ok=False
    send(dict(type="response",request_seq=req["seq"],command=cmd,success=ok,body=body))
'''
def run(simulated):
    with tempfile.TemporaryDirectory() as temp:
        root=Path(temp)
        (root/"probe.dme").write_text('#include "probe.dm"\n',encoding="utf-8")
        (root/"probe.dm").write_text('/proc/probe()\n    return 1\n',encoding="utf-8")
        env=dict(os.environ,DM_MCP_ROOT=str(root),DM_MCP_ALLOW_DEBUG="1",DM_MCP_DEBUG_PORT="15555")
        for key in ("DM_MCP_CONFIG","DM_MCP_DME","DM_MCP_LANGSERVER"):env.pop(key,None)
        if simulated:
            stub=root/"fake-dap"
            stub.write_text(fake,encoding="utf-8")
            stub.chmod(0o700)
            env["DM_MCP_LANGSERVER"]=str(stub)
        p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
        q=queue.Queue()
        def reader():
            try:
                for line in p.stdout:q.put(json.loads(line))
            finally:q.put(None)
        threading.Thread(target=reader,daemon=True).start()
        sequence=0
        def request(method,params=None):
            nonlocal sequence
            sequence+=1
            p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=sequence,method=method,params=params or {}))+"\n")
            p.stdin.flush()
            while True:
                result=q.get(timeout=190)
                assert result is not None,"MCP exited"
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
        sid=None
        try:
            request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="debug-smoke",version="1")))
            p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
            assert call("dm_debug_info")["attachOnly"]
            opened=call("dm_debug_open")
            assert opened["success"],opened
            sid=opened["sessionId"]
            deny("dm_debug_open")
            if simulated:
                attached=call("dm_debug_attach",sessionId=sid)
                assert attached["success"],attached
                assert call("dm_debug_status")["initialized"]
                bp=call("dm_debug_set_breakpoints",sessionId=sid,file="probe.dm",lines=[2])
                assert bp["body"]["breakpoints"][0]["verified"],bp
                deny("dm_debug_set_breakpoints",sessionId=sid,file="probe.dm",lines=[0])
                configured=call("dm_debug_configure",sessionId=sid)
                assert configured["success"],configured
                status=call("dm_debug_status")
                assert status["execution"]=="stopped",status
                epoch=status["epoch"]
                assert call("dm_debug_threads",sessionId=sid)["body"]["items"][0]["id"]==0
                exception=call("dm_debug_exception_info",sessionId=sid,epoch=epoch,threadId=0)
                assert exception["body"]["exceptionId"]=="runtime",exception
                stack=call("dm_debug_stack",sessionId=sid,epoch=epoch,threadId=0)
                assert stack["body"]["items"][0]["id"]==1,stack
                scope=call("dm_debug_scopes",sessionId=sid,epoch=epoch,frameId=1)
                assert scope["body"]["items"][0]["variablesReference"]==2,scope
                variables=call("dm_debug_variables",sessionId=sid,epoch=epoch,variablesReference=2,limit=1)
                assert variables["body"]["nextOffset"]==1,variables
                resumed=call("dm_debug_control",sessionId=sid,action="continue",epoch=epoch)
                assert resumed["success"],resumed
                deny("dm_debug_variables",sessionId=sid,epoch=epoch,variablesReference=2)
                deny("dm_debug_exception_info",sessionId=sid,epoch=epoch,threadId=0)
                assert call("dm_debug_control",sessionId=sid,action="pause")["success"]
                events=call("dm_debug_events",sessionId=sid)
                assert {"initialized","stopped","continued"}<={e["eventName"] for e in events["items"]},events
                deny("dm_debug_events",sessionId=sid,after=999999)
                call("dm_refresh_index")
                deny("dm_debug_set_breakpoints",sessionId=sid,file="probe.dm",lines=[2])
            closed=call("dm_debug_close",sessionId=sid)
            assert closed["state"]=="closed" and not closed["terminateDebuggeeRequested"],closed
            sid=None
            print("DAP smoke passed:", "simulated hook" if simulated else "real adapter initialize",flush=True)
        finally:
            if p.poll() is None:
                if sid is not None:
                    try:call("dm_debug_close",sessionId=sid)
                    except Exception:pass
                p.stdin.close()
                try:p.wait(timeout=10)
                except subprocess.TimeoutExpired:p.kill();p.wait(timeout=5)
run(False)
if os.name!="nt":run(True)
