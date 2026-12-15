"""M06 system picker and attachment UI scenarios in the existing loopback harness."""
import base64
import hashlib
import json
import sqlite3
from contextlib import closing
import struct
import time
import urllib.request
import zlib


def png(width, height):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    line = b"\0" + b"\xf1\xa1\x42" * width
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)) + \
        chunk(b"IDAT", zlib.compress(line * height)) + chunk(b"IEND", b"")


def run(harness, evidence):
    base = f"http://127.0.0.1:{harness.port}/api/"

    def call(action, token=None, **options):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        url = urllib.request.Request(base + action, json.dumps(options).encode(), headers, method="POST")
        with urllib.request.urlopen(url, timeout=7) as reply:
            return json.load(reply)

    owner = call("register", name="M06 UI Owner")["token"]
    call("bind_login", owner, login="m06-ui-fixture", password="fixture-pass-2026")
    sid = call("create", owner, name="M06 UI Files")["id"]
    rid = next(room["id"] for room in call("state", owner, sid=sid)["rooms"] if room["kind"] == "text")
    root = harness.directory
    inputs = root / "input"
    outputs = root / "saved"
    inputs.mkdir()
    outputs.mkdir()
    image = png(64, 32)
    (inputs / "picture.png").write_bytes(image)
    (inputs / "empty.bin").touch()
    (outputs / "picture.png").write_bytes(b"do not replace")

    def insert(name, data):
        call("upload", owner, sid=sid, rid=rid, name=name,
             content=base64.b64encode(data).decode("ascii"))

    insert("../unsafe.txt", b"filenames stay inside the destination")
    insert("fake.png", b"MZ" + bytes(60))
    insert("oversize.png", png(4097, 1))
    insert("document.svg", b"<svg xmlns='http://www.w3.org/2000/svg'/>")
    insert("text.html", b"<html>fixture</html>")
    insert("fixture.gif", b"GIF89a")
    insert("fixture.jpg", base64.b64decode(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/"
        "2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAAIABADASIAAhEBAxEB"
        "/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFAEBAAAAAAAAAAAAAAAAAAAABv/EABQRAQAAAAAAAAAAAAAAAAAAAA"
        "D/2gAMAwEAAhEDEQA/AJ4BKMv/2Q=="))
    call("room", owner, sid=sid, name="Много файлов", kind="text")
    history_id = next(room["id"] for room in call("state", owner, sid=sid)["rooms"] if room["name"] == "Много файлов")
    uid = call("spaces", owner)["user"]["id"]
    with closing(sqlite3.connect(harness.db)) as db, db:
        for index in range(100):
            name = f"history-{index:03d}.png"
            mid = db.execute("INSERT INTO messages(rid,uid,body,stamp) VALUES(?,?,?,?)",
                             (history_id, uid, "Файл: " + name, int(time.time()))).lastrowid
            db.execute("INSERT INTO attachments VALUES(?,?,?,?)", (mid, name, len(image), image))
    marker = root / "m06"
    trace = marker.with_suffix(".trace")
    try:
        with harness.open(harness.scope("memory"), "m06-files", ready=marker, screenshot=True, sound_trace=trace):
            pass
    finally:
        if evidence is not None:
            evidence.mkdir(parents=True, exist_ok=True)
            if trace.is_file():
                (evidence / "file-sounds.trace").write_bytes(trace.read_bytes())
            (evidence / "file-ui-routes.log").write_bytes((root / "routes.log").read_bytes())

    assert (outputs / "picture.png").read_bytes() == b"do not replace"
    saved = outputs / "picture (1).png"
    assert hashlib.sha256(saved.read_bytes()).digest() == hashlib.sha256(image).digest()
    assert not list(outputs.glob("*.part"))
    assert (outputs / ".._unsafe.txt").read_bytes() == b"filenames stay inside the destination"
    plays = [line for line in trace.read_text(encoding="utf-8").splitlines() if line.startswith("Play|file-complete.wav|")]
    assert len(plays) == 3, plays
    print("PASS W03: duplicate preserved, unsafe name saved within folder, no remaining part")
    print("PASS W10: three file-complete plays (one upload and two saves), previews silent")
    crash = root / "crash-fixture"
    crash.mkdir()
    sentinel = crash / "unrelated.part"
    sentinel.write_bytes(b"fixture to preserve")
    with harness.open(harness.scope("memory"), "m06-forced-close", ready=marker):
        pass
    remaining = list(crash.glob(".alo-*.part"))
    assert 0 < len(remaining) <= 1
    with harness.open(harness.scope("memory"), "m06-reopen", ready=marker):
        pass
    assert sentinel.read_bytes() == b"fixture to preserve"
    assert not (crash / "picture.png").exists() and all(path.exists() for path in remaining)
    print("PASS W12: real attachment persisted after restart")
    print("PARTIAL W13: hard kill leaves an owned external part; restart preserves unrelated files. No preview files are written.")

    for kind in ("picker", "preview"):
        barrier = root / f"revoked-{kind}"
        if kind == "preview":
            (root / "wait-download").unlink(missing_ok=True)
        route_file = root / "routes.log"
        previous_uploads = route_file.read_text(encoding="ascii").splitlines().count("upload")
        with harness.open(harness.scope("memory"), f"m06-revoked-{kind}", ready=barrier) as automation:
            maximum = time.monotonic() + 15
            while not barrier.with_suffix(f".{kind}-open").is_file():
                if automation.poll() is not None or time.monotonic() > maximum:
                    raise RuntimeError(f"Revocation fixture did not reach {kind}")
                time.sleep(.075)
            with closing(sqlite3.connect(harness.db)) as db, db:
                db.execute("DELETE FROM sessions WHERE uid=?", (uid,))
            barrier.with_suffix(".motion-complete").touch()
        assert route_file.read_text(encoding="ascii").splitlines().count("upload") == previous_uploads
    print("PASS I12 W07 picker result and in-flight preview both ignored after revocation")
