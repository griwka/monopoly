"""M04 WinUI acceptance on loopback. The Windows locker test uses only generated fixture scopes."""
import argparse
from contextlib import closing, contextmanager
import hashlib
import os
from pathlib import Path
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import uuid

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("exe", type=Path)
parser.add_argument("--screenshots", type=Path)
parser.add_argument("--vault-only", action="store_true")
parser.add_argument("--register-account", action="store_true")
parser.add_argument("--m05", action="store_true")
parser.add_argument("--m06", action="store_true")
parser.add_argument("--m07", action="store_true")
parser.add_argument("--m08", action="store_true")
parser.add_argument("--m09", action="store_true")
parser.add_argument("--m10", action="store_true")
parser.add_argument("--m10-devices", action="store_true")
parser.add_argument("--sounds-only", action="store_true")
parser.add_argument("--sound-events", choices=("playback", "media-failed"))
parser.add_argument("--audit-buttons", action="store_true")
parser.add_argument("--evidence", type=Path)
args = parser.parse_args()
exe = args.exe.resolve(strict=True)
root = Path(__file__).resolve().parents[2]
driver = Path(__file__).with_name("drive_m04_window.ps1")
driver_command = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(driver)]
working_settings = Path(os.environ["LOCALAPPDATA"]) / "Alo" / "demo-settings.json"
temp = Path(tempfile.gettempdir())
if args.screenshots:
    args.screenshots = args.screenshots.resolve()
    args.screenshots.mkdir(parents=True, exist_ok=True)


def fingerprint(path):
    if not path.is_file():
        return None
    with path.open("rb") as stream:
        return os.fstat(stream.fileno()).st_mtime_ns, hashlib.sha256(stream.read()).digest()


def wait_file(path, timeout=16):
    deadline = time.monotonic() + timeout
    while not path.exists():
        if time.monotonic() >= deadline:
            raise TimeoutError("UI Automation did not reach its expected synchronization point")
        time.sleep(.08)


