// ToxicTraders Raw Feed receiver example (.NET 8 or later).
//
//     dotnet run -- 5000                    listen on UDP port 5000
//     dotnet run -- 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

const uint Heartbeat = 2000000001;                               // value: Unix time of sending, in seconds
const uint TestMessage = 2000000002;                             // value: the test number shown in your account
const uint SampleFirst = 2000000101, SampleLast = 2000000104;    // sample release of the integration test
const uint ReservedFirst = 2000000000, ReservedLast = 2000999999;
var duplicateWindow = TimeSpan.FromSeconds(60);                  // the same value again is a duplicate

// Your logic goes here. Called once per release value; duplicates never reach it.
static void OnValue(uint indicatorId, double value) { }

if (args.Length < 1 || !int.TryParse(args[0], out var port))
{
    Console.Error.WriteLine("usage: receiver <port> [allowed sender IPv4 ...]");
    return 1;
}
var allowed = args.Skip(1).ToHashSet();
var seen = new Dictionary<(uint Id, long Bits), DateTime>();    // first copy of each value
using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
Console.WriteLine($"listening on UDP port {port}");
var from = new IPEndPoint(IPAddress.Any, 0);

while (true)
{
    byte[] data = udp.Receive(ref from);
    var now = DateTime.UtcNow;
    var sender = from.Address.ToString();
    if (data.Length != 12 || (allowed.Count > 0 && !allowed.Contains(sender))) continue;   // not a feed message, or not from an agreed sender
    uint indicatorId = BinaryPrimitives.ReadUInt32LittleEndian(data);
    long bits = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4));
    double value = BitConverter.Int64BitsToDouble(bits);

    string kind;
    if (indicatorId == Heartbeat)
    {
        var delayMs = ((now - DateTime.UnixEpoch).TotalSeconds - value) * 1000;
        kind = "heartbeat delay_ms=" + delayMs.ToString("F1", CultureInfo.InvariantCulture);
    }
    else if (indicatorId == TestMessage) kind = "test";
    else if (indicatorId >= SampleFirst && indicatorId <= SampleLast) kind = "sample";
    else if (indicatorId >= ReservedFirst && indicatorId <= ReservedLast) kind = "reserved";
    else if (seen.TryGetValue((indicatorId, bits), out var first) && now - first < duplicateWindow) kind = "duplicate";
    else
    {
        seen[(indicatorId, bits)] = now;
        kind = "value";
        OnValue(indicatorId, value);
    }
    Console.WriteLine($"{now:HH:mm:ss.fff} {sender} {kind} id={indicatorId} value={value.ToString(CultureInfo.InvariantCulture)}");
}
