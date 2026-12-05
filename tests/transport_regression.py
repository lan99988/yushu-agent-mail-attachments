"""Run the same offline JSON-Lines and CLI fixtures against two Windows apphosts."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import queue
import shutil
import statistics
import subprocess
import tempfile
import threading
import time


MARKER = b"fixture-should-not-appear-in-errors"
HIDDEN = getattr(subprocess, "CREATE_NO_WINDOW", 0)
CLI = r"""
const fs = require('node:fs');
const args = process.argv.slice(2);
const query = args[args.indexOf('--q') + 1];
const max = 4 * 1024 * 1024;
const marker = 'fixture-should-not-appear-in-errors';
const source = {message_id: 'msg_fixture', subject: '合成主题', from: {email: 'orders@example.test'}};
const result = {data: [source], pagination: {has_more: true, next_cursor: 'fixture-next'}};
const ok = JSON.stringify({ok: true, data: result});
const write = (value, fd = 1) => fs.writeFileSync(fd, value);
const fail = (code, output) => { write(output); process.exitCode = code; };
const padded = (length, char) => {
  const head = '{"padding":"', tail = '",' + ok.slice(1);
  return head + char.repeat(length - head.length - tail.length) + tail;
};
const large = (size) => JSON.stringify({ok: true, data: {
  ...result, data: Array.from({length: 50}, (_, i) =>
    ({...source, message_id: 'msg_' + i, snippet: 'ab 报价 '.repeat(size)})),
}});

