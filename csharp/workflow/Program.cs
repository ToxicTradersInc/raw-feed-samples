// ToxicTraders Raw Feed end-to-end example (.NET 8 or later).
//
// The whole path of a client: read forecasts from the calendar API, receive release values over UDP, pair
// each value with its release, calculate the surprise, write a log, and watch the heartbeat of every
// sending location.
//
//     TOXICTRADERS_EMAIL, TOXICTRADERS_PASSWORD, TOXICTRADERS_API   as in the calendar-api example
//
//     dotnet run -- 5000                    listen on UDP port 5000
//     dotnet run -- 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
//
// Values are appended to values.csv in the current directory.
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using ToxicTraders.RawFeed.Samples;

const uint Heartbeat = 2000000001;
const uint ReservedFirst = 2000000000, ReservedLast = 2000999999;
var duplicateWindow = TimeSpan.FromSeconds(60);      // the same value again is a duplicate
var calendarRefresh = TimeSpan.FromSeconds(60);      // forecasts change and releases are rescheduled
var matchWindow = TimeSpan.FromHours(6);             // a value belongs to the release of its indicator scheduled within six hours of arrival
const int HeartbeatMisses = 3;                       // warn after this many heartbeat intervals without a heartbeat
var heartbeatMinSilence = TimeSpan.FromSeconds(3);   // ... but never sooner than this

static string Stamp(DateTime moment) => moment.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
static string Number(double? value) => value is null ? "none" : Math.Round(value.Value, 6).ToString(CultureInfo.InvariantCulture);
static string CsvField(string text) => text.IndexOfAny(new[] { '"', ',', '\n' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";

var email = Environment.GetEnvironmentVariable("TOXICTRADERS_EMAIL");
var password = Environment.GetEnvironmentVariable("TOXICTRADERS_PASSWORD");
if (args.Length < 1 || !int.TryParse(args[0], out var port))
{
    Console.Error.WriteLine("usage: workflow <port> [allowed sender IPv4 ...]");
    return 1;
}
if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment");
    return 1;
}
var allowed = args.Skip(1).ToHashSet();
var baseUrl = Environment.GetEnvironmentVariable("TOXICTRADERS_API") ?? CalendarApi.DefaultUrl;

// Forecast and previous value per indicator, read again every minute.
CalendarApi? api = null;
var byIndicator = new Dictionary<uint, List<CalendarItem>>();
var calendarReadAt = DateTime.MinValue;
async Task RefreshCalendarAsync(DateTime now)
{
    if (now - calendarReadAt < calendarRefresh) return;
    calendarReadAt = now;   // a failed read is retried at the next interval, not in a tight loop
    try
    {
        if (api == null)
        {
            api = new CalendarApi(baseUrl);
            await api.LoginAsync(email, password);
        }
        var items = await api.FetchAsync();
        byIndicator = items.GroupBy(i => i.IndicatorId).ToDictionary(g => g.Key, g => g.ToList());
        Console.WriteLine($"{Stamp(now)} calendar: {items.Count} releases");
    }
    catch (Exception error) when (error is ApiException or HttpRequestException or TaskCanceledException)
    {
        if (error is ApiException { Status: 401 }) { api?.Dispose(); api = null; }   // the token expired: sign in again at the next refresh
        Console.WriteLine($"{Stamp(now)} calendar not read: {error.Message}");
    }
}
// The release of this indicator scheduled closest to now. Match by indicator AND time, not by indicator alone.
CalendarItem? ReleaseFor(uint indicatorId, DateTime now) => byIndicator.TryGetValue(indicatorId, out var items)
    ? items.Where(i => (i.ScheduledAtUtc.ToUniversalTime() - now).Duration() <= matchWindow)
        .OrderBy(i => (i.ScheduledAtUtc.ToUniversalTime() - now).Duration()).FirstOrDefault()
    : null;

// Warns when a sending location that was sending heartbeats goes silent, and says when it is back.
var lastBeat = new Dictionary<string, DateTime>();
var interval = new Dictionary<string, TimeSpan>();
var silent = new HashSet<string>();
void Beat(string sender, DateTime now)
{
    if (lastBeat.TryGetValue(sender, out var last))
    {
        var gap = now - last;
        interval[sender] = interval.TryGetValue(sender, out var known) && known < gap ? known : gap;
    }
    if (silent.Remove(sender)) Console.WriteLine($"{Stamp(now)} heartbeat from {sender} is back");
    lastBeat[sender] = now;
}
void CheckHeartbeats(DateTime now)
{
    foreach (var (sender, last) in lastBeat)
    {
        if (silent.Contains(sender) || !interval.TryGetValue(sender, out var known)) continue;
        var limit = known * HeartbeatMisses > heartbeatMinSilence ? known * HeartbeatMisses : heartbeatMinSilence;
        if (now - last <= limit) continue;
        silent.Add(sender);
        Console.WriteLine($"{Stamp(now)} WARNING no heartbeat from {sender} for {(now - last).TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s");
    }
}

var seen = new Dictionary<(uint Id, long Bits), DateTime>();   // first copy of each value
var newFile = !File.Exists("values.csv");
using var log = new StreamWriter("values.csv", append: true) { AutoFlush = true };
if (newFile) log.WriteLine("arrival_utc,sender,indicator_id,value,forecast,previous,surprise,title");
using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
udp.Client.ReceiveTimeout = 1000;   // wake up every second for the calendar refresh and the heartbeat check
Console.WriteLine($"listening on UDP port {port}");
var from = new IPEndPoint(IPAddress.Any, 0);

while (true)
{
    await RefreshCalendarAsync(DateTime.UtcNow);
    CheckHeartbeats(DateTime.UtcNow);
    byte[] data;
    try { data = udp.Receive(ref from); }
    catch (SocketException error) when (error.SocketErrorCode == SocketError.TimedOut) { continue; }
    var now = DateTime.UtcNow;      // take the arrival time first, before any other work
    var sender = from.Address.ToString();
    if (data.Length != 12 || (allowed.Count > 0 && !allowed.Contains(sender))) continue;
    uint indicatorId = BinaryPrimitives.ReadUInt32LittleEndian(data);
    long bits = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4));
    double value = BitConverter.Int64BitsToDouble(bits);
    if (indicatorId == Heartbeat) { Beat(sender, now); continue; }
    if (indicatorId >= ReservedFirst && indicatorId <= ReservedLast) continue;   // test messages and sample releases are not release values

    if (seen.TryGetValue((indicatorId, bits), out var first) && now - first < duplicateWindow)
    {
        Console.WriteLine($"{Stamp(now)} duplicate id={indicatorId} value={Number(value)} from {sender}");
        continue;
    }
    seen[(indicatorId, bits)] = now;

    var release = ReleaseFor(indicatorId, now);
    // No forecast means no surprise. Never replace a missing forecast with zero or with the previous value.
    double? surprise = release?.Forecast is { } forecast ? value - forecast : null;
    var title = release?.Title ?? "";
    Console.WriteLine($"{Stamp(now)} value id={indicatorId} value={Number(value)} forecast={Number(release?.Forecast)} surprise={Number(surprise)} from {sender} {title}".TrimEnd());
    string Blank(double? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "";
    log.WriteLine(string.Join(",", now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), sender, indicatorId,
        value.ToString(CultureInfo.InvariantCulture), Blank(release?.Forecast), Blank(release?.Previous),
        surprise is null ? "" : Number(surprise), CsvField(title)));
    // Your decision logic goes here: you now have the value, its forecast and the surprise.
}
