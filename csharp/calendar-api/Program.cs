// ToxicTraders Raw Feed calendar API example (.NET 8 or later).
//
// Signs in, reads the releases of the coming days with their forecast and previous values, and prints them.
// The account e-mail and password come from the environment, never from the command line:
//
//     TOXICTRADERS_EMAIL      your account e-mail
//     TOXICTRADERS_PASSWORD   your account password
//     TOXICTRADERS_API        optional base URL; default https://toxictraders.com
//                             (http://127.0.0.1:8080 for the simulator's mock API)
//
//     dotnet run                 all countries, today and the next six days
//     dotnet run -- US           one country
using System.Globalization;
using ToxicTraders.RawFeed.Samples;

var email = Environment.GetEnvironmentVariable("TOXICTRADERS_EMAIL");
var password = Environment.GetEnvironmentVariable("TOXICTRADERS_PASSWORD");
if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment");
    return 1;
}
// A missing forecast is null, never zero: show it as "none" and do not calculate with it.
static string TextOrNone(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "none";

using var api = new CalendarApi(Environment.GetEnvironmentVariable("TOXICTRADERS_API") ?? CalendarApi.DefaultUrl);
List<CalendarItem> items;
try
{
    await api.LoginAsync(email, password);
    items = await api.FetchAsync(country: args.Length > 0 ? args[0] : null);
}
catch (ApiException error)
{
    var hint = error.Status switch
    {
        401 => "sign in again",
        403 => "this account has no active Raw Feed term",
        429 => $"rate limit, retry after {(error.RetryAfter == "" ? "?" : error.RetryAfter)} s",
        503 => "not available now, retry later",
        _ => "",
    };
    Console.Error.WriteLine(error.Message + (hint == "" ? "" : $" ({hint})"));
    return 1;
}
foreach (var item in items.OrderBy(i => i.ScheduledAtUtc).ThenBy(i => i.IndicatorId))
    Console.WriteLine($"{item.ScheduledAtUtc.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ} {item.Country} id={item.IndicatorId} forecast={TextOrNone(item.Forecast)} previous={TextOrNone(item.Previous)} {item.Title}");
Console.WriteLine($"{items.Count} releases");
return 0;
