"""Loopback-only M05 test server. Log action names without identities or payloads."""
from http import HTTPStatus
import os
from pathlib import Path
import socket
import sys
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import server

fixture = Path(os.environ["SQUAD_DB"]).resolve().parent
trace = fixture / "routes.log"
control = threading.Lock()


class FixtureHandler(server.Handler):
    def do_POST(self):
        route = self.path.removeprefix("/api/")
        if route.isascii() and len(route) < 40 and route.replace("_", "").isalpha():
            with control, trace.open("a", encoding="ascii") as output:
                output.write(route + "\n")
        try:
            super().do_POST()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass

    def send_response(self, code, message=None):
        action = self.path.removeprefix("/api/")
        arm = fixture / f"arm-{action}"
        mode = None
        if code == HTTPStatus.OK and action in {"create", "join", "send", "search", "upload", "download"}:
            with control:
                if arm.is_file():
                    mode = arm.read_text(encoding="ascii").strip()
                    arm.unlink()
        if mode == "delay":
            (fixture / f"wait-{action}").touch()
            deadline = time.monotonic() + (12 if action in {"upload", "download"} else 2.8)
            while time.monotonic() < deadline and not (fixture / f"release-{action}").exists():
                time.sleep(.025)
        if mode == "drop":
            self.connection.shutdown(socket.SHUT_RDWR)
            self.close_connection = True
            raise ConnectionResetError()
        super().send_response(code, message)


if __name__ == "__main__":
    server.initialize()
    with server.RadioServer(("127.0.0.1", int(os.environ["SQUAD_PORT"])), FixtureHandler) as listener:
        listener.serve_forever()
