"""Exercise the Alo window on a disposable loopback server without using the account vault."""
import argparse
from contextlib import closing
import hashlib
import json
import os
import pathlib
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("exe", type=pathlib.Path)
parser.add_argument("--mode", choices=("smoke", "normal", "online", "demo"), default="smoke")
args = parser.parse_args()
mode = "smoke" if args.mode in ("online", "normal") else args.mode
root = pathlib.Path(__file__).resolve().parents[2]
exe = args.exe.resolve(strict=True)
flags = {"smoke": ["--smoke-window"], "normal": [], "demo": ["--demo"]}[mode]
working_settings = pathlib.Path(os.environ["LOCALAPPDATA"]) / "Alo" / "demo-settings.json"


def settings_fingerprint(path):
    try:
        with path.open("rb") as stream:
            return (os.fstat(stream.fileno()).st_mtime_ns, hashlib.sha256(stream.read()).digest())
    except FileNotFoundError:
        return None


with tempfile.TemporaryDirectory() as data:
    db = pathlib.Path(data, "test.sqlite")
    log = pathlib.Path(data, "startup.log")
    settings_dir = pathlib.Path(data) / "settings"
    test_settings = settings_dir / "demo-settings.json"
    settings_before = settings_fingerprint(working_settings)
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    env = dict(os.environ, SQUAD_DB=str(db), SQUAD_PORT=str(port), SQUAD_HOST="127.0.0.1", SQUAD_ICE="[]")
    server = subprocess.Popen([sys.executable, str(root / "server.py")], env=env, creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        for _ in range(60):
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=.4):
                    break
            except OSError:
                time.sleep(.1)
        else:
            raise TimeoutError("The isolated server did not start")

        client = subprocess.Popen([str(exe), *flags], cwd=exe.parent,
                                  env=dict(env, ALO_SMOKE_PORT=str(port), ALO_STARTUP_LOG=str(log),
                                           ALO_SMOKE_SETTINGS_DIR=str(settings_dir)))
        try:
            driver = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                      str(pathlib.Path(__file__).with_name("drive_window.ps1")), "-ClientPid", str(client.pid)]
            driver += {"smoke": ["-SecondMonitor"], "normal": [], "demo": ["-Demo"]}[mode]
            if mode != "demo":
                driver += ["-SettingsFile", str(test_settings)]
            completed = subprocess.run(driver, timeout=55, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                       creationflags=subprocess.CREATE_NO_WINDOW)
            print(completed.stdout.decode("oem", errors="replace").strip())
            if completed.returncode:
                raise RuntimeError(f"UI Automation failed with exit code {completed.returncode}")
            result = client.wait(timeout=10)
            if result != 0:
                raise RuntimeError(f"Alo exited with 0x{result & 0xFFFFFFFF:08X}")
            trace = log.read_text(encoding="utf-8").splitlines()
            assert "Window activated" in trace and "Window closed" in trace, trace
            if mode == "smoke":
                print(next(line for line in trace if line.startswith("Using ")))
            if mode != "demo":
                assert json.loads(test_settings.read_text(encoding="utf-8"))["EventVolume"] == 20
                print("PASS settings saved to the temporary test directory")
                with closing(sqlite3.connect(db)) as connection:
                    assert connection.execute("select name from users").fetchall() == [("Тест P0",)]
                    assert connection.execute("select name from spaces").fetchall() == [("Сообщество P0",)]
                    assert connection.execute("select body from messages").fetchall() == [("Проверка отправки",)]
        except Exception:
            if log.exists():
                print(log.read_text(encoding="utf-8"), file=sys.stderr)
            raise
        finally:
            if client.poll() is None:
                client.terminate()
                client.wait(timeout=10)
    finally:
        server.terminate()
        server.wait(timeout=10)
        if settings_fingerprint(working_settings) != settings_before:
            raise RuntimeError("The working Alo settings changed during the window test")
print("PASS working Alo settings unchanged")
print(f"PASS {mode}: WinUI launched and closed normally")
