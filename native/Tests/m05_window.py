"""M05 scenario orchestration. Uses the isolated M04 WinUI fixture, never the default endpoint."""
from contextlib import closing
import json
import secrets
import sqlite3
import time
import urllib.request


def run(harness, evidence=None, audit=False):
    base = f"http://127.0.0.1:{harness.port}/api/"

    def request(action, token=None, **data):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        message = urllib.request.Request(base + action, json.dumps(data).encode(), headers, method="POST")
        with urllib.request.urlopen(message, timeout=5) as response:
            return json.load(response)

    def wait(path):
        end = time.monotonic() + 40
        while not path.is_file():
            if driver.poll() is not None:
                raise RuntimeError(f"M05 automation exited while waiting for {path.suffix}")
            if time.monotonic() >= end:
                raise TimeoutError("M05 fixture did not reach " + path.suffix)
            time.sleep(.075)

    def step(marker, request_name, response_name, work):
        wait(marker.with_suffix(request_name))
        work()
        marker.with_suffix(response_name).touch()

    owner_marker = harness.directory / "owner"
    invite = None
    with harness.open(harness.scope("memory"), "m05-owner", ready=owner_marker, screenshot=True) as driver:
        wait(owner_marker.with_suffix(".opened"))
        with closing(sqlite3.connect(harness.db)) as database:
            user, owner_token, sid, invite = database.execute("""
                select u.id, u.token, s.id, s.invite from users u
                join spaces s on s.owner=u.id where s.name='M05 UI Camp'
            """).fetchone()
        peer_token = request("register", name="M05 UI Peer")["token"]
        peer = request("spaces", peer_token)["user"]["id"]
        request("join", peer_token, invite=invite)
        request("friend", peer_token, peer=user)
        twin_token = request("register", name="M05 UI Peer")["token"]
        request("join", twin_token, invite=invite)
        with closing(sqlite3.connect(harness.db)) as database, database:
            for name in ("M05 Empty", "M05 Voice Only"):
                fixture_sid = database.execute("insert into spaces(name,owner,invite) values(?,?,?)",
                                               (name, user, secrets.token_urlsafe(16))).lastrowid
                database.execute("insert into members(uid,sid) values(?,?)", (user, fixture_sid))
                if name == "M05 Voice Only":
                    database.execute("insert into rooms(sid,name,kind) values(?,?,?)",
                                     (fixture_sid, "M05 Fixture Voice", "voice"))
        owner_marker.with_suffix(".peer").touch()

        def indicators():
            room = next(item for item in request("state", peer_token, sid=sid)["rooms"] if item["kind"] == "text")
            request("send", peer_token, sid=sid, rid=room["id"], text=":stickers/unknown:")
            with closing(sqlite3.connect(harness.db)) as database, database:
                mid = database.execute("insert into messages(rid,uid,body,stamp) values(?,?,?,?)", (
                    room["id"], peer, "Attached", int(time.time()))).lastrowid
                database.execute("insert into attachments values(?,?,?,?)", (mid, "fixture.txt", 3, b"abc"))
            request("typing", peer_token, sid=sid, rid=room["id"])

        step(owner_marker, ".indicators", ".indicator-ready", indicators)

        def direct():
            contacts = request("contacts", owner_token)["people"]
            matching = [person for person in contacts if person["name"] == "M05 UI Peer"]
            assert len(matching) == 2 and next(person for person in matching if person["status"] == "friend")["id"] == peer
            request("direct_send", peer_token, peer=user, text="M05 direct fixture")

        step(owner_marker, ".accepted", ".direct", direct)
        if audit:
            step(owner_marker, ".audit-invite", ".audit-invite-ready", lambda: request("friend", peer_token, peer=user))

        def history():
            request("room", owner_token, sid=sid, name="M05 Archive", kind="text")
            room = next(item for item in request("state", owner_token, sid=sid)["rooms"] if item["name"] == "M05 Archive")
            for index in range(102):
                request("send", owner_token, sid=sid, rid=room["id"],
                        text="m05-ancient-target" if index == 0 else f"filler {index}")

        def verify_and_seed():
            with closing(sqlite3.connect(harness.db)) as database:
                bodies = [row[0] for row in database.execute("select body from messages")]
            assert bodies.count("late-room-A") == 1
            assert bodies.count("draft-room-B") == 1
            assert bodies.count(":emoji/happy:") == 1 and bodies.count(":stickers/gg:") == 1
            with closing(sqlite3.connect(harness.db)) as database:
                assert database.execute("select count(*) from friends where sender=? and recipient=? and accepted=1",
                                        (peer, user)).fetchone()[0] == 0
            print("PASS UI target channels, unknown send did not replay, real emoji/sticker persisted")
            history()

        step(owner_marker, ".seed", ".seeded", verify_and_seed)
        step(owner_marker, ".disconnect", ".offline", harness.stop)
        step(owner_marker, ".lost", ".online", harness.start)
    def route_log():
        return (harness.directory / "routes.log").read_text(encoding="ascii").splitlines()

    calls = route_log()
    assert calls.count("rotate_invite") == 1
    with closing(sqlite3.connect(harness.db)) as database:
        rotated = database.execute("select invite from spaces where id=?", (sid,)).fetchone()[0]
        assert database.execute("select count(*) from messages where body='close-during-send'").fetchone()[0] == 1
    assert rotated != invite
    member_marker = harness.directory / "member"
    member_marker.with_suffix(".code").write_text(rotated, encoding="utf-8")
    try:
        with harness.open(harness.scope("memory"), "m05-member", ready=member_marker, screenshot=True):
            pass
    finally:
        member_marker.with_suffix(".code").unlink(missing_ok=True)
    with harness.open(harness.scope("memory"), "m05-sounds", screenshot=True):
        pass
    calls = route_log()
    assert not set(calls).intersection({"voice", "upload", "download", "direct_upload", "direct_download",
                                       "call", "subscribe", "signal", "dial", "answer", "hangup"})
    if audit:
        assert {"rename_space", "rename_room", "delete_message", "direct_send", "direct_react",
                "friend", "unfriend", "search", "around", "invite", "rotate_invite"}.issubset(calls)
        print("PASS audited owner and member routes, no deferred HTTP operations")
    if evidence is not None:
        evidence.mkdir(parents=True, exist_ok=True)
        (evidence / "button-routes.log").write_bytes((harness.directory / "routes.log").read_bytes())