if (args[0] === 'auth') {
  const proxy = process.env.NO_PROXY.split(',').filter(value => value.toLowerCase() === 'fixture.invalid');
  if (process.env.AGENTLY_WORKSPACE !== 'transport-fixture' || proxy.length !== 1) process.exit(42);
  write(JSON.stringify({logged_in: true, storage: 'fixture', token_status: 'valid'}));
} else if (args[1] === '+read') {
  write(JSON.stringify({ok: true, data: {...source,
    attachments: [{attachment_id: 'att_markdown', filename: 'fixture.md', size: 19}]}}));
} else if (args[1] === '+download') {
  const path = require('node:path').resolve('fixture.md');
  fs.writeFileSync(path, '# Fixture document\n');
  write(JSON.stringify({ok: true, data: {saved_to: path}}));
} else {
  switch (query) {
    case 'stderr': write(Buffer.from(marker.repeat(20_000)), 2); write(ok); break;
    case 'stdin': process.stdin.resume(); process.stdin.on('end', () => write(ok));
      setTimeout(() => process.exit(42), 4000).unref(); break;
    case 'bom': write(Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from(ok)])); break;
    case 'utf16': write(Buffer.concat([Buffer.from([0xff, 0xfe]), Buffer.from(ok, 'utf16le')])); break;
    case 'utf32': {
      const bytes = Buffer.alloc((ok.length + 1) * 4);
      bytes.writeUInt32BE(0xfeff);
      for (let i = 0; i < ok.length; i++) bytes.writeUInt32BE(ok.charCodeAt(i), (i + 1) * 4);
      write(bytes); break;
    }
    case 'at-limit': write(padded(max, 'a')); break;
    case 'unicode-limit': write(padded(max, '文')); break;
    case 'too-long': write(padded(max + 1, 'a')); break;
    case 'overflow-stall':
      write(padded(max + 1, 'a'));
      setTimeout(() => {}, 4000); break;
    case 'cancel': case 'exit-with-open-pipe': {
      const child = require('node:child_process').spawn(process.execPath,
        ['-e', 'setTimeout(() => {}, 4000)'], {stdio:['ignore', 1, 2], windowsHide:true});
      fs.writeFileSync(process.env.FIXTURE_CHILD, String(child.pid));
      if (query === 'exit-with-open-pipe') { child.unref(); break; }
      setTimeout(() => {}, 4500); break;
    }
    case 'auth-empty': fail(3, ''); break;
    case 'rate': fail(7, JSON.stringify({ok: false, error: {message: marker}})); break;
    case 'network': fail(4, JSON.stringify({ok: false, error: {message: marker}})); break;
    case 'cli-error': fail(42, JSON.stringify({ok: false, error: {message: marker}})); break;
    case 'malformed': write('{"padding":"' + marker); break;
    case 'scalar': write('[]'); break;
    case 'bad-ok': write('{"ok":"true","data":{}}'); break;
    case 'bad-data': write('{"ok":true,"data":null}'); break;
    case 'duplicate': write('{"ok":false, "ok":true,"data":{}}'); break;
    case 'bad-utf8': write(Buffer.concat([Buffer.from('{"padding":"'), Buffer.from([255]), Buffer.from('"}')])); break;
    case 'bad-utf16':
      write(Buffer.concat([Buffer.from([0xff, 0xfe]),
        Buffer.from('{"padding":"' + String.fromCharCode(0xd800) + '"}', 'utf16le')])); break;
    case 'bad-escaped-text':
      write('{"ok":true,"data":{"data":[{"message_id":"msg_fixture","subject":"' +
        String.fromCharCode(92) + 'ud800"}]}}'); break;
    case 'timeout': setTimeout(() => {}, 40_000); break;
    case 'small': write(large(32)); break;
    case 'large': write(large(6000)); break;
    default: write(ok);
  }
}
"""


def require(condition, label):
    if not condition:
        raise AssertionError(label)


class Client:
    def __init__(self, exe, env, mode="serve"):
        self.next_id = 0
        self.responses = queue.Queue()
        self.child = subprocess.Popen(
            [str(exe), mode], env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, creationflags=HIDDEN
        )
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()

    def read(self):
        for line in self.child.stdout:
            self.responses.put(line)
        self.responses.put(None)

    def send(self, method, params=None, request=True):
        data = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            data["params"] = params
        if request:
            self.next_id += 1
            data["id"] = self.next_id
        self.write(json.dumps(data).encode())
        return data.get("id")

    def write(self, line):
        self.child.stdin.write(line + b"\n")
        self.child.stdin.flush()

    def response(self, request_id, timeout=10, *, allow_marker=False):
        deadline = time.monotonic() + timeout
        while True:
            line = self.responses.get(timeout=max(0, deadline - time.monotonic()))
            require(line is not None, "MCP closed before its reply")
            require(allow_marker or MARKER not in line, "MCP exposed raw fixture input/output")
            reply = json.loads(line)
            require(reply.get("jsonrpc") == "2.0", "JSON-RPC response envelope")
            if reply.get("id") == request_id:
                return reply

    def rpc(self, method, params=None):
        return self.response(self.send(method, params))

    def initialize(self, version=None):
        reply = self.rpc("initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                                        "clientInfo": {"name": "agent-mail-relay", "version": "1.0.0"}})
        require(reply["result"]["protocolVersion"] == "2025-03-26", "relay protocol version")
        if version is not None:
            require(reply["result"]["serverInfo"]["version"] == version, "MCP implementation version")
        self.send("notifications/initialized", request=False)
        tools = self.rpc("tools/list", {})["result"]["tools"]
        require({tool["name"] for tool in tools} ==
                {"find_mail", "inspect_attachments", "read_extracted_file"}, "tool discovery")
        return hashlib.sha256(json.dumps(tools, sort_keys=True).encode()).hexdigest()[:12]

    def call(self, subject=None, name="find_mail", timeout=10, **arguments):
        if subject is not None:
            arguments["subject"] = subject
        request_id = self.send("tools/call", {"name": name, "arguments": arguments})
        response = self.response(request_id, timeout)["result"]
        block = response["content"][0]
        require(block["type"] == "text", "relay text content")
        result = json.loads(block["text"])
        require(isinstance(result, dict), "relay object in text content")
        require((response.get("isError") is True) == (result.get("ok") is False), "relay error flag")
        return result

    def close(self):
        self.child.stdin.close()
        try:
            self.child.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.child.kill()
            self.child.wait(timeout=5)
        self.reader.join(timeout=5)
        stderr = self.child.stderr.read()
        self.child.stdout.close()
        self.child.stderr.close()
        require(self.child.returncode == 0 and not stderr, "MCP exit or stderr")


def fixture_env(root):
    cli = root / "synthetic-cli.js"
    cli.write_text(CLI, encoding="utf-8")
    node = shutil.which("node")
    require(node is not None, "Node.js is required for the synthetic CLI")
    return {**os.environ, "AGENTLY_CLI_PATH": str(cli), "AGENTLY_NODE_PATH": node,
            "AGENTLY_WORKSPACE": "transport-fixture", "AGENT_MAIL_DATA": str(root / "state"),
            "NO_PROXY": "fixture.invalid,FIXTURE.INVALID",
            "FIXTURE_CHILD": str(root / "fixture-child.pid")}


def regression(exe, baseline, version):
    with tempfile.TemporaryDirectory(prefix="mail-transport-") as directory:
        env = fixture_env(Path(directory))
        doctor = subprocess.run([str(exe), "doctor"], env=env, capture_output=True,
                                timeout=10, creationflags=HIDDEN)
        require(doctor.returncode == 0 and not doctor.stderr, "offline doctor")
        require(json.loads(doctor.stdout) == {"ok": True, "workspace": "transport-fixture",
                "storage": "fixture", "token_status": "valid", "verified_connection": False},
                "offline doctor and proxy contract")
        client = Client(exe, env)
        failures = []

        def check(condition, label):
            if not condition:
                failures.append(label)

        def check_code(subject, expected):
            try:
                check(client.call(subject).get("code") == expected, subject)
            except (KeyError, json.JSONDecodeError):
                check(False, subject)
            require(client.call()["ok"], "recovery after CLI failure")

        try:
            schema = client.initialize(version)
            expected = client.call()
            require(expected["messages"][0]["message_id"] == "msg_fixture" and
                    expected["next_cursor"] == "fixture-next" and expected["has_more"],
                    "list and pagination contract")
            for subject in ("stderr", "bom", "utf16", "utf32", "at-limit", "unicode-limit"):
                require(client.call(subject) == expected, f"valid CLI response: {subject}")
            inspection = client.call(name="inspect_attachments", message_id="msg_fixture",
                                     attachment_ids=["att_markdown"])
            entry = next(file for file in inspection["files"] if file["path"] == "fixture.md")
            excerpt = client.call(name="read_extracted_file", session_id=inspection["session_id"],
                                  file_id=entry["file_id"])
            require(any("Fixture document" in part["text"] for part in excerpt["excerpts"]), "Markdown attachment")
            for subject, code in {"too-long": "response_limit", "rate": "rate_limit",
                                  "network": "mail_network", "cli-error": "mail_error",
                                  "malformed": "cli_response", "auth-empty": "auth_required",
                                  "scalar": "cli_response", "bad-ok": "cli_response",
                                  "bad-data": "cli_response", "duplicate": "cli_response",
                                  "bad-utf8": "cli_response", "bad-utf16": "cli_response",
                                  "bad-escaped-text": "cli_response"}.items():
                check_code(subject, code)
            start = time.perf_counter()
            check_code("overflow-stall", "response_limit")
            overflow_ms = (time.perf_counter() - start) * 1000
            check(overflow_ms < 2000, "early overflow")
            # EOF on child stdin must not consume or wait on the MCP client pipe.
            start = time.perf_counter()
            try:
                check(client.call("stdin", timeout=2) == expected, "isolated CLI stdin")
            except queue.Empty:
                check(False, "isolated CLI stdin")
                client.send("notifications/cancelled", {"requestId": client.next_id}, request=False)
                require(client.call() == expected, "recovery after blocked CLI stdin")
            stdin_ms = (time.perf_counter() - start) * 1000
            check(stdin_ms < 2000, "prompt CLI stdin EOF")

            cancellations = []
            for subject in ("cancel", "exit-with-open-pipe"):
                pid_file = Path(env["FIXTURE_CHILD"])
                pid_file.unlink(missing_ok=True)
                request_id = client.send("tools/call", {"name": "find_mail", "arguments": {"subject": subject}})
                deadline = time.monotonic() + 5
                while not pid_file.exists() and time.monotonic() < deadline:
                    time.sleep(0.01)
                require(pid_file.exists(), "cancellation fixture started")
                if subject == "exit-with-open-pipe":
                    time.sleep(0.25)
                start = time.perf_counter()
                client.send("notifications/cancelled", {"requestId": request_id}, request=False)
                require(client.call() == expected, "recovery after cancellation")
                cancellations.append((time.perf_counter() - start) * 1000)
                check(cancellations[-1] < 2000, f"prompt {subject}")

            for index, params in enumerate((
                '{"name":"find_mail","arguments":{"limit":"10"}}',
                '{"name":"find_mail","arguments":{"limit":1,"limit":2}}',
                '{"name":"find_mail","arguments":{"subject":"\\ud800"}}',
                '{"name":"inspect_attachments","arguments":{"message_id":null}}',
                '{"name":"find_mail","arguments":[]}',
                '{"name":"find_mail","name":"find_mail"}',
            ), 101):
                client.write(f'{{"jsonrpc":"2.0","id":{index},"method":"tools/call","params":{params}}}'.encode())
                response = client.response(index)
                check(response.get("error", {}).get("code") == -32602 or
                      response.get("result", {}).get("isError") is True, f"malformed params {index}")
                require(client.call() == expected, "recovery after malformed tool call")
            client.write(b'{"jsonrpc":"2.0","id":107,"method":"ping",}')
            require(client.response(107)["error"]["code"] == -32700, "malformed JSON frame and reply ID")
            marker = MARKER.decode()
            for method, params, code in ((marker, {}, -32601), ("tools/call", {"name": marker}, -32602)):
                reply = client.response(client.send(method, params), allow_marker=True)
                check(reply["error"]["code"] == code and marker not in json.dumps(reply),
                      f"redacted RPC error {code}")
            check(client.call(name="inspect_attachments", message_id="msg_fixture\n").get("code")
                  == "invalid_message_id", "mail ID trailing newline")
            require(client.call() == expected, "final valid tool call")
        finally:
            client.close()

        print(f"{'baseline' if baseline else 'candidate'}: schema={schema}, failures={len(failures)}, "
              f"overflow+recovery={overflow_ms:.0f} ms, stdin={stdin_ms:.0f} ms, "
              f"cancel+recovery={cancellations[0]:.0f}/{cancellations[1]:.0f} ms")
        if failures:
            print("regressions detected:", ", ".join(failures))
        require(baseline or not failures, "transport regression checks")


def benchmark(executables, count):
    for subject in ("small", "large"):
        samples = [[], []]
        with tempfile.TemporaryDirectory(prefix="mail-transport-bench-") as directory:
            env = fixture_env(Path(directory))
            clients = [Client(exe, env) for exe in executables]
            try:
                for client in clients:
                    client.initialize()
                    for _ in range(3):
                        require(len(client.call(subject)["messages"]) == 50, "benchmark warmup")
                for run in range(count):
                    for i in (run % 2, 1 - run % 2):
                        start = time.perf_counter()
                        result = clients[i].call(subject)
                        samples[i].append((time.perf_counter() - start) * 1000)
                        require(len(result["messages"]) == 50, "benchmark result")
            finally:
                for client in clients:
                    client.close()
        for label, values in zip(("baseline", "candidate"), samples):
            p95 = statistics.quantiles(values, n=20, method="inclusive")[18]
            print(f"{subject} {label}: n={count}, p50={statistics.median(values):.1f} ms, p95={p95:.1f} ms")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("candidate", type=Path, nargs="?")
    parser.add_argument("--candidate-version")
    parser.add_argument("--samples", type=int, default=20)
    options = parser.parse_args()
    regression(options.baseline.resolve(), baseline=True, version="0.1.0")
    if options.candidate:
        regression(options.candidate.resolve(), baseline=False, version=options.candidate_version)
        if options.samples >= 2:
            benchmark((options.baseline.resolve(), options.candidate.resolve()), options.samples)
