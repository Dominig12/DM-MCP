"""Native read-after-external-write regressions, without watcher polling or refresh."""
import json, os, queue, subprocess, sys, tempfile, threading, time
from pathlib import Path

exe = str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory(prefix="dm-mcp-external-edits-") as temp:
    parent = Path(temp)
    root = parent / "workspace"
    root.mkdir()
    nested = root / "sub"
    nested.mkdir()
    shared = parent / "shared.dm"
    shared.write_text("/datum/external_probe\n    var/old_value = 1\n", encoding="utf-8")
    local = nested / "local.dm"
    local.write_text("/datum/local_probe\n    var/local_old = 1\n", encoding="utf-8")
    (nested / "probe.dme").write_text(
        '#include "../../shared.dm"\n#include "local.dm"\n', encoding="utf-8")
    selection = root / "SpacemanDMM.toml"
    selection.write_text('environment = "sub/probe.dme"\n', encoding="utf-8")
    (nested / "other.dme").write_text('#include "other.dm"\n', encoding="utf-8")
    (nested / "other.dm").write_text("/datum/second_probe\n    var/selected_value = 1\n", encoding="utf-8")
    env = dict(os.environ, DM_MCP_ROOT=str(root),
               DM_MCP_TOOL_GROUPS="all", DM_MCP_NAVIGATION_BACKEND="native",
               DM_MCP_INDEX_MAX_AGE_SECONDS="600", DM_MCP_EDIT_SETTLE_MS="0")
    env.pop("DM_MCP_CONFIG", None)
    env.pop("DM_MCP_DME", None)
    process = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               text=True, encoding="utf-8", env=env)
    responses = queue.Queue()
    def reader():
        for line in process.stdout:
            responses.put(json.loads(line))
    threading.Thread(target=reader, daemon=True).start()
    sequence = 0
    def request(method, params):
        global sequence
        sequence += 1
        process.stdin.write(json.dumps(dict(jsonrpc="2.0", id=sequence, method=method, params=params)) + "\n")
        process.stdin.flush()
        while True:
            response = responses.get(timeout=60)
            if response.get("id") == sequence:
                assert "error" not in response, response
                return response["result"]
    def call(name, **arguments):
        result = request("tools/call", dict(name=name, arguments=arguments))
        assert not result.get("isError"), result
        return json.loads(result["content"][0]["text"])
    def names(context):
        return {item["name"] for item in context["members"]["items"]}
    def write_changed(path, text):
        previous = path.stat()
        path.write_text(text, encoding="utf-8")
        # Explicitly distinct metadata even on coarse filesystems. No wait for
        # the watcher is allowed between this write and the semantic request.
        modified = max(time.time_ns(), previous.st_mtime_ns + 2_000_000_000)
        os.utime(path, ns=(previous.st_atime_ns, modified))
    try:
        request("initialize", dict(protocolVersion="2025-03-26", capabilities={},
                                   clientInfo=dict(name="external-edits", version="1")))
        initial = call("dm_get_type_context", path="/datum/external_probe")
        assert "old_value" in names(initial), initial
        status = call("dm_index_status")
        freshness = status["sourceInputFreshness"]
        assert freshness["mode"] == "observed-input-metadata", status
        assert freshness["externalInputs"] == 1 and freshness["observedInputs"] >= 5, status
        repeated = call("dm_get_type_context", path="/datum/external_probe", expectedRevision=initial["revision"])
        repeated_status = call("dm_index_status")
        assert repeated == initial, repeated
        assert repeated_status["graphStarts"] == status["graphStarts"], repeated_status
        assert repeated_status["graphCacheHits"] == status["graphCacheHits"] + 1, repeated_status

        # The sibling is outside FileSystemWatcher.Root; same-size rename.
        old_size = shared.stat().st_size
        write_changed(shared, "/datum/external_probe\n    var/new_value = 1\n")
        assert shared.stat().st_size == old_size
        stale = call("dm_get_type_context", path="/datum/external_probe", expectedRevision=initial["revision"])
        assert "error" in stale and stale["revision"] > initial["revision"], stale
        updated = call("dm_get_type_context", path="/datum/external_probe")
        assert "new_value" in names(updated) and "old_value" not in names(updated), updated
        changed_status = call("dm_index_status")
        assert changed_status["sourceInputFreshness"]["changedInputs"] >= 1, changed_status
        assert changed_status["graphStarts"] == status["graphStarts"] + 1, changed_status
        journal = call("dm_get_index_changes", after=initial["revision"], limit=100)
        assert any(item["kind"] == "input_reconciliation" and item["file"] == "../shared.dm"
                   for item in journal["events"]), journal

        # Root-contained edits also work without explicitly waiting for events.
        write_changed(local, "/datum/local_probe\n    var/local_new = 1\n")
        local_updated = call("dm_get_type_context", path="/datum/local_probe")
        assert "local_new" in names(local_updated) and "local_old" not in names(local_updated), local_updated

        # Deletion must invalidate pagination before a cached row is returned.
        retained = call("dm_get_type_context", path="/datum/external_probe")
        shared.unlink()
        deleted = call("dm_get_type_context", path="/datum/external_probe", expectedRevision=retained["revision"])
        assert "error" in deleted and deleted["revision"] > retained["revision"], deleted
        shared.write_text("/datum/external_probe\n    var/restored_value = 1\n", encoding="utf-8")
        restored = call("dm_get_type_context", path="/datum/external_probe")
        assert "restored_value" in names(restored), restored

        # Explicit refresh remains available for same-metadata byte changes.
        original = shared.stat()
        shared.write_text("/datum/external_probe\n    var/replaced_value = 1\n", encoding="utf-8")
        os.utime(shared, ns=(original.st_atime_ns, original.st_mtime_ns))
        call("dm_refresh_index")
        refreshed = call("dm_get_type_context", path="/datum/external_probe")
        assert "replaced_value" in names(refreshed) and "restored_value" not in names(refreshed), refreshed

        # The root selection config differs from the nested parser config.
        write_changed(selection, 'environment = "sub/other.dme"\n')
        selection_stale = call("dm_get_type_context", path="/datum/external_probe", expectedRevision=refreshed["revision"])
        assert "error" in selection_stale, selection_stale
        selected = call("dm_get_type_context", path="/datum/second_probe")
        assert "selected_value" in names(selected), selected
        # Ambiguous new root candidates must never return the retained cache.
        selection.unlink()
        (root / "first.dme").write_text('#include "sub/other.dm"\n', encoding="utf-8")
        (root / "second.dme").write_text('#include "sub/local.dm"\n', encoding="utf-8")
        ambiguous = request("tools/call", dict(name="dm_get_type_context", arguments=dict(path="/datum/second_probe")))
        assert ambiguous.get("isError"), ambiguous
        assert "dme" in ambiguous["content"][0]["text"].lower(), ambiguous
        reset = call("dm_refresh_index")
        assert reset["graphDirty"] and reset["sourceInputFreshness"]["observedInputs"] == 0, reset
        print("External source reconciliation passed (nested inputs, unchanged cache, external/local edits, stale revisions, deletion, refresh, DME selection)")
    finally:
        process.stdin.close()
        process.wait(timeout=15)
