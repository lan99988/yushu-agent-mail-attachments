"""Exercise the packaged stdio server with local fixture email, no live credentials."""

import argparse
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import zipfile


def zip_file(path, entries):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as package:
        for name, contents in entries.items():
            package.writestr(name, contents)


def office_fixtures(data):
    ns = "http://schemas.openxmlformats.org"
    rel = f"{ns}/package/2006/relationships"
    office_rel = f"{ns}/officeDocument/2006/relationships"
    types = f"{ns}/package/2006/content-types"
    word = f"{ns}/wordprocessingml/2006/main"
    sheet = f"{ns}/spreadsheetml/2006/main"
    mime = "application/vnd.openxmlformats-officedocument."

    def relationships(target, kind="officeDocument"):
        return (f'<Relationships xmlns="{rel}"><Relationship Id="rId1" '
                f'Type="{office_rel}/{kind}" Target="{target}"/></Relationships>')

    def content_types(parts):
        overrides = "".join(f'<Override PartName="/{name}" ContentType="{mime}{kind}+xml"/>' for name, kind in parts)
        return (f'<Types xmlns="{types}"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
                f'<Default Extension="xml" ContentType="application/xml"/>{overrides}</Types>')

    doc = "word/document.xml"
    zip_file(data / "报价说明.docx", {"[Content_Types].xml": content_types([(doc, "wordprocessingml.document.main")]),
              "_rels/.rels": relationships(doc),
              doc: f'<w:document xmlns:w="{word}"><w:body><w:p><w:r><w:t>交期五个工作日</w:t></w:r></w:p>'
                   '<w:tbl><w:tr><w:tc><w:p><w:r><w:t>表格报价 709</w:t></w:r></w:p></w:tc></w:tr></w:tbl>'
                   '</w:body></w:document>'})
    book = "xl/workbook.xml"
    row_file = "xl/worksheets/sheet1.xml"
    zip_file(data / "明细.xlsx", {"[Content_Types].xml": content_types([(book, "spreadsheetml.sheet.main"),
              (row_file, "spreadsheetml.worksheet")]), "_rels/.rels": relationships(book),
              book: f'<workbook xmlns="{sheet}" xmlns:r="{office_rel}"><sheets><sheet name="税率" sheetId="1" r:id="rId1"/></sheets></workbook>',
              "xl/_rels/workbook.xml.rels": relationships("worksheets/sheet1.xml", "worksheet"),
              row_file: f'<worksheet xmlns="{sheet}"><sheetData><row r="2"><c r="B2"><v>168</v></c></row></sheetData></worksheet>'})
    text = b"BT /F1 12 Tf 72 720 Td (Delivery: 14 days) Tj ET"
    objects = [b"<< /Type /Catalog /Pages 2 0 R >>",
               b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
               b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
               b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
               b"<< /Length %d >>\nstream\n%s\nendstream" % (len(text), text)]
    pdf = bytearray(b"%PDF-1.4\n")
    offsets = []
    for i, item in enumerate(objects, 1):
        offsets.append(len(pdf))
        pdf.extend(b"%d 0 obj\n%s\nendobj\n" % (i, item))
    xref = len(pdf)
    pdf.extend(b"xref\n0 6\n0000000000 65535 f \n")
    for offset in offsets:
        pdf.extend(b"%010d 00000 n \n" % offset)
    pdf.extend(b"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n" % xref)
    (data / "delivery.pdf").write_bytes(pdf)


