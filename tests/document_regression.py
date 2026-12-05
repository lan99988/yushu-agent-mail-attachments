"""Compare DocumentReader with e658e83 using offline fixtures and identical Release harnesses."""

import argparse
import csv
import io
import json
import os
from pathlib import Path
import random
import shutil
import statistics
import struct
import subprocess
import tempfile
from xml.sax.saxutils import escape
import zipfile


BASE = "e658e8382809ab5d7fdc5aae8bbc58c4c463cc4f"
REPO = Path(__file__).resolve().parents[1]
LIMIT = 256 * 1024
MARKER = ["", "", True]
SCHEMA = "http://schemas.openxmlformats.org"
STRICT = "http://purl.oclc.org/ooxml"
OFFICE_REL = f"{SCHEMA}/officeDocument/2006/relationships"
MIME = "application/vnd.openxmlformats-officedocument."

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SharpCompress" Version="0.50.12" />
    <PackageReference Include="PdfPig" Version="0.1.16" />
    <PackageReference Include="DocumentFormat.OpenXml" Version="3.5.1" />
  </ItemGroup>
</Project>"""

RUNNER = r"""
using System.Diagnostics;
using System.Text.Json;
using AgentMailAttachments;

var results = new SortedDictionary<string, object>();
var marker = typeof(TextPart).GetProperty("Truncated");
string[] paths = File.Exists(args[1]) ? [args[1]] : Directory.GetFiles(args[1]);
foreach (var path in paths.Order(StringComparer.Ordinal))
{
    string name = Path.GetFileName(path);
    if (args[0] == "bench")
    {
        var warm = Consume(path);
        for (int i = 0; i < 9; i++) Consume(path);
        int count = Math.Clamp(1_600_000 / Math.Max(1, (int)new FileInfo(path).Length), 8, 24);
        long allocation = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long checksum = 0;
        for (int i = 0; i < count; i++) checksum += Consume(path);
        double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds / count;
        results.Add(name, new { milliseconds, allocated = (GC.GetAllocatedBytesForCurrentThread() - allocation) / count,
            checksum = checksum / count, stable = checksum == warm * count });
        continue;
    }

    var parts = new List<object[]>();
    string status = "ok";
    using var cancellation = new CancellationTokenSource();
    if (name.StartsWith("cancel-before")) cancellation.Cancel();
    try
    {
        foreach (var part in DocumentReader.Read(path, cancellation.Token))
        {
            parts.Add([part.Location, part.Text, marker?.GetValue(part) is true]);
            if (name.StartsWith("cancel-during")) cancellation.Cancel();
        }
    }
    catch (DocumentProblem error) { status = error.Code; }
    catch (Exception error) { status = error.GetType().Name; }
    results.Add(name, new { status, parts });
}
Console.WriteLine(JsonSerializer.Serialize(results));

