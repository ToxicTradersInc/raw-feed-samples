// LUT: the look-up table that turns the figures of one economic release into a trading signal.
// The rules are described in ../README.md.
using System.Globalization;
using System.Text.Json.Nodes;

namespace ToxicTraders.RawFeed.Samples;

/// <summary>One figure after grading. Grade: 0 none, 1 C conflict, 2 T test, 3 A aggressive, 4 N normal.</summary>
public sealed record Leg(string Id, string Name, bool IsMain, double Forecast, double Actual, double Delta, int Grade, bool IsBuy, string? Code);

/// <summary>A group that has just closed.</summary>
public sealed record GroupResult(string Group, int EventId, string Outcome, string? Code, string Detail);

public sealed class LutItem
{
    public List<string> Ids = new();
    public string Name = "";
    public bool IsMain = true;
    public bool BuyUpper = true;
    public double Forecast, Scale = 1.0;
    public double LowerN, LowerA, LowerT, LowerC, UpperC, UpperT, UpperA, UpperN;
}

public sealed class LutGroup
{
    public string Name = "", WaitMode = "all", Detail = "";
    public int EventId, TimeoutMs;
    public bool MainBuy, MainSell;
    public List<LutItem> Items = new();
    public double? Started;
    public string? Outcome, Code;
    public Dictionary<string, Leg> Seen = new();       // canonical ID -> the latest figure
    public List<string> SeenOrder = new();
}

public sealed class Lut
{
    private static readonly Dictionary<string, int> Grades = new() { [""] = 0, ["notrade"] = 0, ["none"] = 0, ["c"] = 1, ["t"] = 2, ["a"] = 3, ["n"] = 4 };
    private static readonly string[] Letters = { "", "", "T", "A", "N" };
    public readonly List<LutGroup> Groups = new();
    private readonly Dictionary<string, double> coefficients = new();
    private readonly bool stopOnNoTrade, disabled;
    private readonly double fudgeEps = 1e-5;
    private readonly int confirmMainFrom = 1, confirmSecondaryFrom;

    private static double Number(JsonNode? node, double fallback = 0) => node == null ? fallback : node.GetValue<double>();
    private static bool Flag(JsonNode? node) => node != null && node.GetValue<bool>();
    private static string Text(JsonNode? node, string fallback = "") => node == null ? fallback : node.ToString();

    public Lut(JsonNode model)
    {
        var meta = model["meta"];
        var eventId = (int)Number(meta?["event_id"]);
        stopOnNoTrade = Flag(meta?["stop_on_no_trade"]);
        disabled = Flag(meta?["disabled"]);                 // a muted file decides nothing
        fudgeEps = Number(meta?["fudge_eps"], 1e-5);
        confirmMainFrom = Grades[Text(meta?["confirmation"]?["main_from"], "C").ToLowerInvariant()];
        confirmSecondaryFrom = Grades[Text(meta?["confirmation"]?["secondary_from"], "NoTrade").ToLowerInvariant()];
        if (model["coefficients"] is JsonObject factors)
            foreach (var (key, value) in factors) coefficients[key] = Number(value);

        var groups = (model["groups"] as JsonArray)?.ToList() ?? new List<JsonNode?>();
        if (groups.Count == 0 && model["items"] is JsonArray topItems)
        {
            // Old files list items at the top level: one group that waits for all of them.
            groups.Add(new JsonObject { ["name"] = "Items", ["timeout_ms"] = Number(meta?["collect_window_ms"]), ["items"] = topItems.DeepClone() });
        }
        foreach (var node in groups)
        {
            if (node == null) continue;
            var groupEvent = (int)Number(node["event_id"]);
            var group = new LutGroup
            {
                Name = Text(node["name"]), EventId = groupEvent != 0 ? groupEvent : eventId, TimeoutMs = (int)Number(node["timeout_ms"]),
                WaitMode = Text(node["wait_mode"], "all").ToLowerInvariant(),
            };
            foreach (var item in node["items"] as JsonArray ?? new JsonArray())
            {
                if (item == null) continue;
                var ids = Text(item["ids"] ?? item["id"]).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (ids.Count == 0) continue;
                var lower = item["thresholds"]?["lower"];
                var upper = item["thresholds"]?["upper"];
                group.Items.Add(new LutItem
                {
                    Ids = ids, Name = Text(item["name"]), Forecast = Number(item["forecast"]), Scale = Number(item["scale"], 1.0),
                    IsMain = Text(item["role"], "main").ToLowerInvariant() != "secondary",
                    BuyUpper = Text(item["buy_side"], "upper").ToLowerInvariant() != "lower",
                    LowerN = Number(lower?["N"]), LowerA = Number(lower?["A"]), LowerT = Number(lower?["T"]), LowerC = Number(lower?["C"]),
                    UpperC = Number(upper?["C"]), UpperT = Number(upper?["T"]), UpperA = Number(upper?["A"]), UpperN = Number(upper?["N"]),
                });
            }
            Groups.Add(group);
        }
    }

