// Client of the ToxicTraders Raw Feed calendar API. Shared by the calendar-api and workflow examples.
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToxicTraders.RawFeed.Samples;

/// <summary>One scheduled release. Forecast and Previous are null when the value is missing: never treat that as zero.</summary>
public sealed record CalendarItem(
    [property: JsonPropertyName("scheduleId")] int ScheduleId,
    [property: JsonPropertyName("indicatorId")] uint IndicatorId,
    [property: JsonPropertyName("reportId")] string ReportId,
    [property: JsonPropertyName("country")] string Country,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("scheduledAtUtc")] DateTime ScheduledAtUtc,
    [property: JsonPropertyName("forecast")] double? Forecast,
    [property: JsonPropertyName("previous")] double? Previous,
    [property: JsonPropertyName("recordUpdatedAtUtc")] DateTime RecordUpdatedAtUtc);

/// <summary>The API answered with an error status. RetryAfter is the wait in seconds for 429.</summary>
public sealed class ApiException(int status, string message, string retryAfter = "") : Exception($"HTTP {status}: {message}")
{
    public int Status { get; } = status;
    public string RetryAfter { get; } = retryAfter;
}

public sealed class CalendarApi(string baseUrl) : IDisposable
{
    public const string DefaultUrl = "https://toxictraders.com";
    private readonly HttpClient http = new() { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Signs in and keeps the token for the next calls. The token travels in the Authorization header, never in a URL.</summary>
    public async Task LoginAsync(string email, string password)
    {
        using var response = await http.PostAsJsonAsync("api/Auth/login", new { email, password, rememberMe = false });
        var body = await ReadAsync(response);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    /// <summary>Scheduled releases with forecast and previous values. Dates are UTC, yyyy-MM-dd; all filters are optional.</summary>
    public async Task<List<CalendarItem>> FetchAsync(string? from = null, string? to = null, string? country = null, uint indicatorId = 0)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(from)) query.Add("from=" + Uri.EscapeDataString(from));
        if (!string.IsNullOrEmpty(to)) query.Add("to=" + Uri.EscapeDataString(to));
        if (!string.IsNullOrEmpty(country)) query.Add("country=" + Uri.EscapeDataString(country));
        if (indicatorId != 0) query.Add("indicatorId=" + indicatorId);
        using var response = await http.GetAsync("api/RawFeed/Calendar" + (query.Count > 0 ? "?" + string.Join("&", query) : ""));
        var body = await ReadAsync(response);
        return body.GetProperty("items").Deserialize<List<CalendarItem>>() ?? new();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode) return JsonDocument.Parse(text).RootElement.Clone();
        var message = response.ReasonPhrase ?? "";
        try
        {
            if (JsonDocument.Parse(text).RootElement.TryGetProperty("error", out var error)) message = error.GetString() ?? message;
        }
        catch (JsonException) { /* the error body is not JSON */ }
        var retryAfter = response.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() ?? "" : "";
        throw new ApiException((int)response.StatusCode, message, retryAfter);
    }

    public void Dispose() => http.Dispose();
}