static long Consume(string path)
{
    long checksum = 0;
    foreach (var part in DocumentReader.Read(path, CancellationToken.None))
        checksum += part.Location.Length + part.Text.Length;
    return checksum;
}
"""


def run(*cmd, env=None):
    process = subprocess.run(cmd, cwd=REPO, env=env, capture_output=True,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if process.returncode:
        raise SystemExit((process.stdout + process.stderr).decode("utf-8", errors="replace"))
    return process.stdout


def build(directory, source, dotnet, packages, env):
    directory.mkdir()
    (directory / "Harness.csproj").write_text(PROJECT, encoding="utf-8")
    (directory / "Program.cs").write_text(RUNNER, encoding="utf-8")
    (directory / "DocumentReader.cs").write_bytes(source)
    run(dotnet, "build", directory / "Harness.csproj", "-c", "Release", "--source", packages,
        "-p:NuGetAudit=false", "-v:q", env=env)
    return directory / "bin" / "Release" / "net10.0" / "Harness.dll"


def archive(entries, compression=zipfile.ZIP_DEFLATED):
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w", compression) as file:
        for name, content in entries.items():
            file.writestr(name, content)
    return data.getvalue()


def package(main, parts, content_types, links=None, strict=False):
    rel_base = f"{STRICT}/officeDocument/relationships" if strict else OFFICE_REL

    def relationships(items):
        body = "".join(f'<Relationship Id="rId{i}" Type="{rel_base}/{kind}" Target="{target}"/>'
                       for i, (target, kind) in enumerate(items, start=1))
        return f'<Relationships xmlns="{SCHEMA}/package/2006/relationships">{body}</Relationships>'

    overrides = "".join(f'<Override PartName="/{name}" ContentType="{MIME}{kind}+xml"/>'
                        for name, kind in content_types.items())
    entries = {"[Content_Types].xml": f'<Types xmlns="{SCHEMA}/package/2006/content-types">'
               '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
               '<Default Extension="bin" ContentType="application/octet-stream"/>'
               f'{overrides}</Types>', "_rels/.rels": relationships([(main, "officeDocument")]), **parts}
    if links:
        folder, basename = main.rsplit("/", 1)
        entries[f"{folder}/_rels/{basename}.rels"] = relationships(links)
    return entries


def word(body, *, strict=False, root="document", **parts):
    main = "word/document.xml"
    ns = f"{STRICT}/wordprocessingml/main" if strict else f"{SCHEMA}/wordprocessingml/2006/main"
    return package(main, {main: f'<w:{root} xmlns:w="{ns}">{body}</w:{root}>', **parts},
                   {main: "wordprocessingml.document.main"}, strict=strict)


def workbook(rows, shared=None, *, strict=False, workbook_root="workbook", sheet_root="worksheet",
             shared_root="sst", name="账目"):
    main, sheet, sst = "xl/workbook.xml", "xl/worksheets/sheet1.xml", "xl/sharedStrings.xml"
    ns = f"{STRICT}/spreadsheetml/main" if strict else f"{SCHEMA}/spreadsheetml/2006/main"
    rel = f"{STRICT}/officeDocument/relationships" if strict else OFFICE_REL
    parts = {main: f'<{workbook_root} xmlns="{ns}" xmlns:r="{rel}"><sheets>'
                   f'<sheet name="{escape(name)}" sheetId="1" r:id="rId1"/></sheets></{workbook_root}>',
             sheet: f'<{sheet_root} xmlns="{ns}"><sheetData>{rows}</sheetData></{sheet_root}>'}
    types = {main: "spreadsheetml.sheet.main", sheet: "spreadsheetml.worksheet"}
    links = [("worksheets/sheet1.xml", "worksheet")]
    if shared is not None:
        parts[sst] = f'<{shared_root} xmlns="{ns}">{shared}</{shared_root}>'
        types[sst] = "spreadsheetml.sharedStrings"
        links.append(("sharedStrings.xml", "sharedStrings"))
    return package(main, parts, types, links, strict)


def pdf(pages):
    kids = b" ".join(f"{4+2*i} 0 R".encode() for i in range(len(pages)))
    objects = [b"<< /Type /Catalog /Pages 2 0 R >>",
               b"<< /Type /Pages /Kids [%s] /Count %d >>" % (kids, len(pages)),
               b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"]
    for i, content in enumerate(pages):
        objects.extend([b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
                        b"/Resources << /Font << /F1 3 0 R >> >> /Contents %d 0 R >>" % (5+2*i),
                        b"<< /Length %d >>\nstream\n%s\nendstream" % (len(content), content)])
    data = bytearray(b"%PDF-1.4\n")
    offsets = []
    for i, item in enumerate(objects, start=1):
        offsets.append(len(data))
        data += b"%d 0 obj\n%s\nendobj\n" % (i, item)
    xref = len(data)
    data += b"xref\n0 %d\n0000000000 65535 f \n" % (len(objects)+1)
    for offset in offsets:
        data += b"%010d 00000 n \n" % offset
    data += b"trailer\n<< /Size %d /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n" % (len(objects)+1, xref)
    return bytes(data)


def fixtures(directory):
    directory.mkdir()
    expected = {}

    def add(name, data, parts=(), status="ok", baseline="same"):
        (directory / name).write_bytes(data.encode() if isinstance(data, str) else data)
        expected[name] = ({"status": status, "parts": [list(p) for p in parts]}, baseline)

    sample = "报价😀\r\n合计"
    for encoding, bom in [("utf8", b""), ("utf8", b"\xef\xbb\xbf"), ("gb18030", b""),
                          ("utf-16-le", b"\xff\xfe"), ("utf-16-be", b"\xfe\xff"),
                          ("utf-32-le", b"\xff\xfe\x00\x00"), ("utf-32-be", b"\x00\x00\xfe\xff")]:
        add(f"encoding-{encoding}-{len(bom)}.TXT", bom + sample.encode(encoding), [("text", sample, False)])
    add("markdown.md", "# 标题\n**正文**", [("text", "# 标题\n**正文**", False)])
    add("empty.md", b"")
    add("invalid.txt", b"\xff", status="invalid_text_encoding")
    add("invalid-bom.txt", b"\xff\xfe\x00\xd8", status="invalid_text_encoding")
    add("unsupported.log", b"sample", status="unsupported_format")
    add("cancel-before.txt", sample, status="OperationCanceledException")
    add("cancel-during.csv", "a\nb", [("line:1", "a", False)], status="OperationCanceledException")
    for suffix, size in [("md", 8 << 20), ("pdf", 32 << 20), ("docx", 32 << 20)]:
        name = f"input-limit.{suffix}"
        add(name, b"", status="input_too_large")
        with (directory / name).open("r+b") as file:
            file.truncate(size + 1)

    add("csv.csv", 'A,B\r\n1,"含税\r\n三天\r到货\n""确认"""\r\n\n"",😀,\rfinal',
        [("line:1", "A\tB", False), ("lines:2-5", '1\t含税\n三天\n到货\n"确认"', False),
         ("line:6", "", False), ("line:7", "\t😀\t", False), ("line:8", "final", False)])
    for i, invalid in enumerate(['a"b', '"open', '"close" space', '"x""', 'a,b"c"']):
        add(f"invalid-{i}.csv", invalid, status="invalid_csv")

    def chunks(loc, values):
        return [(f"{loc}/part:{i}", value, False) for i, value in enumerate(values, start=1)]

    add("part-quota.csv", "a\n" * 2049, [(f"line:{i}", "a", False) for i in range(1, 2049)] + [MARKER])
    add("exact-quota.txt", "a" * LIMIT, chunks("text", ["a" * 8192] * 32) + [MARKER])
    add("surrogate-quota.csv", "a" * (LIMIT - 1) + "😀,remaining\n",
        chunks("line:1", ["a" * 8192] * 31 + ["a" * 8191]) + [MARKER])
    add("quoted-quota.csv", '"' + "a" * LIMIT + '\r\nlast"\n"unread',
        chunks("lines:1-2", ["a" * 8192] * 32) + [MARKER])
    add("quoted-oversize-invalid.csv", '"' + "a" * (LIMIT + 1), status="invalid_csv")
    add("surrogate-part.txt", "a" * 8191 + "😀z", chunks("text", ["a" * 8191, "😀z"]))

    rng = random.Random(371)
    for i in range(80):
        # Compare flags aside on arbitrary short CSV syntax, including error positions.
        add(f"csv-differential-{i}.csv", "".join(rng.choices('a,\r\n"😀', k=i)), baseline="differential")
    mixed_csv = io.StringIO()
    csv.writer(mixed_csv).writerows(rng.choices(["", "中文", 'x,"y"', "\r\n", "x\ry\nz", "😀"], k=8)
                                   for _ in range(200))
    add("csv-valid-differential.csv", mixed_csv.getvalue(), baseline="differential")

    paragraph = '<w:p><w:r><w:t>A<![CDATA[B]]></w:t><w:t/><w:t>C</w:t><w:tab/><w:br/><w:cr/></w:r></w:p>'
    rich_doc = word(f'<w:body>{paragraph}<w:p/><w:tbl><w:tr><w:tc><w:p><w:r><w:t>报价</w:t></w:r></w:p>'
                    '<w:tbl><w:tr><w:tc><w:p><w:r><w:t>inner</w:t></w:r></w:p></w:tc></w:tr></w:tbl>'
                    '<w:p><w:r><w:t>outer</w:t></w:r></w:p></w:tc></w:tr></w:tbl></w:body>')
    add("word.docx", archive(rich_doc), [("paragraph:1", "ABC\t\n\n", False),
        ("table:1/row:1/cell:1/paragraph:3", "报价", False),
        ("table:2/row:1/cell:1/paragraph:4", "inner", False),
        ("table:1/row:1/cell:1/paragraph:5", "outer", False)])
    add("word-strict.docx", archive(word(f"<w:body>{paragraph}</w:body>", strict=True)),
        [("paragraph:1", "ABC\t\n\n", False)])
    textbox = '<w:body><w:p><w:r><w:t>before</w:t><w:pict><w:txbxContent><w:p><w:r><w:t>box</w:t>'
    textbox += '</w:r></w:p></w:txbxContent></w:pict><w:t>after</w:t></w:r></w:p></w:body>'
    add("word-textbox.docx", archive(word(textbox)), [("paragraph:1", "before", False),
        ("paragraph:2", "box", False), ("paragraph:1", "after", False)])
    add("word-missing-body.docx", archive(word("")), status="invalid_office_document")
    add("word-empty-body.docx", archive(word("<w:body/>")))
    add("word-invalid-root.docx", archive(word(f"<w:body>{paragraph}</w:body>", root="other")),
        status="invalid_office_document", baseline="ok")
    add("word-invalid-leaf.docx", archive(word('<w:body><w:p><w:r><w:t>x<w:p/></w:t></w:r></w:p></w:body>')),
        status="XmlException")
    with_dtd = {**rich_doc, "word/document.xml": '<!DOCTYPE w:document [<!ENTITY e "blocked">]>'
                + rich_doc["word/document.xml"]}
    add("word-dtd.docx", archive(with_dtd), status="XmlException")
    oversized_word = '<w:body><w:p><w:r><w:t>' + "a" * (LIMIT + 1) + '</w:t></w:r></w:p></w:body>'
    add("word-output-quota.docx", archive(word(oversized_word)), chunks("paragraph:1", ["a" * 8192] * 32) + [MARKER])
    fragmented = '<w:body><w:p><w:r><w:t>' + '<![CDATA[x]]>' * 16_000 + '</w:t></w:r></w:p></w:body>'
    add("word-fragmented.docx", archive(word(fragmented)), chunks("paragraph:1", ["x" * 8192, "x" * 7808]))

    shared = '<si/><si><t> plain </t></si><si><r><rPr/><t>富</t></r><rPh><t>phonetic</t></rPh>'
    shared += '<r><t>文本</t></r></si>'
    rows = '<row r="2"><c r="A2" t="s"><v>0</v></c><c r="B2" t="s"><v> +1 </v></c>'
    rows += '<c r="C2" t="s"><v>2</v></c><c r="D2" t="inlineStr"><is><r><t>inline</t></r></is></c>'
    rows += '<c r="E2" t="b"><v>1</v></c><c r="F2"><f>2+3</f><v>5</v></c></row><row/>'
    rows += '<row><c><v>7</v></c></row>'
    for strict in (False, True):
        add(f"sheet-{strict}.xlsx", archive(workbook(rows, shared, strict=strict)),
            [("sheet:账目/row:2", "B2= plain \tC2=富文本\tD2=inline\tE2=TRUE\tF2=5", False),
             ("sheet:账目/row:4", "7", False)])
    for opt in ({"workbook_root": "bogus"}, {"sheet_root": "bogus"}, {"shared_root": "bogus"}):
        add(f"invalid-{next(iter(opt))}.xlsx", archive(workbook(rows, shared, **opt)),
            status="invalid_office_document", baseline="ok")
    for i, index in enumerate(["-1", "3", "2147483648", "bad", ""]):
        add(f"invalid-index-{i}.xlsx", archive(workbook(f'<row><c t="s"><v>{index}</v></c></row>', shared)),
            status="invalid_office_document")
    add("no-shared-table.xlsx", archive(workbook('<row><c t="s"><v>0</v></c></row>')),
        status="invalid_office_document")
    add("shared-limit.xlsx", archive(workbook(rows, "<si/>" * 100_001)), status="office_content_limit")
    add("shared-exact-limit.xlsx", archive(workbook('<row><c t="s"><v>99999</v></c></row>',
        "<si/>" * 99_999 + "<si><t>last</t></si>")), [("sheet:账目/row:1", "last", False)])
    huge_shared = f"<si><r><t>{'a' * (LIMIT - 1)}</t></r><r><t>😀tail</t></r></si>"
    add("shared-surrogate-quota.xlsx", archive(workbook('<row><c t="s"><v>0</v></c></row>', huge_shared)),
        chunks("sheet:账目/row:1", ["a" * 8192] * 31 + ["a" * 8191]) + [MARKER])
    add("wide-sheet-name.xlsx", archive(workbook('<row><c><v>x</v></c></row>', name="a" * 127 + "😀z")),
        [("sheet:" + "a" * 127 + "/row:1", "x", False)])

    add("invalid.docx", b"PK\x03\x04", status="invalid_office_zip")
    add("duplicate.docx", archive({**rich_doc, "WORD/DOCUMENT.XML": "duplicate"}), status="invalid_office_zip")
    add("entry-count.docx", archive({**rich_doc, **{f"{i}.bin": b"" for i in range(1022)}}),
        status="office_zip_limit")
    large_entry = b"x" * (16 << 20)
    add("entry-size.docx", archive({**rich_doc, "extra.bin": large_entry + b"x"}), status="office_zip_limit")
    add("expanded-size.docx", archive({**rich_doc, **{f"{i}.bin": large_entry for i in range(4)}}),
        status="office_zip_limit")
    zipped = archive({**rich_doc, "unused.bin": b"validated even when unreferenced"})
    central = zipped.rfind(b"PK\x01\x02")
    for name, offset in [("crc", 16), ("length", 24)]:
        corrupted = bytearray(zipped)
        struct.pack_into("<I", corrupted, central + offset, 0xffffffff if name == "crc" else 50)
        add(f"invalid-{name}.docx", corrupted, status="invalid_office_zip")
    stored = bytearray(archive({**rich_doc, "unused.bin": b"validated"}, zipfile.ZIP_STORED))
    struct.pack_into("<I", stored, stored.rfind(b"PK\x01\x02") + 24, 8)
    add("invalid-stored-length.docx", stored, status="invalid_office_zip")

    text_page = b"BT /F1 12 Tf 72 720 Td (Delivery: 14 days) Tj ET"
    add("page.pdf", pdf([b"", text_page]), [("page:2", "Delivery: 14 days", False)])
    add("empty.pdf", pdf([b""]), status="pdf_no_text")
    image = b"q 16 0 0 16 0 0 cm BI /W 1 /H 1 /CS /RGB /BPC 8 ID \x00\x00\x00 EI Q"
    add("image.pdf", pdf([image]), status="pdf_requires_ocr")
    return expected


