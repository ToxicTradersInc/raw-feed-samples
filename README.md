# ToxicTraders Raw Feed: client examples

[![tests](https://github.com/ToxicTradersInc/raw-feed-samples/actions/workflows/tests.yml/badge.svg)](https://github.com/ToxicTradersInc/raw-feed-samples/actions/workflows/tests.yml)

Client examples for the [ToxicTraders Raw Feed](https://toxictraders.com/raw-feed), a low-latency, machine-readable economic news feed. The feed sends each macroeconomic release value to your server as a 12-byte UDP message. Forecast and previous values are read in advance through a REST calendar API.

Four kinds of examples cover the whole path of a client:

| Example | What it shows | Languages |
| --- | --- | --- |
| Receiver | Receive and decode the UDP messages, drop duplicates, recognise heartbeats and tests | Python, Node.js, Go, Java, C#, C++ |
| Calendar API | Sign in and read scheduled releases with forecast and previous values | Python, Node.js, C# |
| Workflow | Both together: pair each value with its forecast, calculate the surprise, write a log, watch the heartbeat | Python, Node.js, C# |
| [LUT](lut/README.md) | The decision itself: groups of indicators, forecasts, threshold grades, conflicts and timeouts turned into a trading signal | Python, Node.js, C#, Go, Java, C++ |

A local simulator is included. It sends feed messages and serves a mock of the calendar API, so every example runs on your own machine without an account and without waiting for a release.

## Try it

You need Python 3.8 or later for the simulator, plus the toolchain of the language you choose.

Terminal 1, start the simulator with its mock calendar API:

```
python simulator/simulator.py --api 8080
```

Terminal 2, start the workflow example. With the simulator any e-mail and password work:

```
export TOXICTRADERS_API=http://127.0.0.1:8080
export TOXICTRADERS_EMAIL=someone@example.com
export TOXICTRADERS_PASSWORD=anything
python python/workflow.py 5000
```

On Windows PowerShell use `$env:TOXICTRADERS_API = 'http://127.0.0.1:8080'` and so on.

The workflow prints what it does:

```
listening on UDP port 5000
00:16:47.662 calendar: 2 releases
00:16:49.919 value id=99001 value=0.5 forecast=0.3 surprise=0.2 from 127.0.0.1 Example indicator A
00:16:49.931 value id=99002 value=-1.25 forecast=none surprise=none from 127.0.0.1 Example indicator B
00:16:49.931 duplicate id=99001 value=0.5 from 127.0.0.1
00:16:49.931 duplicate id=99002 value=-1.25 from 127.0.0.1
```

Stop the simulator and the workflow reports the missing heartbeat. Start it again and the heartbeat is back:

```
00:16:59.948 WARNING no heartbeat from 127.0.0.1 for 3.0 s
00:17:03.783 heartbeat from 127.0.0.1 is back
```

Everything the simulator sends is made up. The indicator IDs 99001 and 99002 do not exist in the real feed.

## Receiver

The smallest useful client. It takes the UDP port as its first argument. Any further arguments are sender addresses: when you give them, datagrams from other addresses are dropped.

| Language | Run | Needs |
| --- | --- | --- |
| Python | `python python/receiver.py 5000` | Python 3.8+, standard library only |
| Node.js | `node nodejs/receiver.js 5000` | Node.js 16+, no dependencies |
| Go | `cd go && go run receiver.go 5000` | Go 1.21+, standard library only |
| Java | `java java/Receiver.java 5000` | Java 11+, standard library only |
| C# | `cd csharp/receiver && dotnet run -- 5000` | .NET 8 or later |
| C++ | `g++ -std=c++17 -O2 -o receiver cpp/receiver.cpp && ./receiver 5000` | C++17 compiler, Linux or macOS |

All six print the same line format:

```
23:52:00.880 127.0.0.1 test id=2000000002 value=123456.0
23:52:00.880 127.0.0.1 heartbeat delay_ms=1.2 id=2000000001 value=1798501920.8792646
23:52:00.880 127.0.0.1 sample id=2000000101 value=1.0
23:52:05.881 127.0.0.1 value id=99001 value=0.5
23:52:05.881 127.0.0.1 duplicate id=99001 value=0.5
```

Each receiver:

- drops any datagram that is not exactly 12 bytes long;
- drops datagrams from senders outside the list you give it;
- recognises heartbeats, test messages and sample releases by their reserved IDs;
- passes each release value once to an `on_value` function, the place for your own logic;
- marks the same value arriving again within 60 seconds as a duplicate.

## Calendar API

Signs in and prints the scheduled releases with their forecast and previous values.

| Language | Run | Needs |
| --- | --- | --- |
| Python | `python python/calendar_api.py` | Python 3.8+, standard library only |
| Node.js | `node nodejs/calendar_api.js` | Node.js 18+, no dependencies |
| C# | `cd csharp/calendar-api && dotnet run` | .NET 8 or later |

Add a two-letter country code as an argument to read one country, for example `US`.

The account comes from the environment, never from the command line:

| Variable | Meaning |
| --- | --- |
| `TOXICTRADERS_EMAIL` | Your account e-mail |
| `TOXICTRADERS_PASSWORD` | Your account password |
| `TOXICTRADERS_API` | Optional base URL. Default `https://toxictraders.com`; `http://127.0.0.1:8080` for the simulator |

```
2026-12-29T00:16:00Z US id=99001 forecast=0.3 previous=0.2 Example indicator A
2026-12-29T00:16:00Z US id=99002 forecast=none previous=-1.0 Example indicator B
2 releases
```

The real API needs an account with an active Raw Feed term. It answers 401 when the token is missing or expired, 403 without an active term, 429 at the rate limit of 60 requests per minute (wait for `Retry-After`) and 503 when the calendar is not available at that moment.

A missing forecast is `null`, shown as `none`. It is never zero, and a surprise must not be calculated from it.

## Workflow

The calendar and the receiver together, in one process.

| Language | Run | Needs |
| --- | --- | --- |
| Python | `python python/workflow.py 5000` | Python 3.8+, standard library only |
| Node.js | `node nodejs/workflow.js 5000` | Node.js 18+, no dependencies |
| C# | `cd csharp/workflow && dotnet run -- 5000` | .NET 8 or later |

It uses the same environment variables as the calendar example and the same arguments as the receiver. It:

- reads the calendar at start and again every minute, because forecasts change and releases are rescheduled;
- takes the arrival time of each datagram before doing anything else;
- pairs a value with the release of its indicator scheduled closest to the arrival time, within six hours, so that a value is never compared with the forecast of another month;
- calculates the surprise, value minus forecast, only when a forecast exists;
- drops duplicates and keeps heartbeats, test messages and sample releases out of the values;
- appends each value to `values.csv` with arrival time, sender, forecast, previous value and surprise;
- warns when a sending location that was sending heartbeats stays silent for three heartbeat intervals, and says when it is back.

The line marked "Your decision logic goes here" is where your own rules start.

## LUT

The step after the surprise: what the figures of a release mean together. A LUT (look-up table) holds a forecast and a ladder of thresholds for every indicator of a release, groups the indicators that must be read together, and names the outcome: a trade with its grade, no trade, a conflict or a timeout.

```
python lut/python/lut.py --listen 5000 lut/tables/example-release.json
```

```
  Example indicator A: actual 0.5 forecast 0.3 grade A buy
  Example indicator B: actual -1.25 forecast -1.0 grade C sell
GROUP Example release event 10: BuyA
```

The same engine is written in six languages, and all six reproduce one shared set of 46 scenarios. The file format, the grades and the rules are described in [lut/README.md](lut/README.md).

## Message format

Each datagram is exactly 12 bytes and carries one value.

| Bytes | Field | Type |
| --- | --- | --- |
| 0–3 | Indicator ID | unsigned 32-bit integer, little-endian |
| 4–11 | Value | 64-bit IEEE 754 double, little-endian |

A release with several figures arrives as several datagrams, one per figure. The message has no timestamp, no sequence number and no release identifier.

## Reserved indicator IDs

IDs from 2000000000 to 2000999999 never carry a release value. Keep them out of your trading logic.

| Indicator ID | What it is | Value |
| --- | --- | --- |
| 2000000001 | Heartbeat | Unix time of sending, in seconds, with a fraction |
| 2000000002 | Test message | The six-digit number shown in your account when you ask for the test |
| 2000000101 | Integration test: sample release number | 1, 2, 3 and so on |
| 2000000102 | Integration test: sample indicator | 0.3 |
| 2000000103 | Integration test: sample indicator | -0.2 |
| 2000000104 | Integration test: sample indicator | 187000 |

The heartbeat value is the sending time. With synchronised clocks, the difference to your arrival time is the delay of the path from the sending location to your server. The receiver examples print it as `delay_ms`.

## What your own client must handle

- **Duplicates.** With several sending locations agreed, the same value arrives from each of them. Act on the first copy.
- **Loss and order.** UDP guarantees neither delivery nor order. A value can be missing, and values of one release can arrive in any order.
- **Incomplete releases.** Figures of one release are sent as they become available. Your software decides whether it has enough of them to act.
- **Sender addresses.** Accept datagrams only from the agreed sending addresses, in your firewall and in the receiver. An address list is a filter, not cryptographic verification.
- **Units and scale.** Indicators do not share one unit or one decimal precision. Match the unit before you compare a value with a forecast.
- **Missing forecasts.** Forecast coverage differs by release and by component. A release can arrive in full while some of its figures have no forecast.

The list of indicator IDs with names, units and scales is provided during onboarding.

## Test against the real sending locations

The simulator checks your code. The integration test checks the network path and your firewall. Any signed-in account at [toxictraders.com](https://toxictraders.com) can start it, with or without a service term: enter the public address and UDP port of your receiver, choose sending locations, and for 15 minutes the receiver gets a heartbeat every 5 seconds and a sample release every 30 seconds. The real feed is never sent to an integration test.

## How these examples were tested

Every example was built and run before publication: the six receivers against the simulator, with and without a sender list; the calendar and workflow examples in three languages; and the LUT in six languages against its 46 shared scenarios. The calendar examples were run against the simulator's mock, which answers in the format of the real calendar API. They were not run against the production API.

The same checks run on GitHub for every change: the LUT scenarios in six languages, and `ci/smoke.sh`, which runs the receivers, the calendar examples and the workflow examples against the simulator.

## Documentation

- [Raw Feed documentation](https://toxictraders.com/raw-feed/docs): message format, sending locations, the calendar API
- [Economic calendar API for trading systems](https://toxictraders.com/raw-feed/economic-calendar-api): forecast and previous values over REST, the actual value pushed via UDP
- [Release timing archive](https://toxictraders.com/raw-feed/timing): when the first value of each release reached our receiving server
- [Low-latency news trading](https://toxictraders.com/raw-feed/low-latency-news-trading): the path of a release from the publisher to an order
- [Contact](https://toxictraders.com/contact)

## License

MIT. See [LICENSE](LICENSE).

These examples are provided as they are, for integration and testing. They are not trading software and not investment advice. Neither a particular latency nor a profitable outcome is guaranteed.
