#!/usr/bin/env python3
"""LUT: the look-up table that turns the figures of one economic release into a trading signal
(Python 3.8+, standard library only).

    python lut.py --test ../tables/test-vectors.json            # reproduce the shared scenarios
    python lut.py --listen 5000 ../tables/example-release.json  # decide on live UDP values

A LUT file describes one release as groups of items. An item is one indicator with a forecast and a
ladder of thresholds on each side of it. Grades, weakest to strongest:

    C  conflict    a direction only: it can cancel a trade, it never makes one
    T  test        the smallest tradable deviation
    A  aggressive  a larger deviation
    N  normal      the largest deviation, the regular trade

A group ends in one outcome: Trade (BuyT .. SellN), NoTrade, Conflict or Timeout.
"""
import json
import socket
import struct
import sys
import time

GRADES = {"": 0, "notrade": 0, "none": 0, "c": 1, "t": 2, "a": 3, "n": 4}
LETTERS = {2: "T", 3: "A", 4: "N"}


class Lut:
    def __init__(self, model: dict):
        meta = model.get("meta", {})
        confirmation = meta.get("confirmation", {})
        self.event_id = meta.get("event_id", 0)
        self.stop_on_no_trade = meta.get("stop_on_no_trade", False)
        self.disabled = meta.get("disabled", False)                 # a muted file decides nothing
        self.fudge_eps = meta.get("fudge_eps", 1e-5)
        self.confirm_main_from = GRADES[str(confirmation.get("main_from", "C")).lower()]
        self.confirm_secondary_from = GRADES[str(confirmation.get("secondary_from", "NoTrade")).lower()]
        self.coefficients = {str(key): float(value) for key, value in model.get("coefficients", {}).items()}
        groups = model.get("groups") or []
        if not groups and model.get("items"):
            # Old files list items at the top level: one group that waits for all of them.
            groups = [{"name": "Items", "timeout_ms": meta.get("collect_window_ms", 0), "items": model["items"]}]
        self.groups = []
        for group in groups:
            items = {}
            for item in group.get("items", []):
                ids = [part.strip() for part in str(item.get("ids") or item.get("id") or "").split(",") if part.strip()]
                if ids:
                    items[ids[0]] = dict(item, ids=ids)             # the first ID is the canonical one
            self.groups.append({
                "name": group.get("name", ""), "event_id": group.get("event_id") or self.event_id,
                "timeout_ms": group.get("timeout_ms", 0), "wait_mode": str(group.get("wait_mode", "all")).lower(),
                "items": items,
                "started": None, "outcome": None, "code": None, "detail": "", "seen": {}, "main_buy": False, "main_sell": False,
            })

    def grade(self, item: dict, raw_id: str, value: float) -> dict:
        """One figure against its forecast: grade, direction and trade code."""
        actual = value * item.get("scale", 1.0) * self.coefficients.get(raw_id, 1.0)   # scale and coefficient apply to the figure only
        delta = actual - item["forecast"]
        lower, upper = item["thresholds"]["lower"], item["thresholds"]["upper"]
        # A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
        # point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
        middle = (lower["C"] + upper["C"]) * 0.5
        d = delta + (-self.fudge_eps if delta < middle else self.fudge_eps)
        up = 4 if d >= upper["N"] else 3 if d >= upper["A"] else 2 if d >= upper["T"] else 1 if d >= upper["C"] else 0
        down = 4 if d <= lower["N"] else 3 if d <= lower["A"] else 2 if d <= lower["T"] else 1 if d <= lower["C"] else 0
        buy_upper = str(item.get("buy_side", "upper")).lower() != "lower"
        if buy_upper:
            grade, is_buy = (up, True) if up else (down, False) if down else (0, True)
        else:
            grade, is_buy = (down, True) if down else (up, False) if up else (0, True)
        return {"id": item["ids"][0], "name": item.get("name", ""), "is_main": str(item.get("role", "main")).lower() != "secondary",
                "forecast": item["forecast"], "actual": actual, "delta": delta, "grade": grade, "is_buy": is_buy,
                "code": ("Buy" if is_buy else "Sell") + LETTERS[grade] if grade >= 2 else None}   # C never gives a trade code

    def submit(self, at_ms: float, indicator_id, value: float) -> list:
        """Feed one figure. Returns the groups this figure closed."""
        closed = []
        raw_id = str(indicator_id)
        for group in self.groups:
            if self.disabled:
                break
            canonical = next((key for key, item in group["items"].items() if raw_id in item["ids"]), None)
            if group["outcome"] or canonical is None:
                continue
            if group["started"] is not None and group["timeout_ms"] > 0 and at_ms > group["started"] + group["timeout_ms"]:
                closed.append(self._finish(group, "Timeout"))       # the timer fired before this figure arrived
                continue
            if group["started"] is None and group["timeout_ms"] > 0:
                group["started"] = at_ms                            # the timer starts with the first figure of the group
            leg = self.grade(group["items"][canonical], raw_id, value)
            group["seen"][canonical] = leg                          # a repeated figure replaces the earlier one
            if leg["is_main"] and leg["grade"] >= 1:                # ... but a direction once shown is remembered
                if leg["is_buy"]:
                    group["main_buy"] = True
                else:
                    group["main_sell"] = True
            below = self.confirm_main_from if leg["is_main"] else self.confirm_secondary_from
            if self.stop_on_no_trade and leg["grade"] < below:
                closed.append(self._finish(group, "NoTrade", detail="below the confirmation grade"))
                continue
            result = self._decide(group)
            if result:
                closed.append(result)
        return closed

    def tick(self, at_ms: float) -> list:
        """Call regularly. Closes every group whose timer has run out."""
        closed = []
        for group in self.groups:
            if self.disabled:
                break
            if not group["outcome"] and group["started"] is not None and at_ms > group["started"] + group["timeout_ms"]:
                closed.append(self._finish(group, "Timeout"))
        return closed

    def _finish(self, group: dict, outcome: str, code=None, detail="") -> dict:
        group["outcome"], group["code"], group["detail"] = outcome, code, detail
        return {"group": group["name"], "event_id": group["event_id"], "outcome": outcome, "code": code, "detail": detail}

    def _decide(self, group: dict):
        seen = group["seen"]
        mains = [leg for leg in seen.values() if leg["is_main"]]
        need_main = sum(1 for item in group["items"].values() if str(item.get("role", "main")).lower() != "secondary")
        best = None
        for leg in mains:
            if leg["code"] and (best is None or leg["grade"] > best["grade"]):
                best = leg
        if group["main_buy"] and group["main_sell"]:                # main items disagree; a C direction counts
            return self._finish(group, "Conflict", detail="main items disagree")
        if best:
            for leg in seen.values():                               # a secondary item with a trade code against the main one
                if not leg["is_main"] and leg["code"] and leg["is_buy"] != best["is_buy"]:
                    return self._finish(group, "Conflict", detail=f"{leg['id']}:{leg['code']} against main {best['id']}:{best['code']}")
            if group["wait_mode"] == "prn" and best["grade"] == 4:  # PRN: a main item at N does not wait for the rest
                return self._finish(group, "Trade", best["code"])
            if group["wait_mode"] == "pra" and best["grade"] >= 3:  # PRA: a main item at A or N does not wait
                return self._finish(group, "Trade", best["code"])
        if len(seen) == len(group["items"]):                        # every item of the group has arrived
            return self._finish(group, "Trade", best["code"]) if best else self._finish(group, "NoTrade")
        if self.stop_on_no_trade and len(mains) == need_main and not best:
            return self._finish(group, "NoTrade", detail="no main item is tradable")
        return None

    def summary(self):
        """One label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade."""
        trades = [group["code"] for group in self.groups if group["outcome"] == "Trade"]
        if trades:
            return max(trades, key=lambda code: "TAN".index(code[-1]))
        for outcome in ("Conflict", "Timeout", "NoTrade"):
            if any(group["outcome"] == outcome for group in self.groups):
                return outcome
        return None


