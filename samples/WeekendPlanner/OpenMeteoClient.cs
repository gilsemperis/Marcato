using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WeekendPlanner;

/// <summary>
/// The three-day forecast summary for one city, as returned by Open-Meteo.
/// </summary>
/// <param name="City">Resolved city name (Open-Meteo's canonical spelling).</param>
/// <param name="Country">Country the city was geocoded to.</param>
/// <param name="AvgHighC">Mean of the daily high temperatures over the forecast window, °C.</param>
/// <param name="AvgRainPct">Mean daily max precipitation probability over the window, 0–100.</param>
public sealed record CityForecast(string City, string Country, double AvgHighC, int AvgRainPct);

/// <summary>
/// A tiny client over the free, key-less Open-Meteo APIs. Two calls per city:
/// geocode the name to a lat/lon, then pull the daily forecast.
///
/// The single shared <see cref="HttpClient"/> is safe to hit concurrently — which is the whole
/// point of this sample: the workflow fans out one <see cref="GetForecastAsync"/> per candidate
/// city and the engine runs them in parallel.
/// </summary>
public sealed class OpenMeteoClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private const string GeocodeUrl =
        "https://geocoding-api.open-meteo.com/v1/search?name={0}&count=1&language=en&format=json";

    private const string ForecastUrl =
        "https://api.open-meteo.com/v1/forecast?latitude={0}&longitude={1}" +
        "&daily=temperature_2m_max,precipitation_probability_max&forecast_days=3&timezone=auto";

    public async Task<CityForecast> GetForecastAsync(string city, CancellationToken ct = default)
    {
        var (lat, lon, name, country) = await GeocodeAsync(city, ct);

        var url = string.Format(CultureInfo.InvariantCulture, ForecastUrl, lat, lon);
        using var doc = await GetJsonAsync(url, ct);
        var daily = doc.RootElement.GetProperty("daily");

        var highs = daily.GetProperty("temperature_2m_max")
            .EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Number)
            .Select(e => e.GetDouble())
            .ToArray();

        var rains = daily.GetProperty("precipitation_probability_max")
            .EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.Number ? e.GetInt32() : 0)
            .ToArray();

        var avgHigh = highs.Length > 0 ? Math.Round(highs.Average(), 1) : 0;
        var avgRain = rains.Length > 0 ? (int)Math.Round(rains.Average()) : 0;

        return new CityForecast(name, country, avgHigh, avgRain);
    }

    private static async Task<(double Lat, double Lon, string Name, string Country)> GeocodeAsync(
        string city, CancellationToken ct)
    {
        var url = string.Format(CultureInfo.InvariantCulture, GeocodeUrl, Uri.EscapeDataString(city));
        using var doc = await GetJsonAsync(url, ct);

        if (!doc.RootElement.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            throw new InvalidOperationException($"No geocoding result for '{city}'.");

        var first = results[0];
        return (
            first.GetProperty("latitude").GetDouble(),
            first.GetProperty("longitude").GetDouble(),
            first.TryGetProperty("name", out var n) ? n.GetString() ?? city : city,
            first.TryGetProperty("country", out var c) ? c.GetString() ?? "" : "");
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }
}
