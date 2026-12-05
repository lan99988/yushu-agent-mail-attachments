"""Compare ArchiveReader with e658e83 using the same offline .NET 10 harness."""

import argparse
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import random
import re
import statistics
import struct
import subprocess
import tempfile
import zipfile
import zlib


REPO = Path(__file__).resolve().parents[1]
BASELINE = "e658e8382809ab5d7fdc5aae8bbc58c4c463cc4f"
SHARPCOMPRESS = "0.50.12"
MAX_BYTES = 200 * 1024 * 1024
HIDDEN = getattr(subprocess, "CREATE_NO_WINDOW", 0)

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="SharpCompress" Version="{version}" /></ItemGroup>
</Project>
"""

RUNNER = r'''
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AgentMailAttachments;

var plan = JsonSerializer.Deserialize<Plan>(File.ReadAllText(args[0]),
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
var output = Directory.CreateDirectory(args[1]).FullName;
var link = Path.Combine(output, "junction");
var target = Directory.CreateDirectory(Path.Combine(output, "target")).FullName;
if (ArchiveBudget.MaxDepth != 3 || ArchiveBudget.MaxFiles != 200 || ArchiveBudget.MaxBytes != 200L * 1024 * 1024)
    throw new Exception("Archive budget constants changed.");

if (plan.Cases.Any(c => c.Junction))
{
    if (OperatingSystem.IsWindows())
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "New-Item -ErrorAction Stop -ItemType Junction -Path $env:ARCHIVE_TEST_LINK -Target $env:ARCHIVE_TEST_TARGET | Out-Null" })
            start.ArgumentList.Add(arg);
        start.Environment["ARCHIVE_TEST_LINK"] = link;
        start.Environment["ARCHIVE_TEST_TARGET"] = target;
        using var process = Process.Start(start)!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new Exception("Could not create an isolated junction.");
    }
    else
        Directory.CreateSymbolicLink(link, target);
}

// The baseline has no path budget to seed. Use the same runner for both assemblies.
var chargePath = typeof(ArchiveBudget).GetMethod("ChargePath", BindingFlags.Instance | BindingFlags.NonPublic);
var budgets = new Dictionary<string, ArchiveBudget>();
var results = new List<object>();
foreach (var (example, index) in plan.Cases.Select((example, index) => (example, index)))
{
    var path = Path.Combine(output, index.ToString());
    if (example.Junction)
        path = Path.Combine(link, "unpack");
    if (example.Occupied)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "sentinel.txt"), "untouched");
    }

    var budget = new ArchiveBudget();
    if (example.Group is { } group && !budgets.TryAdd(group, budget))
        budget = budgets[group];
    if (example.SeedBytes != 0)
        budget.ChargeBytes(example.SeedBytes);
    for (var i = 0; i < example.SeedPaths; i++)
        chargePath?.Invoke(budget, null);

    string status;
    Dictionary<string, string>? files = null;
    try
    {
        ArchiveReader.Extract(example.Archive, path, example.Password, budget,
            new CancellationToken(example.Cancel));
        status = "ok";
        files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetRelativePath(path, file).Replace(Path.DirectorySeparatorChar, '/'),
            file =>
            {
                using var stream = File.OpenRead(file);
                return Convert.ToHexStringLower(SHA256.HashData(stream));
            });
    }
    catch (ArchiveProblem problem)
    {
        status = problem.Code;
        if (problem.Message != status || problem.InnerException is not null)
            throw new Exception("An archive error leaked exception details.");
    }
    catch (OperationCanceledException) { status = "canceled"; }

    if (example.Occupied && File.ReadAllText(Path.Combine(path, "sentinel.txt")) != "untouched")
        throw new Exception("The preexisting output changed.");
    results.Add(new { status, files });
    if (!example.Junction && Directory.Exists(path))
        Directory.Delete(path, recursive: true);
}
if (Directory.EnumerateFileSystemEntries(target).Any())
    throw new Exception("Extraction wrote through a reparse point.");
if (Directory.Exists(link))
    Directory.Delete(link);

if (OperatingSystem.IsWindows() && plan.Benchmarks.Length > 0 && plan.Cpu is int cpu)
{
    using var process = Process.GetCurrentProcess();
    process.ProcessorAffinity = (nint)(1UL << cpu);
}

var timings = new Dictionary<string, double[]>();
foreach (var archive in plan.Benchmarks)
{
    var path = Path.Combine(output, "timed");
    var times = new List<double>();
    for (var sample = -5; sample < plan.Samples; sample++)
    {
        var start = Stopwatch.GetTimestamp();
        ArchiveReader.Extract(archive, path, null, new ArchiveBudget(), CancellationToken.None);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Directory.Delete(path, recursive: true);
        if (sample >= 0)
            times.Add(elapsed);
    }
    timings[Path.GetFileName(archive)] = times.ToArray();
}
Console.WriteLine(JsonSerializer.Serialize(new { results, timings }));

record Example(string Archive, string? Password, string? Group, int SeedBytes, int SeedPaths,
    bool Cancel, bool Junction, bool Occupied);
record Plan(Example[] Cases, string[] Benchmarks, int Samples, int? Cpu);
'''


def run(arguments, **kwargs):
    return subprocess.run(arguments, check=True, creationflags=HIDDEN, **kwargs)


def write_zip(path, entries, method=zipfile.ZIP_STORED):
    with zipfile.ZipFile(path, "w", compression=method) as archive:
        for name, data in entries:
            archive.writestr(name, data)


def manifest(entries):
    return {name: hashlib.sha256(data).hexdigest() for name, data in entries if not name.endswith("/")}


def fixtures(root, upstream):
    cases = []
    expected = []

    def check(path, status="ok", files=None, **settings):
        cases.append({"archive": str(path), **settings})
        expected.append((path.name, status, files))

    def zipped(name, entries, method=zipfile.ZIP_STORED):
        path = root / (name + ".zip")
        write_zip(path, entries, method)
        return path

    text = [("项目/摘要.txt", b"hello\n"), ("项目/", b""), ("empty.txt", b"")]
    small = zipped("ordinary", text, zipfile.ZIP_DEFLATED)
    check(small, files=manifest(text))
    check(small, "canceled", cancel=True)
    check(small, "unsafe_archive", occupied=True)
    check(small, "unsafe_archive", junction=True)
    check(zipped("empty", []), files={})

    for method in (zipfile.ZIP_BZIP2, zipfile.ZIP_LZMA):
        check(zipped(f"method-{method}", text[:1], method), files=manifest(text[:1]))

    class LegacyName(zipfile.ZipInfo):
        def _encodeFilenameFlags(self):
            return self.filename.encode("cp437"), self.flag_bits

    legacy = root / "cp437.zip"
    with zipfile.ZipFile(legacy, "w") as archive:
        archive.writestr(LegacyName("café.txt"), b"legacy")
        archive.comment = b"x" * 65535
    check(legacy, files=manifest([("café.txt", b"legacy")]))

    zip64 = root / "zip64.zip"
    saved_limit = zipfile.ZIP64_LIMIT
    try:
        zipfile.ZIP64_LIMIT = 12
        write_zip(zip64, [("data.txt", b"ordinary Zip64 data")])
    finally:
        zipfile.ZIP64_LIMIT = saved_limit
    content = bytearray(zip64.read_bytes())
    assert content[-42:-38] == b"PK\x06\x07"
    struct.pack_into("<HHII", content, len(content) - 14, 65535, 65535, 0xFFFFFFFF, 0xFFFFFFFF)
    zip64.write_bytes(content)
    check(zip64, files=manifest([("data.txt", b"ordinary Zip64 data")]))
    damaged_zip64 = root / "short-zip64-record.zip"
    struct.pack_into("<Q", content, len(content) - 94, 45)
    damaged_zip64.write_bytes(content)
    check(damaged_zip64, "corrupt")

    for index, names in enumerate([
        ["Abc.txt", "abc.txt"], ["café.txt", "cafe\u0301.txt"],
        ["folder", "folder/note.txt"], ["folder/", "FOLDER/note.txt"], ["folder/./note.txt"], ["a\u0085.txt"]
    ]):
        check(zipped(f"path-{index}", [(name, b"" if name.endswith("/") else b"note")
                                     for name in names]), "unsafe_archive")

    crc = zipped("crc", [("a.txt", b"integrity marker")])
    crc.write_bytes(crc.read_bytes().replace(b"integrity marker", b"Integrity marker", 1))
    check(crc, "corrupt")
    link = root / "link-metadata.zip"
    with zipfile.ZipFile(link, "w") as archive:
        info = zipfile.ZipInfo("link.txt")
        info.create_system = 3
        info.external_attr = 0o120777 << 16
        archive.writestr(info, b"within-output.txt")
    check(link, "unsafe_archive")

    split = root / "split.zip"
    content = bytearray(small.read_bytes())
    struct.pack_into("<H", content, len(content) - 18, 1)
    split.write_bytes(content)
    check(split, "unsupported")

    short = root / "short.zip"
    short.write_bytes(small.read_bytes()[:-5])
    check(short, "corrupt")
    damaged_directory = root / "directory-size.zip"
    content = bytearray(small.read_bytes())
    # A damaged central-directory size in an otherwise readable archive.
    struct.pack_into("<I", content, len(content) - 10, 1)
    damaged_directory.write_bytes(content)
    check(damaged_directory, "corrupt")
    unknown = root / "unknown.zip"
    unknown.write_bytes(b"an ordinary text file")
    check(unknown, "unsupported")
    for name, signature in [
        ("partial.rar", b"Rar!\x1a\x07\x00"),
        ("partial-rar5.rar", b"Rar!\x1a\x07\x01\x00"),
        ("partial.7z", b"7z\xbc\xaf\x27\x1c"),
    ]:
        partial = root / name
        partial.write_bytes(signature)
        check(partial, "corrupt")

    # Minimal complete RAR main and end headers with ordinary CRCs and no entries.
    rar4 = root / "empty-rar4.rar"
    headers = (struct.pack("<BHH6x", 0x73, 0, 13), struct.pack("<BHH", 0x7B, 0, 7))
    rar4.write_bytes(b"Rar!\x1a\x07\x00" + b"".join(
        struct.pack("<H", zlib.crc32(header) & 0xFFFF) + header for header in headers))
    check(rar4, files={})
    rar5 = root / "empty-rar5.rar"
    headers = (b"\x03\x01\x00\x00", b"\x03\x05\x00\x00")
    rar5.write_bytes(b"Rar!\x1a\x07\x01\x00" + b"".join(
        struct.pack("<I", zlib.crc32(header)) + header for header in headers))
    check(rar5, files={})

    entries = [(f"{i}.txt", b"") for i in range(100)]
    hundred = zipped("hundred", entries)
    for _ in range(2):
        check(hundred, files=manifest(entries), group="files")
    check(small, "limit", group="files")

    directories = zipped("directory-budget", [("parent/child/", b""), ("parent/", b"")])
    check(directories, files={}, group="paths", seedPaths=4094)
    check(root / "empty.zip", files={}, group="paths")
    check(zipped("one-directory", [("another/", b"")]), "limit", group="paths")

    edge = zipped("edge", [("short.txt", b"x" * 16)])
    check(edge, files=manifest([("short.txt", b"x" * 16)]), group="bytes", seedBytes=MAX_BYTES - 16)
    empty_file = [("empty.txt", b"")]
    check(zipped("zero-length-entry", empty_file), files=manifest(empty_file), group="bytes")
    check(edge, "limit", group="bytes")
    check(edge, "limit", seedBytes=MAX_BYTES - 15)
    check(crc, "corrupt", group="failed-bytes", seedBytes=MAX_BYTES - len(b"integrity marker"))
    check(edge, "limit", group="failed-bytes")

    if upstream is not None:
        normal = """
        Zip.deflate.zip Zip.deflate.dd.zip Zip.deflate.dd-.zip Zip.zip64.zip Zip.ppmd.zip
        Rar.rar Rar.solid.rar Rar5.rar Rar5.solid.rar Rar5.crc_blake2.rar
        7Zip.solid.1block.7z 7Zip.solid.Deflate.7z 7Zip.nonsolid.7z 7Zip.EmptyStream.7z
        """.split()
        encrypted = {
            "12345678": ["Zip.deflate.pkware.zip"],
            "test": """
            Zip.deflate.WinzipAES.zip Zip.deflate.WinzipAES2.zip
            Rar.encrypted_filesAndHeader.rar Rar.encrypted_filesOnly.rar
            Rar5.encrypted_filesAndHeader.rar Rar5.encrypted_filesOnly.rar
            Rar5.solid.encrypted_headers.rar
            """.split(),
            "testpassword": ["7Zip.LZMA.Aes.7z", "7Zip.LZMA2.Aes.7z"],
            "secret": ["7z-encrypted-header.7z"],
        }
        with zipfile.ZipFile(upstream) as source:
            prefix = next(name.split("tests/TestArchives/Archives/")[0] for name in source.namelist()
                          if name.endswith("tests/TestArchives/Archives/Rar.rar")) + "tests/TestArchives/Archives/"
            for name in normal + encrypted["12345678"] + encrypted["test"] + encrypted["testpassword"] + [
                "Rar.multi.solid.part01.rar",
            ]:
                (root / name).write_bytes(source.read(prefix + name))
            header_test = next(name for name in source.namelist() if name.endswith("/SevenZipPasswordExceptionTests.cs"))
            encoded = re.search(rb'EncryptedHeader\s*=\s*"([^"]+)"', source.read(header_test))[1]
            (root / encrypted["secret"][0]).write_bytes(base64.b64decode(encoded))
        for name in normal:
            check(root / name)
        for password, names in encrypted.items():
            for name in names:
                expected_files = manifest([("data.txt", b"hello")]) if password == "secret" else None
                check(root / name, password=password, files=expected_files)
                check(root / name, "password_required")
                check(root / name, "password_invalid", password="wrong-test-password")
        check(root / "Rar.multi.solid.part01.rar", "unsupported")
        for name in ("Rar.rar", "Rar5.rar", "7Zip.solid.1block.7z", "Zip.deflate.WinzipAES.zip",
                     "Rar.encrypted_filesAndHeader.rar", "Rar5.encrypted_filesAndHeader.rar"):
            damaged = root / ("short-" + name)
            intact = (root / name).read_bytes()
            damaged.write_bytes(intact[:len(intact) * 2 // 3])
            password = "test" if "encrypted" in name or name.endswith(".zip") else None
            # RAR4's encrypted body can surface the same decoder error for damage and a wrong password.
            status = "password_invalid" if name == "Rar.encrypted_filesAndHeader.rar" else "corrupt"
            check(damaged, status, password=password)

        aes = root / "Zip.deflate.WinzipAES.zip"
        with zipfile.ZipFile(aes) as archive:
            entry = next(item for item in archive.infolist() if not item.is_dir())
        content = bytearray(aes.read_bytes())
        name_length, extra_length = struct.unpack_from("<HH", content, entry.header_offset + 26)
        tag_end = entry.header_offset + 30 + name_length + extra_length + entry.compress_size
        content[tag_end - 1] ^= 1
        bad_tag = root / "damaged-aes-tag.zip"
        bad_tag.write_bytes(content)
        check(bad_tag, "corrupt", password="test")
    return cases, expected


def benchmark_fixtures(root):
    rng = random.Random(20261130)
    # Synthetic report rows. Each large fixture yields 16 MiB of files.
    payloads = []
    for part in range(4):
        rows = io.BytesIO()
        while rows.tell() < 4 * 1024 * 1024:
            rows.write(f"2026-11-30,report-{part},{rng.randrange(1_000_000)},{rng.randbytes(12).hex()}\n".encode())
        payloads.append((f"report-{part}.csv", rows.getvalue()[:4 * 1024 * 1024]))
    small = [(f"d{i // 20}/input/text-{i}.txt", payloads[i % 4][1][i:i + 2048]) for i in range(180)]
    specs = (
        ("zip-deflate-16MiB.zip", payloads, zipfile.ZIP_DEFLATED),
        ("zip-stored-16MiB.zip", payloads, zipfile.ZIP_STORED),
        ("zip-deflate-180-files.zip", small, zipfile.ZIP_DEFLATED),
    )
    for name, entries, method in specs:
        write_zip(root / name, entries, method)
    return [str(root / name) for name, _, _ in specs]


def build(dotnet, env, location, source, archive_source):
    location.mkdir()
    (location / "Harness.csproj").write_text(PROJECT.format(version=SHARPCOMPRESS), encoding="utf-8")
    (location / "Program.cs").write_text(RUNNER, encoding="utf-8")
    (location / "ArchiveReader.cs").write_bytes(source)
    completed = run([dotnet, "build", "Harness.csproj", "-c", "Release", "--source", str(archive_source),
                     "--disable-build-servers", "-v", "quiet", "-p:NuGetAudit=false"],
                    cwd=location, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
    print(completed.stdout.strip())
    return location / "bin" / "Release" / "net10.0" / "Harness.dll"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True, type=Path)
    parser.add_argument("--packages", required=True, type=Path)
    parser.add_argument("--upstream", type=Path, help="Local SharpCompress 0.50.12 source ZIP")
    parser.add_argument("--samples", default=7, type=int, help="Timed samples per round, 0 skips benchmarking")
    parser.add_argument("--cpu", type=int, help="Windows logical CPU used for timed runs")
    args = parser.parse_args()
    if args.cpu is not None and (os.name != "nt" or not 0 <= args.cpu < struct.calcsize("P") * 8):
        parser.error("--cpu requires a Windows logical CPU index in the current processor group")
    if args.samples < 0:
        parser.error("--samples must be nonnegative")
    dotnet = str(args.dotnet.resolve())
    before = run(["git", "show", f"{BASELINE}:ArchiveReader.cs"], cwd=REPO, stdout=subprocess.PIPE).stdout
    after = (REPO / "ArchiveReader.cs").read_bytes()
    print(f"{BASELINE[:7]} -> working tree, LOC {len(before.splitlines())} -> {len(after.splitlines())}")

    with tempfile.TemporaryDirectory(prefix="archive-regression-") as folder:
        root = Path(folder)
        source = root / "offline-source"
        source.mkdir()
        env = dict(os.environ, NUGET_PACKAGES=str(args.packages.resolve()), DOTNET_CLI_HOME=str(root / "dotnet-home"),
                   DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1", DOTNET_CLI_UI_LANGUAGE="en-US")
        assemblies = {key: build(dotnet, env, root / key, contents, source)
                      for key, contents in (("baseline", before), ("working", after))}
        data = root / "fixtures"
        data.mkdir()
        cases, expected = fixtures(data, args.upstream)
        plan = root / "plan.json"

        def execute(key, test_cases, benchmarks, index):
            plan.write_text(json.dumps(dict(cases=test_cases, benchmarks=benchmarks, samples=args.samples, cpu=args.cpu)),
                            encoding="utf-8")
            result = run([dotnet, str(assemblies[key]), str(plan), str(root / f"{key}-{index}")],
                         env=env, stdout=subprocess.PIPE, text=True, encoding="utf-8")
            return json.loads(result.stdout)

        baseline = execute("baseline", cases, [], -1)["results"]
        working = execute("working", cases, [], -1)["results"]
        failures = []
        baseline_deviations = []
        for (name, status, files), old, new in zip(expected, baseline, working, strict=True):
            if old["status"] != status or (files is not None and old["files"] != files):
                baseline_deviations.append(f"{name} ({old['status']} vs {status})")
            if new["status"] != status or (files is not None and new["files"] != files):
                failures.append(f"{name} expected {status}: {new}")
            elif status == "ok" and old["status"] == "ok" and old["files"] != new["files"]:
                failures.append(f"{name} extracted paths or SHA-256 differ from baseline")
        print(f"Baseline deviations {len(baseline_deviations)}/{len(cases)}: {', '.join(baseline_deviations)}")
        print(f"Working tree regression {len(cases) - len(failures)}/{len(cases)} passed")
        for failure in failures:
            print(f"FAIL {failure}")
        if failures or not args.samples:
            return int(bool(failures))

        benchmarks = benchmark_fixtures(data)
        if args.upstream is not None:
            benchmarks.extend(str(data / name) for name in ("Rar.solid.rar", "Rar5.solid.rar", "7Zip.solid.1block.7z"))
        collected = {key: {Path(name).name: [] for name in benchmarks} for key in assemblies}
        for index, key in enumerate(("baseline", "working", "working", "baseline")):
            for workload, times in execute(key, [], benchmarks, index)["timings"].items():
                collected[key][workload].extend(times)
        for workload, times in collected["baseline"].items():
            old = statistics.median(times)
            working_times = collected["working"][workload]
            new = statistics.median(working_times)
            print(f"{workload}: median of {len(times)} {old:.2f} -> {new:.2f} ms ({old / new:.2f}x), "
                  f"ranges {min(times):.2f}-{max(times):.2f} / {min(working_times):.2f}-{max(working_times):.2f} ms")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except subprocess.CalledProcessError as error:
        if error.stdout:
            print(error.stdout)
        raise
