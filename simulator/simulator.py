#!/usr/bin/env python3
"""Local simulator of the ToxicTraders Raw Feed (Python 3.8+, standard library only).

Sends datagrams in the exact 12-byte format of the feed to a receiver on your own machine, so that you
can develop and test a receiver without an account and without waiting for a release.

    python simulator.py                 # endless stream to 127.0.0.1:5000
    python simulator.py 127.0.0.1:6000  # another address
    python simulator.py --once          # one short fixed sequence, then exit
    python simulator.py --api 8080      # also serve a mock of the calendar API on http://127.0.0.1:8080

Everything it sends is made up. The indicator IDs 99001 and 99002 do not exist in the real feed.
The mock API accepts any e-mail and password and answers in the format of the real calendar API.
"""
import json
import socket
import struct
import sys
import threading
import time
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

HEARTBEAT = 2000000001      # value: Unix time of sending, in seconds
TEST_MESSAGE = 2000000002   # value: the test number
SAMPLE_FIRST = 2000000101   # sample release: 2000000101..2000000104
SAMPLE_VALUES = (0.3, -0.2, 187000.0)
EXAMPLE_VALUES = ((99001, 0.5), (99002, -1.25))   # stand-ins for real release values


def packet(indicator_id: int, value: float) -> bytes:
    """One feed message: uint32 indicator ID and float64 value, both little-endian."""
    return struct.pack("<Id", indicator_id, value)


MOCK_TOKEN = "simulator-token"


def utc_text(moment: datetime) -> str:
    return moment.strftime("%Y-%m-%dT%H:%M:%SZ")


class MockApi(BaseHTTPRequestHandler):
    """A stand-in for POST /api/Auth/login and GET /api/RawFeed/Calendar."""

    def reply(self, status: int, body: dict) -> None:
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def read_body(self) -> bytes:
        """The request body, sent either with a length or in chunks (some HTTP clients send JSON in chunks)."""
        if "chunked" not in (self.headers.get("Transfer-Encoding") or "").lower():
            return self.rfile.read(int(self.headers.get("Content-Length") or 0))
        body = b""
        while True:
            size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
            if size == 0:
                self.rfile.readline()   # the empty line after the last chunk
                return body
            body += self.rfile.read(size)
            self.rfile.readline()       # the line break after each chunk

    def do_POST(self) -> None:
        if urlparse(self.path).path != "/api/Auth/login":
            return self.reply(404, {"error": "Not found."})
        try:
            body = json.loads(self.read_body() or b"{}")
        except ValueError:
            body = {}
        if not body.get("email") or not body.get("password"):
            return self.reply(400, {"error": "E-mail and password are required."})
        self.reply(200, {"token": MOCK_TOKEN})

    def do_GET(self) -> None:
        url = urlparse(self.path)
        if url.path != "/api/RawFeed/Calendar":
            return self.reply(404, {"error": "Not found."})
        if self.headers.get("Authorization") != "Bearer " + MOCK_TOKEN:
            return self.reply(401, {"error": "Sign in again."})
        query = parse_qs(url.query)
        now = datetime.now(timezone.utc)
        scheduled = utc_text(now.replace(second=0, microsecond=0))   # the example release is "scheduled" for this minute
        items = [
            {"scheduleId": 1, "indicatorId": 99001, "reportId": "99001", "country": "US", "title": "Example indicator A",
             "scheduledAtUtc": scheduled, "forecast": 0.3, "previous": 0.2, "recordUpdatedAtUtc": utc_text(now),
             "forecastStatus": "available", "previousStatus": "available"},
            {"scheduleId": 2, "indicatorId": 99002, "reportId": "99002", "country": "US", "title": "Example indicator B",
             "scheduledAtUtc": scheduled, "forecast": None, "previous": -1.0, "recordUpdatedAtUtc": utc_text(now),
             "forecastStatus": "unavailable", "previousStatus": "available"},
        ]
        country = (query.get("country") or [""])[0].upper()
        indicator = (query.get("indicatorId") or [""])[0]
        items = [i for i in items if (not country or i["country"] == country) and (not indicator or str(i["indicatorId"]) == indicator)]
        today = now.strftime("%Y-%m-%d")
        self.reply(200, {"schemaVersion": 1, "generatedAtUtc": utc_text(now), "from": (query.get("from") or [today])[0],
                         "to": (query.get("to") or [today])[0], "timeZone": "UTC", "count": len(items), "items": items})

    def log_message(self, *args) -> None:   # keep the terminal for the feed output
        pass


def main() -> None:
    options = sys.argv[1:]
    api_port = None
    if "--api" in options:
        position = options.index("--api")
        api_port = int(options[position + 1])
        del options[position:position + 2]
    args = [a for a in options if not a.startswith("--")]
    once = "--once" in options
    if api_port:
        server = ThreadingHTTPServer(("127.0.0.1", api_port), MockApi)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        print(f"mock calendar API on http://127.0.0.1:{api_port}")
    host, _, port = (args[0] if args else "127.0.0.1:5000").rpartition(":")
    target = (host or "127.0.0.1", int(port))
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    def send(indicator_id: int, value: float) -> None:
        sock.sendto(packet(indicator_id, value), target)

    def sample_release(number: int) -> None:
        send(SAMPLE_FIRST, float(number))
        for offset, value in enumerate(SAMPLE_VALUES, start=1):
            send(SAMPLE_FIRST + offset, value)

    def example_release() -> None:
        # Sent twice, as when two sending locations deliver the same release: a receiver must
        # act on the first copy and recognise the second as a duplicate.
        for _ in range(2):
            for indicator_id, value in EXAMPLE_VALUES:
                send(indicator_id, value)

    print(f"sending to {target[0]}:{target[1]}" + (" (one sequence)" if once else " (Ctrl+C to stop)"))
    if once:
        send(HEARTBEAT, time.time())
        send(TEST_MESSAGE, 123456.0)
        sample_release(1)
        example_release()
        sock.sendto(b"junk!", target)   # not 12 bytes: a receiver must ignore it
        return

    send(TEST_MESSAGE, 123456.0)
    second = 0
    release = 0
    try:
        while True:
            send(HEARTBEAT, time.time())
            if second % 10 == 0:
                release += 1
                sample_release(release)
            if second % 15 == 5:
                example_release()
            second += 1
            time.sleep(1)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
