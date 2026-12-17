import json, os, queue, subprocess, sys, tempfile, threading
from pathlib import Path
exe=str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory() as temp:
    root=Path(temp)
    env=dict(os.environ,DM_MCP_ROOT=str(root),DM_MCP_TOOL_GROUPS="core,profile")
    for key in ("DM_MCP_CONFIG","DM_MCP_DME"):env.pop(key,None)
    p=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8",env=env)
    q=queue.Queue()
    def reader():
        try:
            for line in p.stdout:q.put(json.loads(line))
        finally:q.put(None)
    threading.Thread(target=reader,daemon=True).start()
    seq=0
    def request(method,params=None):
        global seq
        seq+=1
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",id=seq,method=method,params=params or {}))+"\n")
        p.stdin.flush()
        while True:
            result=q.get(timeout=60)
            assert result is not None,"MCP exited"
            if result.get("id")==seq:return result
    try:
        assert "result" in request("initialize",dict(protocolVersion="2025-03-26",capabilities={},clientInfo=dict(name="groups-smoke",version="1")))
        p.stdin.write(json.dumps(dict(jsonrpc="2.0",method="notifications/initialized"))+"\n");p.stdin.flush()
        all_tools=request("tools/list")["result"]["tools"]
        names={v["name"] for v in all_tools}
        assert names=={"dm_workspace_info","dm_get_project_config","dm_get_performance","dm_index_status","dm_refresh_index","dm_read_source","dm_search_text","dm_query_pipeline","dm_list_repository","dm_git_inspect",
            "dm_profile_read","dm_profile_compare","dm_profile_coverage"},names
        result=request("tools/call",dict(name="dm_workspace_info",arguments={}))
        assert "result" in result and not result["result"].get("isError"),result
        config=request("tools/call",dict(name="dm_get_project_config",arguments={}))
        enabled={v["group"] for v in json.loads(config["result"]["content"][0]["text"])["toolGroups"] if v["enabled"]}
        assert enabled=={"core","profile"},enabled
        denied=request("tools/call",dict(name="dm_search_symbols",arguments=dict(query="test")))
        assert "error" in denied or denied.get("result",{}).get("isError"),denied
        print("Tool groups: enabled",len(names),"tools; omitted tools cannot be invoked",flush=True)
    finally:
        if p.poll() is None:
            p.stdin.close()
            try:p.wait(timeout=10)
            except subprocess.TimeoutExpired:p.kill();p.wait(timeout=5)
