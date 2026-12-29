// LUT example (.NET 8 or later).
//
//     dotnet run -- --test ../tables/test-vectors.json            reproduce the shared scenarios
//     dotnet run -- --listen 5000 ../tables/example-release.json  decide on live UDP values
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ToxicTraders.RawFeed.Samples;

if (args.Length == 2 && args[0] == "--test")
{
    var data = JsonNode.Parse(File.ReadAllText(args[1]))!;
    var cases = data["cases"]!.AsArray();
    var failed = 0;
    foreach (var test in cases)
    {
        var lut = new Lut(data["tables"]![test!["table"]!.ToString()]!);
        foreach (var step in test["steps"]!.AsArray())
        {
            var at = step!["at_ms"]!.GetValue<double>();
            if (step["tick"] != null) lut.Tick(at);
            else lut.Submit(at, step["id"]!.ToString(), step["value"]!.GetValue<double>());
        }
        var expect = test["expect"]!.AsArray();
        var same = expect.Count == lut.Groups.Count && test["summary"]?.ToString() == lut.Summary();
        for (var i = 0; same && i < expect.Count; i++)
            same = expect[i]!["group"]!.ToString() == lut.Groups[i].Name && expect[i]!["outcome"]?.ToString() == lut.Groups[i].Outcome
                && expect[i]!["code"]?.ToString() == lut.Groups[i].Code;
        if (!same) failed++;
        Console.WriteLine($"{(same ? "PASS" : "FAIL")} {test["name"]}: {string.Join("; ", lut.Groups.Select(g => $"{g.Name}={g.Code ?? g.Outcome}"))} -> {lut.Summary()}");
    }
    Console.WriteLine($"{cases.Count - failed} of {cases.Count} scenarios passed");
    return failed > 0 ? 1 : 0;
}
if (args.Length == 3 && args[0] == "--listen" && int.TryParse(args[1], out var port))
{
    var model = JsonNode.Parse(File.ReadAllText(args[2]))!;
    var lut = new Lut(model);
    var clock = Stopwatch.StartNew();
    double? decidedAt = null;
    using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
    udp.Client.ReceiveTimeout = 20;             // wake up often enough to close a group on time
    Console.WriteLine($"listening on UDP port {port}");
    var from = new IPEndPoint(IPAddress.Any, 0);
    while (true)
    {
        var closed = lut.Tick(clock.Elapsed.TotalMilliseconds);
        try
        {
            var data = udp.Receive(ref from);
            if (data.Length == 12)
                closed.AddRange(lut.Submit(clock.Elapsed.TotalMilliseconds, BinaryPrimitives.ReadUInt32LittleEndian(data).ToString(),
                    BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4)))));
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.TimedOut) { }
        foreach (var result in closed)
        {
            var group = lut.Groups.First(g => g.Name == result.Group);
            foreach (var id in group.SeenOrder)
            {
                var leg = group.Seen[id];
                Console.WriteLine($"  {leg.Name}: actual {Lut.Show(leg.Actual)} forecast {Lut.Show(leg.Forecast)} grade {"-CTAN"[leg.Grade]} {(leg.IsBuy ? "buy" : "sell")}");
            }
            Console.WriteLine($"GROUP {result.Group} event {result.EventId}: {result.Code ?? result.Outcome}{(result.Detail == "" ? "" : $" ({result.Detail})")}");
            decidedAt = clock.Elapsed.TotalMilliseconds;
        }
        if (decidedAt != null && clock.Elapsed.TotalMilliseconds - decidedAt > 5000)
        {
            lut = new Lut(model);               // ready for the next release
            decidedAt = null;
        }
    }
}
Console.Error.WriteLine("usage: lut --test <test-vectors.json> | --listen <port> <lut.json>");
return 1;
