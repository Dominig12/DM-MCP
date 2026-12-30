import json, os, queue, subprocess, sys, tempfile, threading
from pathlib import Path

exe = str(Path(sys.argv[1]).resolve())

class Client:
    def __init__(self, root, overrides=None):
        env = dict(os.environ, DM_MCP_ROOT=str(root), DM_MCP_TOOL_GROUPS="all")
        for key in ("DM_MCP_CONFIG", "DM_MCP_DME", "DM_MCP_ALLOW_BUILD"):
            env.pop(key, None)
        env.update(overrides or {})
        self.process = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE, text=True, encoding="utf-8", env=env)
        self.queue = queue.Queue()
        self.stderr = []
        self.sequence = 0
        def read():
            try:
                for line in self.process.stdout:
                    self.queue.put(json.loads(line))
            finally:
                self.queue.put(None)
        threading.Thread(target=read, daemon=True).start()
        threading.Thread(target=lambda: self.stderr.extend(self.process.stderr), daemon=True).start()
        self.request("initialize", dict(protocolVersion="2025-03-26", capabilities={},
                                        clientInfo=dict(name="dme-selection", version="1")))
        self.process.stdin.write(json.dumps(dict(jsonrpc="2.0", method="notifications/initialized")) + "\n")
        self.process.stdin.flush()
    def request(self, method, parameters):
        self.sequence += 1
        self.process.stdin.write(json.dumps(dict(jsonrpc="2.0", id=self.sequence, method=method, params=parameters)) + "\n")
        self.process.stdin.flush()
        while True:
            response = self.queue.get(timeout=30)
            assert response is not None, "MCP host exited"
            if response.get("id") == self.sequence:
                assert "error" not in response, response
                return response["result"]
    def call(self, name, arguments=None):
        result = self.request("tools/call", dict(name=name, arguments=arguments or {}))
        assert not result.get("isError"), result
        return json.loads(result["content"][0]["text"])
    def rejected(self, candidates):
        result = self.request("tools/call", dict(name="dm_build_info", arguments=dict(profile="direct")))
        assert result.get("isError"), result
        assert result["content"][0]["text"].startswith("{"), (result,self.stderr)
        data = json.loads(result["content"][0]["text"])
        assert data["code"] == "dme_selection_failed" and data["candidates"] == candidates, data
        assert "DM_MCP_DME" in data["recovery"] and "SpacemanDMM.toml" in data["recovery"], data
        return data
    def close(self):
        self.process.stdin.close()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)

with tempfile.TemporaryDirectory(prefix="dm-mcp-dme-selection-") as temp:
    root = Path(temp)
    config = root / "SpacemanDMM.toml"
    client = Client(root)
    try:
        empty = client.call("dm_workspace_info")
        assert empty["dmeSelection"] == "not_found" and empty["selectedDme"] is None, empty
        client.rejected([])
        (root / "main.dme").write_text("", encoding="utf-8")
        unique = client.call("dm_workspace_info")
        assert unique["selectedDme"] == "main.dme" and unique["dmeSelection"] == "automatic_root_discovery", unique
        assert Path(client.call("dm_build_info", dict(profile="direct"))["arguments"][0]).samefile(root / "main.dme")
        (root / "generated.dme").write_text("", encoding="utf-8")
        ambiguous = client.call("dm_get_project_config")
        assert ambiguous["dmeSelection"] == "ambiguous" and ambiguous["selectedDme"] is None, ambiguous
        client.rejected(["generated.dme", "main.dme"])
        config.write_text('environment = "main.dme" # generated files remain present\n[langserver]\ndreamchecker = true\n', encoding="utf-8")
        selected = client.call("dm_get_project_config")
        assert selected["selectedDme"] == "main.dme" and selected["dmeSelection"] == "spacemandmm_config", selected
        assert selected["configuredDme"] is None and selected["dmeError"] is None, selected
        nested = root / "проект с пробелами"
        nested.mkdir()
        (nested / "game.dme").write_text("", encoding="utf-8")
        config.write_text("environment = 'проект с пробелами/game.dme'\n", encoding="utf-8-sig")
        assert client.call("dm_workspace_info")["selectedDme"] == "проект с пробелами/game.dme"
        assert Path(client.call("dm_build_info", dict(profile="direct"))["arguments"][0]).samefile(nested / "game.dme")
        for bad in [
            "environment = 5\n",
            "environment = ''\n",
            "environment = 'missing.dme'\n",
            "environment = '../outside.dme'\n",
            "environment = 'SpacemanDMM.toml'\n",
            "environment = 'main.dme'\nenvironment = 'generated.dme'\n",
            "environment = [\n",
            "#" + "x" * (64 * 1024),
        ]:
            config.write_text(bad, encoding="utf-8")
            rejected = client.rejected(["generated.dme", "main.dme"])
            assert rejected["selection"] == "spacemandmm_config", rejected
        config.write_bytes(b"environment = '\xff'\n")
        client.rejected(["generated.dme", "main.dme"])
        config.write_text("[langserver]\nenvironment = 'main.dme'\n", encoding="utf-8")
        assert client.call("dm_workspace_info")["dmeSelection"] == "ambiguous"
        client.rejected(["generated.dme", "main.dme"])
        (root / "generated.dme").unlink()
        assert client.call("dm_workspace_info")["selectedDme"] == "main.dme"
        (root / "generated.dme").write_text("", encoding="utf-8")
        for index in range(101):
            (root / f"extra-{index:03}.dme").write_text("", encoding="utf-8")
        bounded = client.call("dm_workspace_info")
        assert len(bounded["environments"]) == 100 and bounded["dmeCandidatesTruncated"], bounded
        assert not bounded["dmeDiscoveryTruncated"] and bounded["dmeSelection"] == "ambiguous", bounded
        client.rejected(bounded["environments"])
        config.write_text("environment = [\n", encoding="utf-8")
    finally:
        client.close()
    client = Client(root, dict(DM_MCP_DME="generated.dme"))
    try:
        explicit = client.call("dm_get_project_config")
        assert explicit["selectedDme"] == "generated.dme" and explicit["dmeSelection"] == "explicit", explicit
        assert Path(client.call("dm_build_info", dict(profile="direct"))["arguments"][0]).samefile(root / "generated.dme")
    finally:
        client.close()
    host_config = root / "dm-mcp.json"
    host_config.write_text(json.dumps(dict(dme="main.dme")), encoding="utf-8")
    client = Client(root, dict(DM_MCP_CONFIG=str(host_config)))
    try:
        assert client.call("dm_get_project_config")["selectedDme"] == "main.dme"
    finally:
        client.close()

print("DME selection passed: explicit/configured/discovered, live TOML edits, ambiguity, Unicode, invalid/oversized/outside inputs", flush=True)
