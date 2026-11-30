"""Check actual desktop registration and read-only mailbox connectivity."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

from smoke import Client

expected = {"find_mail", "inspect_attachments", "read_extracted_file"}


def check_workbuddy():
    config = Path.home() / ".workbuddy" / "mcp.json"
    entry = json.loads(config.read_text(encoding="utf-8-sig"))["mcpServers"]["agent-mail-attachments"]
    assert Path(entry["command"]).is_file() and entry["env"]["AGENTLY_WORKSPACE"] == "codex"
    client = Client([entry["command"], *entry["args"]], {**os.environ, **entry["env"]})
    try:
        client.rpc("initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                                  "clientInfo": {"name": "WorkBuddy configuration check", "version": "1"}})
        client.rpc("notifications/initialized", response=False)
        assert {tool["name"] for tool in client.rpc("tools/list")["tools"]} == expected
        result = client.call("find_mail", {"has_attachments": True, "limit": 1})
        assert result["ok"], result.get("code")
        print("WorkBuddy configuration: stdio handshake, 3 tools, live mailbox query OK")
    finally:
        client.close()


def check_codex(command):
    environment = {**os.environ}
    client = Client(command + ["app-server", "--stdio"], environment)
    try:
        client.rpc("initialize", {"clientInfo": {"name": "attachment-install-check", "version": "0.1.0"},
                                  "capabilities": {"experimentalApi": True}})
        client.rpc("initialized", response=False)
        cursor = None
        for _ in range(12):
            results = client.rpc("mcpServerStatus/list", {"cursor": cursor, "limit": 30})
            for entry in results["data"]:
                if entry["name"] == "agent-mail-attachments" or (
                    "agent-mail-attachments" in entry["name"] and entry.get("tools")
                ):
                    assert set(entry["tools"]) == expected, list(entry["tools"])
                    print(f"Codex app-server: {entry['name']} exposed all 3 tools")
                    return
            cursor = results.get("nextCursor")
            if not cursor:
                break
        raise AssertionError("Codex app-server did not discover the plugin tools")
    finally:
        client.close()


if __name__ == "__main__":
    if sys.argv[1] == "workbuddy":
        check_workbuddy()
    else:
        check_codex(sys.argv[2:])
