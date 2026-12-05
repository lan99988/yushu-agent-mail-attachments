"""Check cursor semantics and compare packaged executables on a synthetic mailbox."""

import argparse
from contextlib import contextmanager, ExitStack
import json
import math
import os
from pathlib import Path
import statistics
import tempfile
import time

from smoke import CLI, Client


ROW_COUNT = 2120
LAST_CURSOR = 2040
LABEL = "江苏某供应商采购报价" * 11 + "😀"


@contextmanager
def mailbox(executable, fixture_files, body="", cli=CLI):
    with tempfile.TemporaryDirectory(prefix="agent-mail-regression-") as scratch:
        base = Path(scratch)
        fixtures = base / "fixtures"
        fixtures.mkdir()
        for name, data in fixture_files.items():
            (fixtures / name).write_bytes(data)
        manifest = {"msg_fixture": {"body": body, "files": list(fixture_files)}}
        (fixtures / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        fake = base / "fixture-cli.js"
        fake.write_text(cli, encoding="utf-8")
        env = {**os.environ, "AGENTLY_CLI_PATH": str(fake), "AGENTLY_WORKSPACE": "fixture",
               "FIXTURE_DIRECTORY": str(fixtures), "AGENT_MAIL_DATA": str(base / "state")}
        client = Client([str(executable.resolve(strict=True)), "serve"], env)
        try:
            client.rpc("initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                                     "clientInfo": {"name": "regression", "version": "1"}})
            client.rpc("notifications/initialized", response=False)
            yield client, base
        finally:
            client.close()


def quote_table():
    return ("\n".join(f"{index:04d},{LABEL}" for index in range(1, ROW_COUNT + 1)) + "\n").encode()


def inspect(client, **arguments):
    return client.call("inspect_attachments", {"message_id": "msg_fixture", **arguments})


def readable(client):
    result = inspect(client)
    assert result["ok"], result
    file = next(item for item in result["files"] if item["status"] == "readable")
    return result["session_id"], file


def page(client, session, file_id, start):
    result = client.call("read_extracted_file", {"session_id": session, "file_id": file_id, "cursor": start})
    assert result["ok"], result
    return result


def check(executable):
    with mailbox(executable, {"quotes.csv": quote_table()}) as (client, _):
        session, file = readable(client)
        cursor, seen = 0, 0
        while cursor is not None:
            result = page(client, session, file["file_id"], cursor)
            for entry in result["excerpts"]:
                seen += 1
                assert entry == {"location": f"line:{seen}", "text": f"{seen:04d}\t{LABEL}"}, entry
            cursor = result["next_cursor"]
            assert cursor is None or cursor == seen, result
        tail = page(client, session, file["file_id"], LAST_CURSOR)
        assert tail["excerpts"][0]["location"] == f"line:{LAST_CURSOR + 1}", tail
        end = page(client, session, file["file_id"], 100_000)
        assert end["excerpts"] == [] and end["next_cursor"] is None, end
        assert seen == 2048 and file["truncated"] and tail["truncated"], (seen, file, tail["truncated"])
        foreign = client.call("read_extracted_file", {"session_id": session, "file_id": "0" * 32})
        assert foreign["code"] == "file_not_found", foreign
    print("PASS: 2048 exact UTF-8 excerpts; arbitrary ordinal, page boundaries, tail, truncation and isolation.")


def sample(operation):
    start = time.perf_counter_ns()
    value = operation()
    return (time.perf_counter_ns() - start) / 1e6, value


def summarize(samples):
    return {"n": len(samples), "p50_ms": round(statistics.median(samples), 3),
            "p95_ms": round(sorted(samples)[math.ceil(0.95 * len(samples)) - 1], 3)}


def benchmark(executables, count):
    names = ("first_page", "late_page")
    results = {label: {name: [] for name in (*names, "inspect")} for label in executables}
    for trial in range(3):
        with ExitStack() as stack:
            clients = {label: stack.enter_context(mailbox(executable, {"quotes.csv": quote_table()}))[0]
                       for label, executable in executables.items()}
            workloads = {}
            for repetition in range(8):  # Stay within each process's eight-session budget.
                labels = clients if (trial + repetition) % 2 == 0 else reversed(clients)
                for label in labels:
                    client = clients[label]
                    elapsed, (session, file) = sample(lambda: readable(client))
                    results[label]["inspect"].append(elapsed)
                    workloads[label] = (client, session, file["file_id"])
            if trial < 2:
                continue
            fingerprints = {}
            for index in range(count + 12):
                for label in (workloads if index % 2 == 0 else reversed(workloads)):
                    client, session, file_id = workloads[label]
                    for name, cursor in zip(names, (0, LAST_CURSOR)):
                        elapsed, result = sample(lambda: page(client, session, file_id, cursor))
                        comparable = (result["excerpts"], result["next_cursor"])
                        assert fingerprints.setdefault(name, comparable) == comparable, (label, name)
                        if index >= 12:
                            results[label][name].append(elapsed)
    print(json.dumps({label: {name: summarize(samples) for name, samples in metrics.items()}
                      for label, metrics in results.items()}, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--compare", type=Path, help="pass a revised executable to benchmark baseline and revised")
    parser.add_argument("--sample-baseline", action="store_true", help="measure the first executable alone")
    parser.add_argument("--samples", type=int, default=100)
    arguments = parser.parse_args()
    if arguments.sample_baseline or arguments.compare:
        binaries = {"baseline": arguments.executable}
        if arguments.compare:
            binaries["revised"] = arguments.compare
        benchmark(binaries, arguments.samples)
    else:
        check(arguments.executable)