def seed(base, archives):
    data = base / "fixtures"
    data.mkdir()
    zip_file(data / "inner.zip", {"报价明细.csv": "编号,单价,备注\n1,508.25,\"含税\n三天到货\"\n"})
    zip_file(data / "报价.zip", {"内层.zip": (data / "inner.zip").read_bytes(), "说明.txt": "交期：三天"})
    zip_file(data / "越界.zip", {"../escaped.txt": "must not escape"})
    zip_file(data / "超限.zip", {f"{i}.txt": "one" for i in range(201)})
    (data / "坏包.zip").write_bytes(b"PK\x03\x04" + b"not valid ZIP")
    (data / "报价.txt").write_bytes("项目,总额\n服务,4000\n".encode("gb18030"))
    office_fixtures(data)
    if archives:
        for source, dest in archives:
            shutil.copyfile(source, data / dest)
    selected = [path.name for path in data.iterdir() if path.name not in {"inner.zip", "超限.zip"}] + ["超限.zip"]
    manifest = {
        "msg_fixture": {
            "body": "报价.zip 解压密码：EmailFixtureSecret\n" +
                    "\n".join(f"{name} 解压密码：" + ("testpassword" if name.endswith(".7z") else "test")
                              for name in selected if name.startswith("auto-")) +
                    "\n错误密码.zip 解压密码：incorrect",
            "files": selected,
        }
    }
    (data / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    return data


CLI = r"""
const fs = require('node:fs'), path = require('node:path');
const fixtures = process.env.FIXTURE_DIRECTORY;
const manifest = JSON.parse(fs.readFileSync(path.join(fixtures, 'manifest.json'), 'utf8'));
const args = process.argv.slice(2);
const flag = n => args[args.indexOf(n) + 1];
const source = {message_id: 'msg_fixture', subject:'供应商报价', from:{email:'orders@example.test'}, created_at:'2026-11-20T01:00:00Z'};
const files = manifest.msg_fixture.files;
const out = data => process.stdout.write(JSON.stringify({ok:true,data}));
switch(args.slice(0,2).join(' ')){
 case 'auth status': out({logged_in:true, workspace:process.env.AGENTLY_WORKSPACE, storage:'fixture', token_status:'valid'}); break;
 case '+me': out({aliases:[{email:'agent@example.test'}]}); break;
 case 'message +search':
 case 'message +list':
  out({data:[source], pagination:{has_more:false}}); break;
 case 'message +read':
  if(flag('--id') !== source.message_id) process.exit(42);
  out({...source, body:manifest.msg_fixture.body, body_format:'PLAIN',
    attachments:[...files.map((f,i)=>({filename:f,attachment_id:'att_'+i,size:fs.statSync(path.join(fixtures,f)).size})),
                 {filename:'large.zip', download_url:'https://example.test/fixture'}]}); break;
 case 'attachment +download': {
  const i = Number(flag('--att').slice(4)), name = files[i];
  if(flag('--msg') !== source.message_id || !name || flag('--output') !== '.') process.exit(42);
  const saved_to = path.resolve(name);
  fs.copyFileSync(path.join(fixtures,name), saved_to);
  out({saved_to, filename:name}); break;
 }
 default: process.exit(42);
}
"""


class Client:
    def __init__(self, command, env):
        self.next_id = 0
        self.responses = queue.Queue()
        self.process = subprocess.Popen(
            command, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)
        )
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.process.stdout:
            try:
                self.responses.put(json.loads(line))
            except json.JSONDecodeError as error:
                self.responses.put(error)
        self.responses.put(None)

    def rpc(self, method, params=None, response=True):
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        if response:
            self.next_id += 1
            message["id"] = self.next_id
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()
        if response:
            end = time.monotonic() + 140
            while time.monotonic() < end:
                answer = self.responses.get(timeout=max(0, end - time.monotonic()))
                if isinstance(answer, Exception):
                    raise answer
                if answer is None:
                    raise RuntimeError("server exited before replying")
                if answer.get("id") == self.next_id:
                    assert "result" in answer, answer
                    return answer["result"]
            raise TimeoutError(method)

    def call(self, name, arguments):
        response = self.rpc("tools/call", {"name": name, "arguments": arguments})
        output = json.loads(response["content"][0]["text"])
        assert "EmailFixtureSecret" not in str(output) and "incorrect" not in str(output)
        return output

    def close(self):
        self.process.stdin.close()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=10)
        for pipe in (self.process.stdout, self.process.stderr):
            pipe.close()