    /// <summary>One figure against its forecast: grade, direction and trade code.</summary>
    public Leg Grade(LutItem item, string rawId, double value)
    {
        var actual = value * item.Scale * (coefficients.TryGetValue(rawId, out var factor) ? factor : 1.0);   // scale and coefficient apply to the figure only
        var delta = actual - item.Forecast;
        // A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
        // point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
        var middle = (item.LowerC + item.UpperC) * 0.5;
        var d = delta + (delta < middle ? -fudgeEps : fudgeEps);
        var up = d >= item.UpperN ? 4 : d >= item.UpperA ? 3 : d >= item.UpperT ? 2 : d >= item.UpperC ? 1 : 0;
        var down = d <= item.LowerN ? 4 : d <= item.LowerA ? 3 : d <= item.LowerT ? 2 : d <= item.LowerC ? 1 : 0;
        int grade = 0;
        bool isBuy = true;
        if (item.BuyUpper) { if (up > 0) grade = up; else if (down > 0) { grade = down; isBuy = false; } }
        else if (down > 0) grade = down;
        else if (up > 0) { grade = up; isBuy = false; }
        var code = grade >= 2 ? (isBuy ? "Buy" : "Sell") + Letters[grade] : null;   // C never gives a trade code
        return new Leg(item.Ids[0], item.Name, item.IsMain, item.Forecast, actual, delta, grade, isBuy, code);
    }

    /// <summary>Feed one figure. Returns the groups this figure closed.</summary>
    public List<GroupResult> Submit(double atMs, string rawId, double value)
    {
        var closed = new List<GroupResult>();
        foreach (var group in Groups)
        {
            if (disabled) break;
            var item = group.Items.FirstOrDefault(i => i.Ids.Contains(rawId));
            if (group.Outcome != null || item == null) continue;
            if (group.Started != null && group.TimeoutMs > 0 && atMs > group.Started + group.TimeoutMs)
            {
                closed.Add(Finish(group, "Timeout"));        // the timer fired before this figure arrived
                continue;
            }
            if (group.Started == null && group.TimeoutMs > 0) group.Started = atMs;   // the timer starts with the first figure of the group
            var leg = Grade(item, rawId, value);
            if (!group.Seen.ContainsKey(leg.Id)) group.SeenOrder.Add(leg.Id);
            group.Seen[leg.Id] = leg;                        // a repeated figure replaces the earlier one
            if (leg.IsMain && leg.Grade >= 1)                // ... but a direction once shown is remembered
            {
                if (leg.IsBuy) group.MainBuy = true; else group.MainSell = true;
            }
            if (stopOnNoTrade && leg.Grade < (leg.IsMain ? confirmMainFrom : confirmSecondaryFrom))
            {
                closed.Add(Finish(group, "NoTrade", null, "below the confirmation grade"));
                continue;
            }
            var result = Decide(group);
            if (result != null) closed.Add(result);
        }
        return closed;
    }

    /// <summary>Call regularly. Closes every group whose timer has run out.</summary>
    public List<GroupResult> Tick(double atMs)
    {
        var closed = new List<GroupResult>();
        foreach (var group in Groups)
        {
            if (disabled) break;
            if (group.Outcome == null && group.Started != null && atMs > group.Started + group.TimeoutMs) closed.Add(Finish(group, "Timeout"));
        }
        return closed;
    }

    private GroupResult Finish(LutGroup group, string outcome, string? code = null, string detail = "")
    {
        group.Outcome = outcome; group.Code = code; group.Detail = detail;
        return new GroupResult(group.Name, group.EventId, outcome, code, detail);
    }

    private GroupResult? Decide(LutGroup group)
    {
        var seen = group.SeenOrder.Select(id => group.Seen[id]).ToList();
        var mains = seen.Where(leg => leg.IsMain).ToList();
        var needMain = group.Items.Count(item => item.IsMain);
        Leg? best = null;
        foreach (var leg in mains)
            if (leg.Code != null && (best == null || leg.Grade > best.Grade)) best = leg;
        if (group.MainBuy && group.MainSell) return Finish(group, "Conflict", null, "main items disagree");   // a C direction counts
        if (best != null)
        {
            foreach (var leg in seen)                        // a secondary item with a trade code against the main one
                if (!leg.IsMain && leg.Code != null && leg.IsBuy != best.IsBuy)
                    return Finish(group, "Conflict", null, $"{leg.Id}:{leg.Code} against main {best.Id}:{best.Code}");
            if (group.WaitMode == "prn" && best.Grade == 4) return Finish(group, "Trade", best.Code);   // PRN: N does not wait for the rest
            if (group.WaitMode == "pra" && best.Grade >= 3) return Finish(group, "Trade", best.Code);   // PRA: A or N does not wait
        }
        if (seen.Count == group.Items.Count) return best != null ? Finish(group, "Trade", best.Code) : Finish(group, "NoTrade");
        if (stopOnNoTrade && mains.Count == needMain && best == null) return Finish(group, "NoTrade", null, "no main item is tradable");
        return null;
    }

    /// <summary>One label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade.</summary>
    public string? Summary()
    {
        var trades = Groups.Where(g => g.Outcome == "Trade").Select(g => g.Code!).ToList();
        if (trades.Count > 0) return trades.OrderByDescending(code => "TAN".IndexOf(code[^1])).First();
        foreach (var outcome in new[] { "Conflict", "Timeout", "NoTrade" })
            if (Groups.Any(g => g.Outcome == outcome)) return outcome;
        return null;
    }

    public static string Show(double number) => number.ToString(CultureInfo.InvariantCulture);
}