class Harness:
    def __init__(self, directory):
        self.directory = directory
        self.db = directory / "fixture.sqlite"
        self.server = None
        self.scopes = {}
        self.log_index = 0
        with socket.socket() as reserve:
            reserve.bind(("127.0.0.1", 0))
            self.port = reserve.getsockname()[1]
        self.env = dict(os.environ, SQUAD_HOST="127.0.0.1", SQUAD_PORT=str(self.port),
                        SQUAD_DB=str(self.db), SQUAD_ICE="[]")

    def scope(self, mode):
        scope = uuid.uuid4().hex
        self.scopes[scope] = mode
        return scope

    def start(self):
        entry = Path(__file__).with_name("m05_test_server.py") if args.m05 or args.m06 or args.sound_events else root / "server.py"
        self.server = subprocess.Popen([sys.executable, "-B", str(entry)], env=self.env,
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                       creationflags=subprocess.CREATE_NO_WINDOW)
        for _ in range(60):
            try:
                with socket.create_connection(("127.0.0.1", self.port), timeout=.4):
                    return
            except OSError:
                time.sleep(.1)
        raise TimeoutError("Fixture server did not start")

    def stop(self):
        if self.server is not None:
            self.server.terminate()
            self.server.wait(timeout=10)
            self.server = None

    @contextmanager
    def open(self, scope, step, ready=None, invalid=False, screenshot=False, sound_trace=None):
        self.log_index += 1
        log = self.directory / f"launch-{self.log_index}.log"
        env = dict(self.env, ALO_SMOKE_PORT="invalid" if invalid else str(self.port),
                   ALO_M04_SCOPE=scope, ALO_M04_VAULT=self.scopes[scope], ALO_STARTUP_LOG=str(log),
                   ALO_M05_MUTE_TEST_SOUNDS="1")
        if sound_trace is not None:
            env["ALO_M05_MUTE_TEST_SOUNDS"] = "0"
            env["ALO_M05_SOUND_TRACE"] = str(sound_trace)
        if args.m07 or args.m08 or args.m09 or args.m10 or args.m10_devices:
            env["ALO_M07_TEST_NO_DEVICES"] = "1"
        if args.m10:
            env["ALO_M10_TEST_SILENT"] = "1"
        flag = "--unified-online"
        if step == "demo-reference":
            flag = "--demo"
            env["ALO_SMOKE_SETTINGS_DIR"] = str(self.directory / "demo-settings")
        launch = exe
        if step == "m09-viewer" and (legacy := os.environ.get("ALO_M09P_LEGACY_EXE")):
            launch = Path(legacy).resolve(strict=True)
        app = subprocess.Popen([str(launch), flag], cwd=launch.parent, env=env)
        if step == "m09-publisher" and os.environ.get("ALO_M09P_UI_RATE") and ready is not None:
            ready.with_suffix(".publisher-pid").write_text(str(app.pid), encoding="ascii")
        command = [*driver_command, "-ClientPid", str(app.pid), "-Step", step, "-Scope", scope]
        if ready is not None:
            command.extend(["-ReadyFile", str(ready)])
        if screenshot and args.screenshots:
            command.extend(["-Screenshots", str(args.screenshots)])
        if args.audit_buttons:
            command.append("-AuditButtons")
        output_path = log.with_suffix(".automation")
        with output_path.open("wb") as stream:
            automation = subprocess.Popen(command, stdout=stream, stderr=subprocess.STDOUT,
                                          creationflags=subprocess.CREATE_NO_WINDOW)

        def show_output():
            print(output_path.read_bytes().decode("oem", errors="replace")
                  .replace("fixture-pass-2026", "<test-password>").strip())

        try:
            yield automation
            automation.wait(timeout=50)
            show_output()
            if automation.returncode:
                raise RuntimeError(f"M04 UI Automation step {step}, exit {automation.returncode}")
            result = app.wait(timeout=10)
            expected = 2 if step == "reject" else 0
            if step == "m06-forced-close":
                assert result != 0
                assert "Window activated" in log.read_text(encoding="utf-8")
                return
            if result != expected:
                raise RuntimeError(f"M04 startup result 0x{result & 0xFFFFFFFF:08X}; expected {expected}")
            trace = log.read_text(encoding="utf-8")
            assert "Window activated" in trace and "Window closed" in trace
            assert "XAML dispatcher:" not in trace
            assert ("M04 configuration rejected" in trace) == (step == "reject")
            if args.m09 and os.environ.get("ALO_M09P_TRACE") == "1":
                print("\n".join(line for line in trace.splitlines() if "M09P " in line))
        except Exception:
            show_output()
            if log.is_file():
                print(log.read_text(encoding="utf-8"), file=sys.stderr)
            raise
        finally:
            for process in [automation, app]:
                if process.poll() is None:
                    process.terminate()
                    process.wait(timeout=10)

    def users(self):
        with closing(sqlite3.connect(self.db)) as connection:
            return connection.execute("select id, name from users order by id").fetchall()

    def cleanup(self):
        self.stop()
        for scope, mode in self.scopes.items():
            owned_directory = temp / "Alo-M04" / scope
            if mode == "windows-test":
                result = subprocess.run([*driver_command, "-Step", "cleanup", "-Scope", scope],
                                        capture_output=True, timeout=15, creationflags=subprocess.CREATE_NO_WINDOW)
                if result.returncode:
                    raise RuntimeError("Scoped fixture locker cleanup failed: " +
                                       result.stderr.decode("oem", errors="replace").strip())
            if owned_directory.is_dir():
                assert owned_directory.resolve().parent == (temp / "Alo-M04").resolve()
                shutil.rmtree(owned_directory)


