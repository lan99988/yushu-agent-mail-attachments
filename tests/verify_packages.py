"""Validate release layout, contents and each packaged executable's machine type."""
from pathlib import Path
import json
import struct
import sys
import zipfile

root = Path(sys.argv[1])
targets = ("win-x64", "win-arm64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64")
server = "plugins/agent-mail-attachments/server/"


def check(target, data):
    if target.startswith("win"):
        assert data[:2] == b"MZ"
        offset = struct.unpack_from("<I", data, 0x3C)[0]
        assert data[offset:offset + 4] == b"PE\0\0"
        expected = 0x8664 if target.endswith("x64") else 0xAA64
        assert struct.unpack_from("<H", data, offset + 4)[0] == expected
    elif target.startswith("osx"):
        assert data[:4] == b"\xcf\xfa\xed\xfe"
        expected = 0x01000007 if target.endswith("x64") else 0x0100000C
        assert struct.unpack_from("<I", data, 4)[0] == expected
    else:
        assert data[:5] == b"\x7fELF\x02"
        expected = 62 if target.endswith("x64") else 183
        assert struct.unpack_from("<H", data, 18)[0] == expected


for target in targets:
    archive = root / f"agent-mail-attachments-{target}.zip"
    with zipfile.ZipFile(archive) as file:
        assert file.testzip() is None
        names = set(file.namelist())
        executable = "agent-mail-attachments.exe" if target.startswith("win") else "agent-mail-attachments"
        assert {".agents/plugins/marketplace.json", "README.md", "setup.mjs", server + executable,
                server + "agent-mail-attachments.dll", server + "SharpCompress.dll",
                "plugins/agent-mail-attachments/skills/agent-mail-attachments/SKILL.md",
                "plugins/agent-mail-attachments/plugin.json"} <= names
        manifest = json.loads(file.read("plugins/agent-mail-attachments/mcp.json"))
        assert manifest["mcpServers"]["agent-mail-attachments"]["command"] == "${PLUGIN_ROOT}/server/" + executable
        with file.open(server + executable) as binary:
            check(target, binary.read(4096))
        assert not any(name.endswith(".bak") or "AGENTLY_WORKSPACE" in name for name in names)
        print(f"PASS {target}: ZIP CRC, manifests, prerequisites, machine type")
