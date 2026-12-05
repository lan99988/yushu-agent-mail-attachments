"""Check a synthetic nested ZIP with separate manual passwords at both levels."""

from pathlib import Path
import argparse
from urllib.request import build_opener, ProxyHandler, Request
from urllib.parse import urlencode, urlsplit
from urllib.error import HTTPError

from pagination_regression import inspect, mailbox, page
from smoke import CLI


OUTER = "synthetic-outer-key-59"
INNER = "synthetic-inner-key-19"
FILENAME = OUTER + "-locked.zip"
FIXTURE = Path(__file__).with_name("fixtures") / "nested-passwords.zip"


def lock(result, suffix, status):
    assert result["ok"], result
    item = next(entry for entry in result["files"] if entry["path"].endswith(suffix))
    assert item["status"] == status, item
    assert urlsplit(item["unlock_url"]).hostname == "127.0.0.1", item
    return item["unlock_id"], item["unlock_url"]


def submit(opener, url, password, **headers):
    request = Request(url, urlencode({"password": password}).encode(), headers=headers)
    with opener.open(request, timeout=5) as answer:
        assert "密码已收到" in answer.read().decode()


def check(executable):
    opener = build_opener(ProxyHandler({}))
    cli = CLI.replace("  const saved_to = path.resolve(name);", """
  const failure = path.join(fixtures, 'fail-next-download');
  if(fs.existsSync(failure)) { fs.unlinkSync(failure); process.exit(4); }
  const saved_to = path.resolve(name);""")
    with mailbox(executable, {FILENAME: FIXTURE.read_bytes()}, cli=cli) as (client, base):
        first, url = lock(inspect(client), FILENAME, "password_required")
        assert inspect(client, unlock_id=first)["code"] == "password_pending"
        wrong_message = client.call("inspect_attachments", {"message_id": "msg_other", "unlock_id": first})
        assert wrong_message["code"] == "unlock_expired"
        try:
            submit(opener, url, OUTER, Origin="https://example.test")
        except HTTPError as error:
            assert error.code == 403
            error.close()
        else:
            raise AssertionError("cross-origin submit unexpectedly accepted")
        submit(opener, url, OUTER)
        (base / "fixtures" / "fail-next-download").touch()
        failure = inspect(client, unlock_id=first)
        assert failure["files"][0]["status"] == "mail_network", failure
        second_report = inspect(client, unlock_id=first)
        assert OUTER not in str(second_report), second_report
        second, url = lock(second_report, "inner.zip", "password_required")
        assert inspect(client, unlock_id=first)["code"] == "unlock_expired"
        submit(opener, url, "fixture-wrong-password")
        retry, url = lock(inspect(client, unlock_id=second), "inner.zip", "password_invalid")
        submit(opener, url, INNER)
        opened = inspect(client, unlock_id=retry)
        assert OUTER not in str(opened) and INNER not in str(opened), opened
        entry = next(item for item in opened["files"] if item["path"].endswith("item.csv"))
        assert entry["status"] == "readable", entry
        content = page(client, opened["session_id"], entry["file_id"], 1)
        assert content["excerpts"] == [{"location": "line:2", "text": "纸张\t162.50"}], content
        for saved in (base / "state").rglob("*"):
            if saved.is_file():
                content = saved.read_bytes()
                assert OUTER.encode() not in content and INNER.encode() not in content, saved
    print("PASS: nested manual passwords, temporary download recovery, wrong-password recovery, expiry, origin, and no persistent passwords.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    check(parser.parse_args().executable)
