"""Session metrics, opt-in export and cross-session aggregation via real MCP calls."""
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from benchmark_incremental import Mcp


def invoke(host, name, error=False, **args):
    reply = host.request("tools/call", {"name": name, "arguments": args})
    assert bool(reply.get("isError")) == error, reply
    text = reply["content"][0]["text"]
    if error and name == "dm_search_text":
        assert text.startswith("dm_search_text:"), text
        return text, len(text.encode("utf-8"))
    return json.loads(text), len(text.encode("utf-8"))


def metrics(host, view="usage", **options):
    args = dict(view=view, **options)
    if host.env.get("DM_MCP_TOOL_MODE") == "explore":
        data, _ = invoke(host, "dm_query", tables=False, steps=[dict(op="dm_get_performance", args=args)])
        return data["steps"][0]["result"]
    return host.call("dm_get_performance", **args)[0]


def cli(directory, *args, fail=False):
    path = Path(__file__).resolve().parents[1] / "scripts" / "usage.py"
    run = subprocess.run([sys.executable, "-B", path, directory, "--json", *args],
                         capture_output=True, timeout=10)
    if fail:
        assert run.returncode, run.stdout
        return
    assert run.returncode == 0, run.stderr
    return json.loads(run.stdout)


def main():
    exe = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory() as temp:
        root, reports = Path(temp) / "fixture", Path(temp) / "reports"
        shutil.copytree(Path(__file__).with_name("fixture"), root)
        reports.mkdir()
        secret = "private_probe_46854"
        (root / "private.dm").write_text(secret + " Привет 🌍", encoding="utf-8")
        (root / "binary.dat").write_bytes(b"\x00")

        def client(mode="full", directory=reports):
            instance = Mcp(exe, root, reports)
            instance.env.update(DM_MCP_TOOL_MODE=mode)
            if directory:
                instance.env.update(DM_MCP_USAGE_DIR=str(directory))
            return instance

        with client(directory=None) as host:
            assert metrics(host)["totalCalls"] == 0
            host.call("dm_index_status")
            assert metrics(host)["totalCalls"] == 1
        assert not list(reports.iterdir())
        for repeat in (1, 2):
            with client() as host:
                assert metrics(host)["items"] == []
                expected_bytes = 0
                for _ in range(repeat):
                    _, size = invoke(host, "dm_search_text", patterns=[secret], include=["private.dm"], mode="matches")
                    expected_bytes += size
                _, size = invoke(host, "dm_search_text", patterns=[secret], include=["binary.dat"], mode="matches")
                expected_bytes += size
                invoke(host, "dm_search_text", patterns=["["], error=True)
                invoke(host, "dm_search_text", patterns=[secret], mode=secret, error=True)
                invoke(host, "dm_list_repository", limit=1)
                data = metrics(host)
                assert data["totalCalls"] == repeat + 4 and data["totalErrors"] == 2, data
                assert data == metrics(host), "Reading metrics must not count itself"
                row = data["items"][0]
                assert row["query"] == "dm_search_text/matches" and row["calls"] == repeat + 1
                assert row["bytes"] == expected_bytes and row["empty"] == row["partial"] == 1, row
                assert row["meanMs"] >= 0 and row["meanBytes"] > 0 and row["maxBytes"] > 0
                assert next(r for r in data["items"] if r["query"] == "dm_list_repository")["more"] == 1
                for order, field in [("bytes", "bytes"), ("errors", "errors"), ("time", "totalMs")]:
                    page = metrics(host, sort=order, limit=1)
                    assert page["nextOffset"] == 1 and page["items"][0][field] == max(r[field] for r in data["items"])
                    remaining = metrics(host, sort=order, offset=1)
                    assert remaining["nextOffset"] is None and page["items"][0] not in remaining["items"]
                for bad in (dict(view="x"), dict(limit=0), dict(limit=51), dict(offset=-1), dict(sort="x")):
                    assert "error" in metrics(host, **bad)
                assert metrics(host, "steps")["totalCalls"] == 0
                assert not any(token in str(data) for token in (secret, "private.dm", str(root), "Привет"))
        combined = cli(reports, "--limit", "1")
        assert combined["sessions"] == 2 and combined["rows"][0]["calls"] == 5 and len(combined["rows"]) == 1
        assert combined["rows"][0]["meanBytes"] == round(combined["rows"][0]["bytes"] / 5, 3)
        with client("explore") as host:
            search = dict(op="dm_search_text", args=dict(patterns=["/datum"], include=["probe.dm"], mode="matches"))
            packed, size = invoke(host, "dm_query", steps=[search])
            assert packed["steps"][0]["packed"]
            failed, err_size = invoke(host, "dm_query", steps=[search], maxBytes=1024, error=True)
            assert failed["code"] == "output_budget"
            invoke(host, "dm_query", steps=[dict(op="dm_search_symbols", args=dict(query="probe", limit=1, compact=True)),
                   dict(op="dm_read_source", args=dict(file="private.dm", format="json"), select=["sections.0.lines.0.text"])])
            invoke(host, "dm_query", steps=[dict(op=secret)], error=True)
            calls, steps = metrics(host), metrics(host, "steps")
            assert calls["totalCalls"] == 4 and calls["totalErrors"] == 2 and steps["totalCalls"] == 4, (calls, steps)
            row = calls["items"][0]
            assert row["packed"] == row["budget"] == row["errors"] == 1 and row["bytes"] == size + err_size, row
            assert steps["items"][0]["bytes"] > row["bytes"] and steps["totalErrors"] == 0
            assert any(r["more"] and " > dm_read_source/json[select]" in r["query"] for r in calls["items"])
        assert cli(reports, "--view", "steps", "--sort", "bytes")["rows"][0]["query"] == "dm_search_text/matches"
        assert cli(reports, "--sort", "errors")["sessions"] == 3
        with client("explore", directory=None) as host:
            (root / "long.txt").write_text("x" * 3000, encoding="utf-8")
            for tables in (False, True):
                result, _ = invoke(host, "dm_query", tables=tables, steps=[dict(op="dm_read_source",
                    args=dict(format="json", ranges=[dict(file="probe.dm", startLine=i, count=1) for i in range(1, 6)]))])
                sections = result["steps"][0]["result"]["sections"]
                assert isinstance(sections, dict) == tables
                invoke(host, "dm_query", tables=tables, steps=[dict(op="dm_search_text",
                    args=dict(patterns=["x"], include=["long.txt"], mode="matches"), select=["patternTotals"])])
            for view in ("usage", "steps"):
                rows = metrics(host, view)["items"]
                assert next(r for r in rows if "dm_read_source/json" in r["query"])["more"] == 2, rows
                assert next(r for r in rows if "dm_search_text/matches" in r["query"])["partial"] == 2, rows
        for path in reports.iterdir():
            text = path.read_text(encoding="utf-8")
            assert not any(token in text for token in (secret, "private.dm", "Привет", "probe.dm", "fixture", "patterns"))
        with client(directory=root) as host:
            host.call("dm_index_status")
        assert not list(root.glob("dm-mcp-usage-*"))
        quota = Path(temp) / "quota"
        quota.mkdir()
        broken = quota / "dm-mcp-usage-broken.json"
        broken.write_text("{}", encoding="utf-8")
        cli(quota, fail=True)
        with broken.open("wb") as stream:
            stream.truncate(16 * 1024 * 1024)
        with client(directory=quota) as host:
            host.call("dm_index_status")
        assert list(quota.iterdir()) == [broken]
        broken.write_bytes(b"{}")
        for i in range(255):
            (quota / f"dm-mcp-usage-{i}.json").touch()
        with client(directory=quota) as host:
            host.call("dm_index_status")
        assert len(list(quota.iterdir())) == 256
    print("Usage ranking, failure signals, private aggregates, external quotas and CLI passed.")


if __name__ == "__main__":
    main()