def benchmarks(directory):
    directory.mkdir()
    (directory / "plain.csv").write_bytes(("合计,北京,Sales,10,504.52,一般业务\r\n" * 1800).encode())
    (directory / "quoted.csv").write_bytes(('"A, B","含税\r\n三天到货","""备注""",14\n' * 1600).encode())
    (directory / "wide.csv").write_bytes(("报价," + "a" * (3 << 20) + ",完\n").encode())
    (directory / "utf8.txt").write_text("中文报价 Total 😀\n" * 12000, encoding="utf-8")
    (directory / "gb18030.md").write_bytes(("# 报价\n备注：合计交货\n" * 12000).encode("gb18030"))
    paragraph = "<w:p>" + "<w:r><w:t>报价 Item</w:t></w:r>" * 9 + "</w:p>"
    body = f"<w:body>{paragraph * 1400}</w:body>"
    (directory / "word.docx").write_bytes(archive(word(body)))
    binary = random.Random(82).randbytes(6 << 20)
    (directory / "word-image.docx").write_bytes(archive(word(body, **{"word/media/image.bin": binary})))
    shared = "".join(f"<si><t>商品 {i}</t></si>" for i in range(25000))
    rows = "".join("<row>" + "".join(f'<c r="{chr(65+j)}{i+1}" t="s"><v>{i*5+j}</v></c>'
                                   for j in range(5)) + "</row>" for i in range(1400))
    (directory / "sheet.xlsx").write_bytes(archive(workbook(rows, shared)))
    page = b"BT /F1 12 Tf 72 720 Td (Delivery: 14 days) Tj ET"
    (directory / "page.pdf").write_bytes(pdf([page] * 16))


