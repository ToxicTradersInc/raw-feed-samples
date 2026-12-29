# LUT: from release figures to a trading signal

A LUT (look-up table) is the file that decides what the figures of one economic release mean. It holds a forecast and a ladder of thresholds for every indicator of the release, groups the indicators that must be read together, and names the outcome: a trade with its strength, no trade, a conflict or a timeout.

This is the idea behind the ToxicTraders signal engine, written out in six languages. Every implementation reproduces the same 46 scenarios from one shared file.

The tables and thresholds in this folder are made up. They show how a LUT works, not what to trade.

## Run it

| Language | Scenarios | Live UDP values |
| --- | --- | --- |
| Python | `python python/lut.py --test tables/test-vectors.json` | `python python/lut.py --listen 5000 tables/example-release.json` |
| Node.js | `node nodejs/lut.js --test tables/test-vectors.json` | `node nodejs/lut.js --listen 5000 tables/example-release.json` |
| C# | `cd csharp && dotnet run -- --test ../tables/test-vectors.json` | `cd csharp && dotnet run -- --listen 5000 ../tables/example-release.json` |
| Go | `cd go && go run lut.go --test ../tables/test-vectors.json` | |
| Java | `java java/Lut.java --test tables/test-vectors.json` | |
| C++ | `g++ -std=c++17 -O2 -o lut cpp/lut.cpp && ./lut --test tables/test-vectors.json` | |

For the live mode start the simulator from the repository root, `python simulator/simulator.py`, and the LUT decides on its example release:

```
listening on UDP port 5000
  Example indicator A: actual 0.5 forecast 0.3 grade A buy
  Example indicator B: actual -1.25 forecast -1.0 grade C sell
GROUP Example release event 10: BuyA
```

## Grades

Each side of the forecast has four thresholds. The deviation of a figure from its forecast reaches one of four grades, or none.

| Grade | Name | Meaning |
| --- | --- | --- |
| C | conflict | A direction only. It can cancel a trade, it never makes one |
| T | test | The smallest tradable deviation |
| A | aggressive | A larger deviation |
| N | normal | The largest deviation, the regular trade |

A trade is named by its side and grade: `BuyT`, `BuyA`, `BuyN`, `SellT`, `SellA`, `SellN`.

## The file

```json
{
  "meta": {
    "event_id": 10,
    "stop_on_no_trade": false,
    "fudge_eps": 1e-5,
    "confirmation": { "main_from": "C", "secondary_from": "NoTrade" }
  },
  "coefficients": { "99001": 1.0 },
  "groups": [
    {
      "name": "Example release",
      "timeout_ms": 500,
      "wait_mode": "prn",
      "items": [
        {
          "ids": "99001",
          "name": "Example indicator A",
          "role": "main",
          "forecast": 0.3,
          "scale": 1.0,
          "buy_side": "upper",
          "thresholds": {
            "lower": { "N": -0.4, "A": -0.2, "T": -0.1, "C": -0.05 },
            "upper": { "C": 0.05, "T": 0.1, "A": 0.2, "N": 0.4 }
          }
        }
      ]
    }
  ]
}
```

### Item

| Field | Meaning |
| --- | --- |
| `ids` | Indicator ID. Several IDs separated by commas name the same item; the first is the canonical one |
| `role` | `main` items make the decision. `secondary` items can only cancel it |
| `forecast` | The expected figure |
| `scale` | Multiplier applied to the figure before the comparison, for example 0.001 when the figure comes in units and the forecast is in thousands. Never applied to the forecast |
| `buy_side` | `upper`: a figure above the forecast is the buy side. `lower`: a figure below the forecast is the buy side, as with an unemployment rate |
| `thresholds` | Deviation from the forecast at which each grade starts, on the lower and the upper side |

### Group

| Field | Meaning |
| --- | --- |
| `timeout_ms` | How long the group waits for its items, counted from its first figure. 0 waits without a limit |
| `wait_mode` | `all`: wait for every item. `pra`: a main item at grade A or N decides at once. `prn`: a main item at grade N decides at once |
| `event_id` | The event this group's signal belongs to. 0 or absent uses `meta.event_id` |

A file can hold several groups. Each group decides on its own, and one indicator can belong to more than one group: a fast group that trades the headline figure at once, and a full group that waits for every figure.

### Meta

| Field | Meaning |
| --- | --- |
| `event_id` | Default event of the file's groups |
| `stop_on_no_trade` | Close a group as NoTrade as soon as that is certain, without waiting for the remaining items |
| `confirmation.main_from`, `confirmation.secondary_from` | With `stop_on_no_trade`: a main or secondary item below this grade closes the group as NoTrade at once |
| `fudge_eps` | Tolerance at the thresholds, see below |
| `disabled` | A muted file: it decides nothing |
| `collect_window_ms` | For old files with `items` at the top level and no groups: the timer of the single group they form |

`coefficients` multiplies the figure of an indicator ID before the comparison, on top of `scale`.

## How a group decides

1. The figure is multiplied by `scale` and its coefficient. The deviation is that figure minus the forecast.
2. The deviation gets a grade and a direction from the thresholds and `buy_side`.
3. Two main items with opposite directions are a **Conflict**. Grade C is enough for this.
4. The strongest main item with a tradable grade (T, A or N) gives the side and the grade of the trade.
5. A secondary item with a tradable grade on the other side is a **Conflict**. A secondary item at grade C does not cancel anything.
6. With `pra` or `prn`, a strong enough main item ends the group as a **Trade** without waiting for the rest. A conflict already seen still wins.
7. When every item has arrived, the group is a **Trade** if a main item is tradable, otherwise **NoTrade**.
8. When the timer runs out with an item still missing, the group is a **Timeout**. An incomplete release is not traded, even with a tradable main item.

Two details matter in practice:

- **A repeated figure replaces the earlier one**, but a direction that a main item has shown is remembered. A correction that flips the direction is therefore a conflict.
- **A figure exactly on a threshold counts.** In binary floating point 4.2 − 4.3 is −0.0999999999999996, which misses a threshold of −0.1. The deviation is pushed away from the middle of the C corridor by `fudge_eps` before the comparison.

The summary of a file with several groups is its strongest trade; without a trade it is Conflict, then Timeout, then NoTrade.

## Scenarios

`tables/test-vectors.json` holds 15 small tables and 46 scenarios: each is a sequence of figures and clock ticks with the outcome every group must reach. They cover the grades on both sides, both buy sides, conflicts between main items and with secondary items, the three wait modes, timeouts at and after the deadline, confirmation grades, scale and coefficients, several IDs for one item, repeated figures, several groups, shared items, disabled files and old files without groups.

An implementation in another language is correct when it reproduces all 46.

## What this is not

It is not a strategy and not investment advice. Forecasts in a real LUT change before every release; the [calendar API](../README.md#calendar-api) is where they come from. What happens after the outcome, how the order is sent and how the broker fills it, is outside the LUT.