def run(executable, archives):
    with tempfile.TemporaryDirectory(prefix="agent-mail-mcp-test-") as scratch:
        base = Path(scratch)
        fixtures = seed(base, archives)
        fake = base / "fixture-cli.js"
        fake.write_text(CLI, encoding="utf-8")
        env = {**os.environ, "AGENTLY_CLI_PATH": str(fake), "AGENTLY_WORKSPACE": "fixture",
               "FIXTURE_DIRECTORY": str(fixtures), "AGENT_MAIL_DATA": str(base / "state")}
        client = Client([str(executable), "serve"], env)
        try:
            client.rpc("initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                                      "clientInfo": {"name": "smoke", "version": "1"}})
            client.rpc("notifications/initialized", response=False)
            names = {tool["name"] for tool in client.rpc("tools/list")["tools"]}
            assert names == {"find_mail", "inspect_attachments", "read_extracted_file"}, names
            found = client.call("find_mail", {"subject": "报价", "sender": "orders@example.test"})
            assert found["messages"][0]["message_id"] == "msg_fixture", found
            inspected = client.call("inspect_attachments", {"message_id": "msg_fixture"})
            assert inspected["ok"], inspected
            items = {f["path"]: f for f in inspected["files"]}
            assert items["报价.zip!/内层.zip!/报价明细.csv"]["status"] == "readable", items
            assert items["越界.zip"]["status"] == "unsafe_archive", items
            assert items["坏包.zip"]["status"] == "corrupt", items
            assert items["超限.zip"]["status"] == "limit", items
            assert inspected["large_attachments"][0]["status"] == "download_link_only", inspected
            for file, expected in [("报价.txt", "4000"), ("报价.zip!/内层.zip!/报价明细.csv", "508.25"),
                                   ("报价说明.docx", "709"), ("明细.xlsx", "168"), ("delivery.pdf", "14 days")]:
                content = client.call("read_extracted_file", {"session_id": inspected["session_id"],
                                                             "file_id": items[file]["file_id"]})
                assert any(expected in x["text"] and x["location"] for x in content["excerpts"]), content
            for _, file in archives:
                if file.startswith("auto-"):
                    assert items[file]["status"] == "archive_opened", items
                if file.startswith("plain-"):
                    assert items[file]["status"] == "archive_opened", items
                if file == "错误密码.zip":
                    assert items[file]["status"] == "password_invalid", items
                    page = items[file]["unlock_url"]
                    assert urllib.parse.urlsplit(page).hostname == "127.0.0.1"
                    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
                    with opener.open(page, timeout=5) as reply:
                        assert b'type="password"' in reply.read()
                    payload = urllib.parse.urlencode({"password": "test"}).encode()
                    with opener.open(page, payload, timeout=5) as reply:
                        assert "密码已收到" in reply.read().decode()
                    retry = client.call("inspect_attachments", {"message_id": "msg_fixture",
                                       "unlock_id": items[file]["unlock_id"]})
                    assert any(x["path"] == file and x["status"] == "archive_opened" for x in retry["files"]), retry
                    reused = client.call("inspect_attachments", {"message_id": "msg_fixture",
                                        "unlock_id": items[file]["unlock_id"]})
                    assert reused["code"] == "unlock_expired", reused
            assert not list((base / "state").rglob("escaped.txt"))
            print("PASS: tools, mailbox fixture, nested Chinese CSV, GB18030, rejected traversal/corrupt/size, optional encrypted archives." )
        finally:
            client.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("executable", type=Path)
    parser.add_argument("--archive", nargs=2, action="append", metavar=("SOURCE", "FIXTURE_NAME"), default=[])
    options = parser.parse_args()
    run(options.executable.resolve(), options.archive)
