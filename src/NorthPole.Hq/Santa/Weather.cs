using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace NorthPole.Hq.Santa;

/// <summary>The weather somewhere right now, in words for Santa and in a few characters for the station board.</summary>
/// <param name="Place">"the North Pole", or the home's name.</param>
public sealed record WeatherNow(string Place, double TemperatureC, string Words, string Short, double WindKmh)
{
    /// <summary>"minus 27 degrees and snowing", for the ear.</summary>
    public string Spoken =>
        $"{(Math.Round(TemperatureC) < 0 ? "minus " : "")}{Math.Abs(Math.Round(TemperatureC)):0} degrees and {Words}" +
        (WindKmh >= 30 ? ", with a strong wind" : WindKmh >= 15 ? ", with a breeze" : "");

    /// <summary>"-27C Snowing", for the board's second line.</summary>
    public string Board => $"{Math.Round(TemperatureC).ToString("0", CultureInfo.InvariantCulture)}C {Short}";
}

/// <summary>Home, for the weather report: what Santa calls it, where it is, and where Open-Meteo found it.</summary>
public sealed record HomePlace(string Name, double Latitude, double Longitude, string? Region = null, string? Country = null)
{
    /// <summary>"Kraków, Lesser Poland, Poland", for the dashboard.</summary>
    public string Label => string.Join(", ", new[] { Name, Region, Country }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct());
}

/// <summary>
/// Santa's weather report: the real weather at the North Pole, and at home, from Open-Meteo (open-meteo.com: free, with
/// no key or account). Home is the town typed on the dashboard, found by Open-Meteo's place search, or else the one in
/// <see cref="WeatherOptions"/>. Each place is asked at most every half hour.
/// </summary>
public sealed class Weather(HttpClient http, IOptions<HqOptions> options, ILogger<Weather> log)
{
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    readonly WeatherOptions _o = options.Value.Surprises.Weather;
    readonly Dictionary<string, (WeatherNow Now, DateTimeOffset At)> _cache = [];
    readonly SemaphoreSlim _one = new(1, 1);

    public bool Enabled => _o.Enabled;

    /// <summary>The home the settings name, if they do; the dashboard's town takes its place.</summary>
    public HomePlace? SettingsHome =>
        _o is { HomeName: { Length: > 0 } name, HomeLatitude: { } latitude, HomeLongitude: { } longitude }
            ? new HomePlace(name, latitude, longitude)
            : null;

    /// <summary>The North Pole's weather now; null if Open-Meteo can't be reached.</summary>
    public Task<WeatherNow?> NorthPoleAsync(CancellationToken ct) => NowAsync("the North Pole", 90, 0, ct);

    /// <summary>Home's weather now; null with no home, or if Open-Meteo can't be reached.</summary>
    public Task<WeatherNow?> HomeAsync(HomePlace? home, CancellationToken ct) =>
        home is null ? Task.FromResult<WeatherNow?>(null) : NowAsync(home.Name, home.Latitude, home.Longitude, ct);

    /// <summary>
    /// Finds a town with Open-Meteo's place search (from GeoNames), the best match first. Null if there's no such place;
    /// throws <see cref="HttpRequestException"/> when the search can't be reached.
    /// </summary>
    public async Task<HomePlace?> FindAsync(string town, CancellationToken ct)
    {
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" +
            Uri.EscapeDataString(town.Trim());
        var reply = await http.GetFromJsonAsync<Found>(url, ct);
        return reply?.Results?.FirstOrDefault() is { } r
            ? new HomePlace(r.Name, r.Latitude, r.Longitude, r.Region, r.Country)
            : null;
    }

    async Task<WeatherNow?> NowAsync(string place, double latitude, double longitude, CancellationToken ct)
    {
        if (!_o.Enabled) return null;
        await _one.WaitAsync(ct);
        try
        {
            var key = $"{place}@{latitude.ToString("0.##", CultureInfo.InvariantCulture)},{longitude.ToString("0.##", CultureInfo.InvariantCulture)}";
            if (_cache.TryGetValue(key, out var cached) && DateTimeOffset.Now - cached.At < Fresh) return cached.Now;
            var url = "https://api.open-meteo.com/v1/forecast" +
                $"?latitude={latitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
                $"&longitude={longitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
                "&current=temperature_2m,weather_code,wind_speed_10m&wind_speed_unit=kmh&timezone=GMT";
            var reply = await http.GetFromJsonAsync<Reply>(url, ct);
            if (reply?.Current is not { } c) return null;
            var (words, brief) = Describe(c.WeatherCode);
            var now = new WeatherNow(place, c.Temperature, words, brief, c.WindSpeed);
            _cache[key] = (now, DateTimeOffset.Now);
            log.LogInformation("Weather at {Place}: {Spoken}", place, now.Spoken);
            return now;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            log.LogInformation("No weather for {Place} just now: {Message}", place, ex.Message);
            return _cache.Where(c => c.Key.StartsWith(place + "@", StringComparison.Ordinal)).Select(c => c.Value.Now).FirstOrDefault();
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The WMO weather code Open-Meteo gives, in words for Santa and for the board.</summary>
    static (string Words, string Short) Describe(int code) => code switch
    {
        0 => ("clear", "Clear"),
        1 => ("mostly clear", "Mostly clear"),
        2 => ("partly cloudy", "Some cloud"),
        3 => ("cloudy", "Cloudy"),
        45 or 48 => ("foggy", "Foggy"),
        >= 51 and <= 57 => ("drizzly", "Drizzle"),
        >= 61 and <= 67 => ("raining", "Rain"),
        >= 71 and <= 77 => ("snowing", "Snowing"),
        >= 80 and <= 82 => ("showery", "Showers"),
        85 or 86 => ("snowing in flurries", "Snow showers"),
        >= 95 => ("stormy", "Storms"),
        _ => ("wintry", "Wintry"),
    };

    sealed record Reply([property: JsonPropertyName("current")] Current? Current);

    sealed record Found([property: JsonPropertyName("results")] List<Place>? Results);

    sealed record Place(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("latitude")] double Latitude,
        [property: JsonPropertyName("longitude")] double Longitude,
        [property: JsonPropertyName("admin1")] string? Region,
        [property: JsonPropertyName("country")] string? Country);

    sealed record Current(
        [property: JsonPropertyName("temperature_2m")] double Temperature,
        [property: JsonPropertyName("weather_code")] int WeatherCode,
        [property: JsonPropertyName("wind_speed_10m")] double WindSpeed);
}