def run_tests(path: str) -> int:
    data = json.load(open(path, encoding="utf-8"))
    failed = 0
    for case in data["cases"]:
        lut = Lut(data["tables"][case["table"]])
        for step in case["steps"]:
            if step.get("tick"):
                lut.tick(step["at_ms"])
            else:
                lut.submit(step["at_ms"], step["id"], step["value"])
        got = [{"group": group["name"], "outcome": group["outcome"], "code": group["code"]} for group in lut.groups]
        same = got == case["expect"] and lut.summary() == case["summary"]
        failed += not same
        text = "; ".join(f"{g['group']}={g['code'] or g['outcome']}" for g in got)
        print(f"{'PASS' if same else 'FAIL'} {case['name']}: {text} -> {lut.summary()}" + ("" if same else f" | expected {case['expect']} -> {case['summary']}"))
    print(f"{len(data['cases']) - failed} of {len(data['cases'])} scenarios passed")
    return 1 if failed else 0


def listen(port: int, path: str) -> None:
    model = json.load(open(path, encoding="utf-8"))
    lut = Lut(model)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", port))
    sock.settimeout(0.02)                       # wake up often enough to close a group on time
    print(f"listening on UDP port {port}", flush=True)
    decided_at = None
    while True:
        now_ms = time.monotonic() * 1000
        closed = lut.tick(now_ms)
        try:
            data, _ = sock.recvfrom(64)
            now_ms = time.monotonic() * 1000
            if len(data) == 12:
                indicator_id, value = struct.unpack("<Id", data)
                closed += lut.submit(now_ms, indicator_id, value)
        except socket.timeout:
            pass
        for result in closed:
            legs = next(group["seen"] for group in lut.groups if group["name"] == result["group"])
            for leg in legs.values():
                print(f"  {leg['name']}: actual {leg['actual']!r} forecast {leg['forecast']!r} grade {'-CTAN'[leg['grade']]} {'buy' if leg['is_buy'] else 'sell'}", flush=True)
            print(f"GROUP {result['group']} event {result['event_id']}: {result['code'] or result['outcome']}" + (f" ({result['detail']})" if result["detail"] else ""), flush=True)
            decided_at = now_ms
        if decided_at is not None and now_ms - decided_at > 5000:
            lut = Lut(model)                    # ready for the next release
            decided_at = None


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "--test":
        sys.exit(run_tests(sys.argv[2]))
    if len(sys.argv) == 4 and sys.argv[1] == "--listen":
        listen(int(sys.argv[2]), sys.argv[3])
    sys.exit("usage: lut.py --test <test-vectors.json> | --listen <port> <lut.json>")