before = fingerprint(working_settings)
with tempfile.TemporaryDirectory(prefix="alo-m04-ui-") as directory:
    h = Harness(Path(directory))
    try:
        h.start()
        if args.m07 or args.m08 or args.m09 or args.m10 or args.m10_devices:
            import json
            import urllib.request

            def call(action, token=None, **data):
                headers = {"Content-Type": "application/json"}
                if token:
                    headers["Authorization"] = "Bearer " + token
                request = urllib.request.Request(f"http://127.0.0.1:{h.port}/api/{action}",
                                                 json.dumps(data).encode(), headers, method="POST")
                with urllib.request.urlopen(request, timeout=7) as reply:
                    return json.load(reply)

            if args.m10 or args.m10_devices:
                owner = call("register", name="Алиса M10")["token"]
                peer = call("register", name="Максим M10")["token"]
                call("bind_login", owner, login="m10-ui-owner", password="fixture-pass-2026")
                sid = call("create", owner, name="Студия Alo")["id"]
                call("join", peer, invite=call("invite", owner, sid=sid)["invite"])
                if args.m10_devices:
                    with h.open(h.scope("memory"), "m10-devices"):
                        pass
                    sys.exit(0)
                aid = call("spaces", owner)["user"]["id"]
                bid = call("spaces", peer)["user"]["id"]
                call("friend", owner, peer=bid)
                call("friend", peer, peer=aid)
                fixtures = Path(temp, "Alo-M04")
                scope = h.scope("memory")
                marker = h.directory / "m10"
                trace = marker.with_suffix(".trace")
                manifest = json.loads((exe.parent / "Assets/Sounds/manifest.json").read_text(encoding="utf-8-sig"))
                marker.with_suffix(".manifest").write_text(json.dumps(manifest), encoding="utf-8")
                with h.open(scope, "m10-setup", ready=marker, screenshot=True, sound_trace=trace):
                    wait_file(marker.with_suffix(".dnd-ready"), timeout=42)
                    call("dial", peer, peer=aid)
                    wait_file(marker.with_suffix(".ring-shown"))
                    call("hangup", peer, key=call("ring", peer)["key"])
                    marker.with_suffix(".ring-ended").touch()
                saved = json.loads((fixtures / scope / "settings.json").read_text(encoding="utf-8-sig"))
                assert saved["Resolution"] == "1440p" and saved["Fps"] == 60 and saved["Bitrate"] == 32
                assert saved["DoNotDisturb"] and saved["EventVolume"] == 37 and saved["AccentHex"] == "#F6A0AC"
                assert saved["Sounds"]["incoming-call"] is False
                with h.open(scope, "m10-reopen", ready=marker, screenshot=True):
                    pass
                profile = call("spaces", owner)["user"]
                assert profile["name"] == "Алиса Alo" and profile["bio"] == "Тест профиля Alo"
                assert profile["status"] == "Не беспокоить" and int(profile["private"]) == 1
                assert profile["avatar"] == "artist" and profile["frame"] == "halo"
                decor = json.loads((fixtures / scope / "settings.json").read_text(encoding="utf-8-sig"))["OnlineDecor"]
                assert len(decor) == 1 and next(iter(decor.values()))["Banner"] == "ember-orbit"
                assert next(iter(decor.values()))["Effect"] == "orbit"
                members = call("members", peer, sid=sid)["people"]
                assert any(p["id"] == aid and p["bio"] == "Тест профиля Alo" for p in members)
                outsider = call("register", name="Незнакомый M10")["token"]
                call("join", outsider, invite=call("invite", owner, sid=sid)["invite"])
                public_profile = next(p for p in call("members", outsider, sid=sid)["people"] if p["id"] == aid)
                assert public_profile["bio"] == "" and public_profile["status"] is None
                play_trace = trace.read_text(encoding="utf-8-sig")
                for sound in manifest["sounds"]:
                    assert f"Play|{sound['id']}.wav|0.20|" in play_trace
                    assert f"MediaOpened|{sound['id']}.wav|0.20|" in play_trace
                assert "MediaFailed|" not in play_trace
                if args.evidence:
                    args.evidence.mkdir(parents=True, exist_ok=True)
                    (args.evidence / "media-player.trace").write_text(play_trace, encoding="utf-8")
                print("PASS M10 all 28 real MediaPlayer opens at 20%, profile/privacy, scoped local decor and persisted settings")
                sys.exit(0)

            if args.m09:
                import base64

                owner = call("register", name="Алиса M09")["token"]
                peer = call("register", name="Максим M09")["token"]
                call("bind_login", owner, login="m09-ui-owner", password="fixture-pass-2026")
                call("bind_login", peer, login="m09-ui-peer", password="fixture-pass-2026")
                sid = call("create", owner, name="Студия Alo")["id"]
                call("join", peer, invite=call("invite", owner, sid=sid)["invite"])
                fixture_form = r"""
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
$form = New-Object Windows.Forms.Form
$form.Text = 'Alo M09 Capture Source'
$form.Size = [Drawing.Size]::new(700, 420)
$form.StartPosition = 'Manual'
$screen = [Windows.Forms.Screen]::AllScreens | Where-Object { !$_.Primary } | Select-Object -First 1
if ($screen) { $form.Location = [Drawing.Point]::new($screen.WorkingArea.X + 32, $screen.WorkingArea.Y + 32) }
if ($env:ALO_M09P_UI_RATE) {
    $form.FormBorderStyle = 'None'
    $form.ClientSize = [Drawing.Size]::new(2560, 1440)
}
$form.BackColor = [Drawing.Color]::FromArgb(34, 34, 44)
$label = New-Object Windows.Forms.Label
$label.Dock = 'Fill'
$label.TextAlign = 'MiddleCenter'
$label.ForeColor = [Drawing.Color]::FromArgb(255, 195, 141)
$label.Font = [Drawing.Font]::new('Segoe UI', 38)
$form.Controls.Add($label)
$timer = New-Object Windows.Forms.Timer
$timer.Interval = if ($env:ALO_M09P_UI_RATE) { 12 } else { 80 }
$timer.Add_Tick({ $label.Text = 'Alo M09 / ' + [DateTime]::Now.ToString('HH:mm:ss.fff') })
$timer.Start()
[void]$form.ShowDialog()
"""
                encoded = base64.b64encode(fixture_form.encode("utf-16-le")).decode("ascii")
                fixture = subprocess.Popen(["powershell.exe", "-NoProfile", "-EncodedCommand", encoded],
                                           creationflags=subprocess.CREATE_NO_WINDOW,
                                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                marker = h.directory / "stream"
                try:
                    with h.open(h.scope("memory"), "m09-viewer", ready=marker, screenshot=True):
                        wait_file(marker.with_suffix(".viewer-joined"))
                        publisher = h.scope("memory")
                        if rate := os.environ.get("ALO_M09P_UI_RATE"):
                            import json
                            settings = temp / "Alo-M04" / publisher / "settings.json"
                            settings.parent.mkdir(parents=True, exist_ok=True)
                            encoder = 0 if os.environ.get("ALO_M09P_LEGACY_EXE") else 2 if os.environ.get("ALO_M09P_SOFTWARE") else 1
                            settings.write_text(json.dumps({"Resolution": "1440p", "Fps": 60, "Bitrate": int(rate),
                                                            "StreamEncoder": encoder}),
                                                encoding="utf-8")
                        with h.open(publisher, "m09-publisher", ready=marker, screenshot=True):
                            if os.environ.get("ALO_M09P_UI_RATE"):
                                wait_file(marker.with_suffix(".window-live"), timeout=35)
                                pid = int(marker.with_suffix(".publisher-pid").read_text(encoding="ascii"))
                                measure = r"""
                                  param([int]$Publisher)
                                  $process = Get-Process -Id $Publisher -ErrorAction Stop
                                  $begin = $process.CPU
                                  $clock = [Diagnostics.Stopwatch]::StartNew()
                                  for ($i=0; $i -lt 3; $i++) {
                                    & "$env:SystemRoot\System32\nvidia-smi.exe" --query-gpu=utilization.gpu,utilization.encoder --format=csv,noheader,nounits
                                    Start-Sleep -Milliseconds 250
                                  }
                                  $process.Refresh()
                                  if (!$process.HasExited) { 'Publisher CPU cores: ' + (($process.CPU - $begin) / $clock.Elapsed.TotalSeconds).ToString('F3',[Globalization.CultureInfo]::InvariantCulture) }
                                """
                                data = subprocess.run(["powershell.exe", "-NoProfile", "-Command", f"& {{ {measure} }} {pid}"],
                                                      capture_output=True, timeout=8, creationflags=subprocess.CREATE_NO_WINDOW)
                                print("M09P live GPU/encoder samples (percent) and publisher CPU:\n" +
                                      data.stdout.decode("oem", errors="replace").strip())
                                if game_benchmark := os.environ.get("ALO_M09P_PRESENTMON"):
                                    game_output = Path(os.environ["ALO_M09P_GAME_CSV"])
                                    completed = subprocess.run([game_benchmark, "--process_id", os.environ["ALO_M09P_GAME_PID"],
                                                                "--timed", "4", "--terminate_after_timed", "--no_console_stats",
                                                                "--output_file", str(game_output), "--session_name", "AloM09PGame"],
                                                               capture_output=True, timeout=9, creationflags=subprocess.CREATE_NO_WINDOW)
                                    print("M09P game sample exit", completed.returncode, completed.stderr.decode(errors="replace").strip())
                                    marker.with_suffix(".game-measured").touch()
                finally:
                    if fixture.poll() is None:
                        fixture.terminate()
                        fixture.wait(timeout=10)
                assert not call("state", owner, sid=sid)["people"]
                print("PASS M09 WGC monitor/window preview, real window stream across two WinUI clients and clean exit")
                sys.exit(0)

            if args.m08:
                owner = call("register", name="Алиса M08")["token"]
                peer = call("register", name="Максим M08")["token"]
                call("bind_login", owner, login="m08-ui-owner", password="fixture-pass-2026")
                call("bind_login", peer, login="m08-ui-peer", password="fixture-pass-2026")
                sid = call("create", owner, name="Студия Alo")["id"]
                call("join", peer, invite=call("invite", owner, sid=sid)["invite"])
                aid = call("spaces", owner)["user"]["id"]
                bid = call("spaces", peer)["user"]["id"]
                call("friend", owner, peer=bid)
                call("friend", peer, peer=aid)
                call("profile", owner, avatar="artist", frame="petals")
                call("profile", peer, avatar="astronaut", frame="comet")

                marker = h.directory / "voice"
                flag = lambda name: marker.with_suffix("." + name)
                with h.open(h.scope("memory"), "m08-peer", ready=marker):
                    wait_file(flag("peer-joined"))
                    with h.open(h.scope("memory"), "m08-voice", ready=marker, screenshot=True):
                        wait_file(flag("owner-left"), timeout=35)
                        flag("peer-leave").touch()
                        wait_file(flag("peer-left"))
                        call("dial", peer, peer=aid)
                        wait_file(flag("declined"))
                        assert call("ring", peer).get("declined") is not None
                        call("dial", peer, peer=aid)
                        flag("second-ring").touch()
                        wait_file(flag("answered"))
                        assert call("ring", peer).get("accepted") is True
                        flag("answer-verified").touch()
                        wait_file(flag("ended"))
                        assert call("ring", peer).get("key") is None
                assert not call("state", owner, sid=sid)["people"]
                print("PASS M08 two UI clients, voice roster and device controls, call accept/decline/hangup")
                sys.exit(0)

            owner = call("register", name="M07 UI Fixture")["token"]
            call("bind_login", owner, login="m07-ui-fixture", password="fixture-pass-2026")
            sid = call("create", owner, name="M07 UI Voice")["id"]
            with h.open(h.scope("memory"), "m07-voice"):
                pass
            assert not call("state", owner, sid=sid)["people"], "Closing left server membership behind"
            print("PASS M07 unified window closed and released loopback voice membership")
            sys.exit(0)
        if args.m06:
            from m06_window import run
            run(h, args.evidence)
            sys.exit(0)
        if args.sound_events:
            from m05_sound_events import run
            run(h, args.sound_events, args.evidence)
            sys.exit(0)
        if args.sounds_only:
            with h.open(h.scope("memory"), "m05-sounds", screenshot=True):
                pass
            sys.exit(0)
        if args.m05:
            from m05_window import run
            run(h, args.evidence, args.audit_buttons)
            print("PASS M05 settings isolated and temporary credentials scoped")
            sys.exit(0)
        if args.register_account:
            scope = h.scope("windows-test")
            with h.open(scope, "register-account"):
                pass
            with h.open(scope, "restore-account"):
                pass
            with closing(sqlite3.connect(h.db)) as connection:
                assert connection.execute("select u.name,a.login from users u join accounts a on a.uid=u.id").fetchall() == [
                    ("Ник Alo", "fixture-signup")
                ]
            print("PASS one-step registration, separate nickname and login, restored after restart and signed in again")
            sys.exit(0)
        if args.screenshots:
            with h.open(h.scope("memory"), "demo-reference", screenshot=True):
                pass
        vault = h.scope("windows-test")
        with h.open(vault, "register", screenshot=True):
            pass
        users = h.users()
        assert len(users) == 1 and users[0][1] == "M04 Fixture"
        h.stop()
        ready = h.directory / "offline-ready"
        with h.open(vault, "offline-restore", ready=ready, screenshot=True):
            wait_file(ready)
            h.start()
            ready.with_suffix(".online").touch()
        with h.open(vault, "restore-bind"):
            pass
        assert h.users() == users
        with h.open(vault, "signed-out"):
            pass
        with h.open(vault, "login"):
            pass
        assert h.users() == users
        with h.open(h.scope("windows-test"), "signed-out"):
            pass
        print("PASS Windows locker across processes, isolated scope, one fixture account")

        if not args.vault_only:
            memory = h.scope("memory")
            ready = h.directory / "exclusive-ready"
            with h.open(memory, "hold", ready=ready):
                wait_file(ready)
                with h.open(memory, "reject"):
                    pass
                ready.with_suffix(".close").touch()
            with h.open(h.scope("memory"), "reject", invalid=True):
                pass
            with h.open(memory, "register"):
                pass
            with h.open(memory, "signed-out"):
                pass
            assert len(h.users()) == 2
            print("PASS memory mode and exclusive scope across processes")

            revoked_scope = h.scope("windows-test")
            with h.open(revoked_scope, "register"):
                pass
            account_id = h.users()[-1][0]
            with closing(sqlite3.connect(h.db)) as connection, connection:
                space_id = connection.execute(
                    "insert into spaces(name,owner,invite) values(?,?,?)",
                    ("M04 Fixture Community", account_id, uuid.uuid4().hex)
                ).lastrowid
                connection.execute("insert into members(uid,sid) values(?,?)", (account_id, space_id))
            ready = h.directory / "live-ready"
            with h.open(revoked_scope, "current-401", ready=ready):
                wait_file(ready)
                with closing(sqlite3.connect(h.db)) as connection, connection:
                    connection.execute("update users set token=? where id=?", (uuid.uuid4().hex, account_id))
                ready.with_suffix(".revoked").touch()
            with h.open(revoked_scope, "signed-out"):
                pass

            ready = h.directory / "close-ready"
            with closing(sqlite3.connect(h.db)) as connection:
                connection.execute("begin immediate")
                try:
                    with h.open(h.scope("memory"), "register-close", ready=ready):
                        wait_file(ready, timeout=9)
                        connection.commit()
                finally:
                    connection.rollback()
            assert [name for _, name in h.users()].count("M04 Close Fixture") == 1
            print("PASS pending register reconciled once before deferred window close")
    finally:
        h.cleanup()
        assert fingerprint(working_settings) == before
print("PASS working settings unchanged")
