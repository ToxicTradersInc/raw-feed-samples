#!/usr/bin/env python3
"""ToxicTraders Raw Feed end-to-end example (Python 3.8+, standard library only).

The whole path of a client: read forecasts from the calendar API, receive release values over UDP, pair
each value with its release, calculate the surprise, write a log, and watch the heartbeat of every
sending location.

    TOXICTRADERS_EMAIL, TOXICTRADERS_PASSWORD, TOXICTRADERS_API   as in calendar_api.py

    python workflow.py 5000                    # listen on UDP port 5000
    python workflow.py 5000 203.0.113.7 ...    # accept datagrams only from these sender addresses

Values are appended to values.csv in the current directory.
"""
import csv
import os
import socket
import struct
import sys
import time
from datetime import datetime, timezone

from calendar_api import DEFAULT_API, ApiError, fetch_calendar, login, parse_utc

HEARTBEAT = 2000000001
RESERVED_FIRST, RESERVED_LAST = 2000000000, 2000999999
DUPLICATE_WINDOW = 60.0          # seconds: the same value again is a duplicate
CALENDAR_REFRESH = 60.0          # seconds between calendar reads; forecasts change and releases are rescheduled
MATCH_WINDOW = 6 * 3600.0        # a value belongs to the release of its indicator scheduled within six hours of arrival
HEARTBEAT_MISSES = 3             # warn after this many heartbeat intervals without a heartbeat
HEARTBEAT_MIN_SILENCE = 3.0      # ... but never sooner than this many seconds


def stamp(moment: float) -> str:
    return datetime.fromtimestamp(moment, timezone.utc).strftime("%H:%M:%S.%f")[:-3]


def number(value) -> str:
    return "none" if value is None else repr(round(float(value), 6))


class Calendar:
    """Forecast and previous value per indicator, read again every minute."""

    def __init__(self, api: str, email: str, password: str):
        self.api, self.email, self.password = api, email, password
        self.token = ""
        self.by_indicator = {}
        self.read_at = 0.0

    def refresh(self, now: float) -> None:
        if now - self.read_at < CALENDAR_REFRESH:
            return
        self.read_at = now   # a failed read is retried at the next interval, not in a tight loop
        try:
            if not self.token:
                self.token = login(self.api, self.email, self.password)
            items = fetch_calendar(self.api, self.token)
        except ApiError as error:
            if error.status == 401:
                self.token = ""          # the token expired: sign in again at the next refresh
            print(f"{stamp(now)} calendar not read: {error}", flush=True)
            return
        except OSError as error:
            print(f"{stamp(now)} calendar not read: {error}", flush=True)
            return
        by_indicator = {}
        for item in items:
            by_indicator.setdefault(item["indicatorId"], []).append(item)
        self.by_indicator = by_indicator
        print(f"{stamp(now)} calendar: {len(items)} releases", flush=True)

    def release_for(self, indicator_id: int, now: float):
        """The release of this indicator scheduled closest to now. Match by indicator AND time, not by indicator alone."""
        candidates = [(abs(parse_utc(i["scheduledAtUtc"]).timestamp() - now), i) for i in self.by_indicator.get(indicator_id, [])]
        candidates = [c for c in candidates if c[0] <= MATCH_WINDOW]
        return min(candidates, key=lambda c: c[0])[1] if candidates else None


class HeartbeatWatch:
    """Warns when a sending location that was sending heartbeats goes silent, and says when it is back."""

    def __init__(self):
        self.last, self.interval, self.silent = {}, {}, set()

    def beat(self, sender: str, now: float) -> None:
        if sender in self.last:
            gap = now - self.last[sender]
            self.interval[sender] = gap if sender not in self.interval else min(self.interval[sender], gap)
        if sender in self.silent:
            self.silent.discard(sender)
            print(f"{stamp(now)} heartbeat from {sender} is back", flush=True)
        self.last[sender] = now

    def check(self, now: float) -> None:
        for sender, last in self.last.items():
            limit = max(HEARTBEAT_MIN_SILENCE, HEARTBEAT_MISSES * self.interval.get(sender, 0.0))
            if sender not in self.silent and sender in self.interval and now - last > limit:
                self.silent.add(sender)
                print(f"{stamp(now)} WARNING no heartbeat from {sender} for {now - last:.1f} s", flush=True)


def main() -> None:
    if len(sys.argv) < 2:
        sys.exit("usage: workflow.py <port> [allowed sender IPv4 ...]")
    email, password = os.environ.get("TOXICTRADERS_EMAIL"), os.environ.get("TOXICTRADERS_PASSWORD")
    if not email or not password:
        sys.exit("set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment")
    port, allowed = int(sys.argv[1]), set(sys.argv[2:])
    calendar = Calendar(os.environ.get("TOXICTRADERS_API", DEFAULT_API).rstrip("/"), email, password)
    watch = HeartbeatWatch()
    seen = {}

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", port))
    sock.settimeout(1.0)             # wake up every second for the calendar refresh and the heartbeat check
    new_file = not os.path.exists("values.csv")
    log = open("values.csv", "a", newline="", encoding="utf-8")
    writer = csv.writer(log)
    if new_file:
        writer.writerow(["arrival_utc", "sender", "indicator_id", "value", "forecast", "previous", "surprise", "title"])
    print(f"listening on UDP port {port}", flush=True)

    while True:
        now = time.time()
        calendar.refresh(now)
        watch.check(now)
        try:
            data, (sender, _) = sock.recvfrom(64)
        except socket.timeout:
            continue
        now = time.time()                # take the arrival time first, before any other work
        if len(data) != 12 or (allowed and sender not in allowed):
            continue
        indicator_id, value = struct.unpack("<Id", data)
        if indicator_id == HEARTBEAT:
            watch.beat(sender, now)
            continue
        if RESERVED_FIRST <= indicator_id <= RESERVED_LAST:
            continue                     # test messages and sample releases are not release values

        key = (indicator_id, data[4:])
        if key in seen and now - seen[key] < DUPLICATE_WINDOW:
            print(f"{stamp(now)} duplicate id={indicator_id} value={number(value)} from {sender}", flush=True)
            continue
        seen[key] = now

        release = calendar.release_for(indicator_id, now)
        forecast = release["forecast"] if release else None
        previous = release["previous"] if release else None
        # No forecast means no surprise. Never replace a missing forecast with zero or with the previous value.
        surprise = None if forecast is None else value - forecast
        title = release["title"] if release else ""
        print(f"{stamp(now)} value id={indicator_id} value={number(value)} forecast={number(forecast)} "
              f"surprise={number(surprise)} from {sender} {title}".rstrip(), flush=True)
        writer.writerow([datetime.fromtimestamp(now, timezone.utc).isoformat(timespec="milliseconds"), sender, indicator_id,
                         repr(value), "" if forecast is None else repr(float(forecast)),
                         "" if previous is None else repr(float(previous)), "" if surprise is None else repr(round(surprise, 6)), title])
        log.flush()
        # Your decision logic goes here: you now have the value, its forecast and the surprise.


if __name__ == "__main__":
    main()
