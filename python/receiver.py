#!/usr/bin/env python3
"""ToxicTraders Raw Feed receiver example (Python 3.8+, standard library only).

    python receiver.py 5000                    # listen on UDP port 5000
    python receiver.py 5000 203.0.113.7 ...    # accept datagrams only from these sender addresses
"""
import socket
import struct
import sys
import time
from datetime import datetime, timezone

HEARTBEAT = 2000000001                             # value: Unix time of sending, in seconds
TEST_MESSAGE = 2000000002                          # value: the test number shown in your account
SAMPLE_FIRST, SAMPLE_LAST = 2000000101, 2000000104   # sample release of the integration test
RESERVED_FIRST, RESERVED_LAST = 2000000000, 2000999999
DUPLICATE_WINDOW = 60.0                            # seconds: the same value again is a duplicate


def on_value(indicator_id: int, value: float) -> None:
    """Your logic goes here. Called once per release value; duplicates never reach it."""


def main() -> None:
    if len(sys.argv) < 2:
        sys.exit("usage: receiver.py <port> [allowed sender IPv4 ...]")
    port = int(sys.argv[1])
    allowed = set(sys.argv[2:])
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", port))
    print(f"listening on UDP port {port}", flush=True)
    seen = {}   # (indicator ID, raw value bytes) -> time of the first copy

    while True:
        data, (sender, _) = sock.recvfrom(64)
        now = time.time()
        if len(data) != 12 or (allowed and sender not in allowed):
            continue                        # not a feed message, or not from an agreed sender
        indicator_id, value = struct.unpack("<Id", data)

        if indicator_id == HEARTBEAT:
            kind = f"heartbeat delay_ms={(now - value) * 1000:.1f}"
        elif indicator_id == TEST_MESSAGE:
            kind = "test"
        elif SAMPLE_FIRST <= indicator_id <= SAMPLE_LAST:
            kind = "sample"
        elif RESERVED_FIRST <= indicator_id <= RESERVED_LAST:
            kind = "reserved"
        else:
            key = (indicator_id, data[4:])
            first = seen.get(key)
            if first is not None and now - first < DUPLICATE_WINDOW:
                kind = "duplicate"
            else:
                seen[key] = now
                kind = "value"
                on_value(indicator_id, value)

        stamp = datetime.fromtimestamp(now, timezone.utc).strftime("%H:%M:%S.%f")[:-3]
        print(f"{stamp} {sender} {kind} id={indicator_id} value={value!r}", flush=True)


if __name__ == "__main__":
    main()