def verify(dotnet, builds, directory, expected, env):
    before, after = [json.loads(run(dotnet, assembly, "verify", directory, env=env)) for assembly in builds]
    problems = []
    for name, (wanted, baseline) in expected.items():
        old, new = before[name], after[name]
        if baseline == "differential":
            wanted = old
        if new != wanted:
            problems.append(f"{name}: current {str(new)[:180]} != {str(wanted)[:180]}")
        if baseline == "same":
            old_expected = {**wanted, "parts": [p for p in wanted["parts"] if p != MARKER]}
            if old != old_expected:
                problems.append(f"{name}: baseline {str(old)[:180]} != {str(old_expected)[:180]}")
        elif baseline != "differential" and old["status"] != baseline:
            problems.append(f"{name}: baseline status {old['status']} != {baseline}")
    if problems:
        raise SystemExit("\n".join(problems))
    print(f"PASS: {len(expected)} fixtures against both readers, including quota markers and Office root validation.")


def measure(dotnet, builds, directory, rounds, env):
    before, after = [json.loads(run(dotnet, assembly, "verify", directory, env=env)) for assembly in builds]
    for name, result in after.items():
        data = [part for part in result["parts"] if part != MARKER]
        if {**result, "parts": data} != before[name] or result["status"] != "ok":
            raise SystemExit(f"Benchmark fixture changed content or citation: {name}")
    bench_env = {**env, "DOTNET_TieredCompilation": "0"}
    for fixture in sorted(directory.iterdir()):
        name = fixture.name
        by_version = [[], []]
        for round_number in range(rounds):
            for i in ([0, 1] if round_number % 2 == 0 else [1, 0]):
                sample = json.loads(run(dotnet, builds[i], "bench", fixture, env=bench_env))
                by_version[i].append(sample[name])
        assert len({p["checksum"] for version in by_version for p in version}) == 1, name
        assert all(p["stable"] for version in by_version for p in version), name
        left, right = [[p["milliseconds"] for p in version] for version in by_version]
        before, after = statistics.median(left), statistics.median(right)
        allocated = [round(statistics.median(p["allocated"] for p in version) / 1024)
                     for version in by_version]
        print(f"{name:19} {before:8.3f} -> {after:8.3f} ms {before/after:5.2f}x "
              f"[{min(left):.3f}..{max(left):.3f} / {min(right):.3f}..{max(right):.3f}] "
              f"alloc {allocated[0]} -> {allocated[1]} KiB", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, default=shutil.which("dotnet"), required=not shutil.which("dotnet"))
    parser.add_argument("--packages", type=Path, required=True)
    parser.add_argument("--rounds", type=int, default=0, help="Alternating benchmark runs per reader, after verification.")
    args = parser.parse_args()
    baseline = run("git", "show", f"{BASE}:DocumentReader.cs")
    current = (REPO / "DocumentReader.cs").read_bytes()
    print(f"DocumentReader.cs physical LOC ({BASE[:7]} -> working tree): "
          f"{len(baseline.splitlines())} -> {len(current.splitlines())}", flush=True)
    with tempfile.TemporaryDirectory(prefix="yushu-mail-doc-") as temp:
        root = Path(temp)
        env = {**os.environ, "NUGET_PACKAGES": str(args.packages), "DOTNET_CLI_HOME": str(root),
               "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_CLI_UI_LANGUAGE": "en"}
        builds = [build(root / name, source, args.dotnet, args.packages, env)
                  for name, source in [("before", baseline), ("after", current)]]
        cases = root / "cases"
        verify(args.dotnet, builds, cases, fixtures(cases), env)
        if args.rounds > 0:
            perf = root / "bench"
            benchmarks(perf)
            measure(args.dotnet, builds, perf, args.rounds, env)


if __name__ == "__main__":
    main()
