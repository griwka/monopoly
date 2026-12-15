"""M05-F sound fixtures for the existing unified-online Windows harness."""
import json
import time
import urllib.request


def run(harness, mode, evidence):
    base = f"http://127.0.0.1:{harness.port}/api/"

    def request(action, token=None, **data):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        message = urllib.request.Request(base + action, json.dumps(data).encode(), headers, method="POST")
        with urllib.request.urlopen(message, timeout=5) as response:
            return json.load(response)

    def register(name):
        token = request("register", name=name)["token"]
        return token, request("spaces", token)["user"]["id"]

    user, uid = register("T53 Listener")
    peer, peer_id = register("T53 Peer")
    requester, _ = register("T53 Requester")
    previous_request, _ = register("T53 Prior Request")
    request("bind_login", user, login="m05f-audio-fixture", password="fixture-pass-2026")
    sid = request("create", user, name="T53 Audio")["id"]
    invite = request("invite", user, sid=sid)["invite"]
    for token in (peer, requester, previous_request):
        request("join", token, invite=invite)
    room = next(item for item in request("state", user, sid=sid)["rooms"] if item["kind"] == "text")
    rid = room["id"]
    request("friend", user, peer=peer_id)
    request("friend", peer, peer=uid)
    request("friend", previous_request, peer=uid)
    request("send", peer, sid=sid, rid=rid, text="t53-history")
    request("direct_send", peer, peer=uid, text="t53-prior-dm")
    marker = harness.directory / "sound"
    trace = marker.with_suffix(".trace")

    def coordinate(stage, action):
        ready = marker.with_suffix(f".{stage}")
        finish = time.monotonic() + 22
        while not ready.exists():
            if automation.poll() is not None or time.monotonic() >= finish:
                raise RuntimeError(f"T53 automation did not reach {stage}")
            time.sleep(.06)
        action()
        marker.with_suffix(f".{stage}-ready").touch()

    step = "m05-playback" if mode == "playback" else "m05-media-failed"
    try:
        with harness.open(harness.scope("memory"), step, ready=marker, sound_trace=trace) as automation:
            if mode == "playback":
                coordinate("incoming", lambda: request("send", peer, sid=sid, rid=rid, text="t53-live-message"))
                coordinate("direct", lambda: request("direct_send", peer, peer=uid, text="t53-live-dm"))
                coordinate("friend", lambda: request("friend", requester, peer=uid))
                coordinate("quiet", lambda: request("account", user, name="T53 Listener", status="Не беспокоить"))
                coordinate("quiet-in", lambda: request("send", peer, sid=sid, rid=rid, text="t53-dnd-incoming"))
                coordinate("unquiet", lambda: request("account", user, name="T53 Listener", status="В сети"))
                coordinate("disconnect", harness.stop)
                coordinate("reconnect", harness.start)
    finally:
        if evidence is not None and trace.is_file():
            evidence.mkdir(parents=True, exist_ok=True)
            (evidence / f"sound-{mode}.trace").write_bytes(trace.read_bytes())

    records = [tuple(line.split("|")) for line in trace.read_text(encoding="utf-8").splitlines()]
    plays = [file for stage, file, volume, _ in records if stage == "Play" and volume == "0.20"]
    if mode == "playback":
        need = ["message-out", "reaction", "message-in", "dm", "friend-request", "message-out", "connection-lost", "reconnected"]
        assert plays == [f"{name}.wav" for name in need], plays
        assert not any(row[0] == "MediaFailed" for row in records)
    else:
        assert plays == ["reaction.wav", "message-out.wav"], plays
        assert any(row[:3] == ("MediaFailed", "reaction.wav", "0.20") for row in records)
        assert not any(row[:2] == ("MediaOpened", "reaction.wav") for row in records)
    assert records[-1][0] == "Disposed"
    print(f"PASS T53 {mode}: exact Play sequence and MediaPlayer disposal")
