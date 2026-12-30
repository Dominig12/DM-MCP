"""Exercise the packaged startup script with a real stdio host and an offline updater."""
import asyncio
import json
import os
import shutil
import sys
import tempfile
from pathlib import Path


async def exchange(process, filename):
    async def send(**message):
        line = json.dumps(dict(jsonrpc="2.0", **message), ensure_ascii=False)
        process.stdin.write((line + "\n").encode("utf-8"))
        await process.stdin.drain()

    async def request(sequence, method, **params):
        await send(id=sequence, method=method, params=params)
        while line := await process.stdout.readline():
            reply = json.loads(line.decode("utf-8"))
            assert reply["jsonrpc"] == "2.0" and "error" not in reply, reply
            if reply.get("id") == sequence:
                return reply["result"]
            assert "method" in reply and "id" not in reply, reply
        raise AssertionError(f"Launcher closed stdout during {method}")

    await request(1, "initialize", protocolVersion="2025-03-26", capabilities={},
                  clientInfo=dict(name="launcher-smoke", version="1"))
    await send(method="notifications/initialized")
    tools = (await request(2, "tools/list"))["tools"]
    assert sorted(tool["name"] for tool in tools) == ["dm_discover", "dm_query"]
    step = dict(op="dm_read_source", args=dict(file=filename, format="json", count=1))
    reply = await request(3, "tools/call", name="dm_query", arguments=dict(steps=[step], tables=False))
    assert not reply.get("isError"), reply
    result = json.loads(reply["content"][0]["text"])["steps"][0]["result"]
    assert result["sections"][0]["lines"][0]["text"] == "Привет 🌍", result


async def launch(install, fixture, filename, enabled):
    reports = install / f"reports-{enabled}"
    reports.mkdir()
    env = {k: v for k, v in os.environ.items() if not k.startswith("DM_MCP_")}
    env.update(DM_MCP_TOOL_MODE="explore", DM_MCP_AUTO_UPDATE=str(enabled), DM_MCP_USAGE_DIR=str(reports))
    # Exercise both explicit root propagation and the caller's working directory.
    if enabled:
        env["DM_MCP_ROOT"] = str(fixture)
    process = await asyncio.create_subprocess_exec(
        "pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(install / "start.ps1"),
        stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, env=env,
        cwd=install if enabled else fixture,
    )
    try:
        async with asyncio.timeout(30):
            await exchange(process, filename)
            process.stdin.close()
            assert await process.stdout.read() == b"", "Unexpected stdout after final response"
            assert await process.wait() == 0
    finally:
        process.stdin.close()
        if process.returncode is None:
            process.kill()
            await asyncio.wait_for(process.wait(), timeout=5)
    assert (install / "checked").exists() == bool(enabled)
    report, = reports.glob("dm-mcp-usage-*.json")
    data = json.loads(report.read_bytes())
    assert data["mode"] == "explore" and data["steps"][0]["query"] == "dm_read_source/json", data


async def main():
    exe = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="dm launcher ") as temp:
        install = Path(temp) / "DM MCP"
        app = install / "app"
        (app / "tools").mkdir(parents=True)
        shutil.copy2(exe, app)
        for worker in ("dm-mcp-tree", "dm-mcp-resources"):
            shutil.copy2(exe.parent / "tools" / (worker + exe.suffix), app / "tools")
        shutil.copy2(exe.parent / "version.txt", app)
        for script in ("start.ps1", "update.ps1"):
            shutil.copy2(exe.parent / script, install)
        # Even a broken opt-out must never contact the network in this test.
        (install / "update.ps1").write_text("""
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'checked'), 'yes')
Write-Output 'update output'
Write-Host 'update host output'
throw 'simulated offline update'
""", encoding="utf-8")
        fixture = Path(temp) / "example project"
        shutil.copytree(Path(__file__).with_name("fixture"), fixture)
        filename = "заметки.md"
        (fixture / filename).write_text("Привет 🌍\n", encoding="utf-8")
        for enabled in (0, 1):
            await launch(install, fixture, filename, enabled)
    print("Launcher opt-out, offline fallback, UTF-8 stdio, EOF and usage export passed.")


if __name__ == "__main__":
    asyncio.run(main())
