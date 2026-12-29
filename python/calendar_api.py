#!/usr/bin/env python3
"""ToxicTraders Raw Feed calendar API example (Python 3.8+, standard library only).

Signs in, reads the releases of the coming days with their forecast and previous values, and prints them.
The account e-mail and password come from the environment, never from the command line:

    TOXICTRADERS_EMAIL      your account e-mail
    TOXICTRADERS_PASSWORD   your account password
    TOXICTRADERS_API        optional base URL; default https://toxictraders.com
                            (http://127.0.0.1:8080 for the simulator's mock API)

    python calendar_api.py              # all countries, today and the next six days
    python calendar_api.py US           # one country
"""
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone

DEFAULT_API = "https://toxictraders.com"


class ApiError(Exception):
    """The API answered with an error status. `status` is the HTTP code, `retry_after` the wait in seconds for 429."""

    def __init__(self, status: int, message: str, retry_after: str = ""):
        super().__init__(f"HTTP {status}: {message}")
        self.status, self.retry_after = status, retry_after


def _request(url: str, body: dict = None, token: str = "") -> dict:
    headers = {"Accept": "application/json"}
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = "Bearer " + token
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data=data, headers=headers), timeout=15) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        try:
            message = json.load(error).get("error", "")
        except ValueError:
            message = ""
        raise ApiError(error.code, message or error.reason, error.headers.get("Retry-After", "")) from None


def login(api: str, email: str, password: str) -> str:
    """Returns the access token. Send it as `Authorization: Bearer <token>`; never put it into a URL."""
    return _request(api + "/api/Auth/login", {"email": email, "password": password, "rememberMe": False})["token"]


def fetch_calendar(api: str, token: str, date_from: str = "", date_to: str = "", country: str = "", indicator_id: int = 0) -> list:
    """Scheduled releases with forecast and previous values. Dates are UTC, YYYY-MM-DD; all filters are optional."""
    query = {key: value for key, value in (("from", date_from), ("to", date_to), ("country", country),
                                           ("indicatorId", indicator_id or "")) if value}
    url = api + "/api/RawFeed/Calendar" + ("?" + urllib.parse.urlencode(query) if query else "")
    return _request(url, token=token)["items"]


def parse_utc(text: str) -> datetime:
    """'2027-01-08T13:30:00Z', with or without a fraction of a second."""
    return datetime.strptime(text.rstrip("Z").split(".")[0], "%Y-%m-%dT%H:%M:%S").replace(tzinfo=timezone.utc)


def text_or_none(value) -> str:
    """A missing forecast is `null`, never zero: show it as 'none' and do not calculate with it."""
    return "none" if value is None else repr(float(value))


def main() -> None:
    api = os.environ.get("TOXICTRADERS_API", DEFAULT_API).rstrip("/")
    email, password = os.environ.get("TOXICTRADERS_EMAIL"), os.environ.get("TOXICTRADERS_PASSWORD")
    if not email or not password:
        sys.exit("set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment")
    try:
        token = login(api, email, password)
        items = fetch_calendar(api, token, country=sys.argv[1] if len(sys.argv) > 1 else "")
    except ApiError as error:
        hint = {401: "sign in again", 403: "this account has no active Raw Feed term",
                429: f"rate limit, retry after {error.retry_after or '?'} s", 503: "not available now, retry later"}.get(error.status, "")
        sys.exit(f"{error}" + (f" ({hint})" if hint else ""))
    for item in sorted(items, key=lambda i: (i["scheduledAtUtc"], i["indicatorId"])):
        print(f"{item['scheduledAtUtc']} {item['country']} id={item['indicatorId']} forecast={text_or_none(item['forecast'])} "
              f"previous={text_or_none(item['previous'])} {item['title']}")
    print(f"{len(items)} releases")


if __name__ == "__main__":
    main()
