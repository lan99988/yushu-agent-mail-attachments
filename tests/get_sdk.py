"""Collect the verified official Windows SDK when a proxy stalls on large downloads."""
import concurrent.futures
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from urllib.request import urlopen

base = Path(sys.argv[1])
base.mkdir(parents=True, exist_ok=True)
metadata_url = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json"
no_window = getattr(subprocess, "CREATE_NO_WINDOW", 0)
meta = json.loads(subprocess.check_output(["curl.exe", "-fsS", "--max-time", "20", metadata_url], creationflags=no_window))
sdk = next(s for r in meta["releases"] for s in r["sdks"] if s["version"] == meta["latest-sdk"])
descriptor = next(f for f in sdk["files"] if f["rid"] == "win-x64" and f["url"].endswith(".zip"))
url = descriptor["url"]
headers = subprocess.check_output(["curl.exe", "-fsSI", "--max-time", "20", url], text=True, creationflags=no_window)
total = int(re.findall(r"(?im)^content-length:\s*(\d+)", headers)[-1])
print("SDK", sdk["version"], "bytes", total, flush=True)
size = 4 * 1024 * 1024
part_folder = base / "sdk-parts"
part_folder.mkdir(exist_ok=True)


def download(start):
    end = min(total, start + size) - 1
    path = part_folder / f"{start:010d}"
    if not path.exists() or path.stat().st_size != end - start + 1:
        for i in range(3):
            completed = subprocess.run(["curl.exe", "-fsS", "--connect-timeout", "8", "--max-time", "40",
                                        "--range", f"{start}-{end}", f"{url}?downloadPart={start}",
                                        "-o", str(path)], capture_output=True, creationflags=no_window)
            if completed.returncode == 0 and path.stat().st_size == end - start + 1:
                break
        else:
            raise RuntimeError(f"SDK download range {start}-{end} failed: {completed.stderr.decode(errors='replace')}")
    return path


offsets = list(range(0, total, size))
with concurrent.futures.ThreadPoolExecutor(max_workers=12) as executor:
    futures = {executor.submit(download, offset): offset for offset in offsets}
    for index, job in enumerate(concurrent.futures.as_completed(futures), 1):
        job.result()
        if index % 10 == 0 or index == len(offsets):
            print(f"{index}/{len(offsets)} chunks", flush=True)
archive = base / "sdk-verified.zip"
with archive.open("wb") as output:
    for offset in offsets:
        with (part_folder / f"{offset:010d}").open("rb") as chunk:
            shutil.copyfileobj(chunk, output)
with archive.open("rb") as source:
    # hashlib.file_digest requires Python 3.11.
    digest = hashlib.sha512()
    for block in iter(lambda: source.read(1024 * 1024), b""):
        digest.update(block)
    assert digest.hexdigest() == descriptor["hash"].lower(), "SDK SHA-512 verification failed"
dest = base / "dotnet10"
dest.mkdir(exist_ok=True)
subprocess.run(["tar.exe", "-xf", str(archive), "-C", str(dest)], check=True, creationflags=no_window)
subprocess.run([str(dest / "dotnet.exe"), "--version"], check=True, creationflags=no_window)
