using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace NorthPole.Hq.House;

/// <summary>What a house device is, as far as the house lights care.</summary>
public enum DeviceKind
{
    /// <summary>A smart plug: on or off.</summary>
    Plug,
    /// <summary>A lamp that takes colours, warm-to-cool whites and a level.</summary>
    Colour,
    /// <summary>A lamp that takes warm-to-cool whites and a level.</summary>
    White,
    /// <summary>A lamp that takes a level only.</summary>
    Dimmable,
}

/// <summary>
/// How a device looks: on or off, and for a lamp its level (1 to 100) with either a colour (<paramref name="Hue"/> 0 to
/// 360 and <paramref name="Saturation"/> 0 to 1) or a white (<paramref name="Kelvin"/>). Null parts are the lamp's own.
/// </summary>
public sealed record Look(bool On, int? Level = null, double? Hue = null, double? Saturation = null, int? Kelvin = null)
{
    public bool Coloured => Hue is not null;
}

/// <summary>A lamp or plug on the hub, as it was last read.</summary>
public sealed record HubDevice(string Id, string Name, string? Room, DeviceKind Kind, bool Reachable, Look Look)
{
    public bool IsLamp => Kind != DeviceKind.Plug;
}

/// <summary>
/// The IKEA DIRIGERA hub's local API: HTTPS on port 8443, with the bearer token from pairing. The hub signs its own
/// certificate, so HQ checks it against the fingerprint in the settings instead of a certificate authority. Every call
/// gives up after 2 seconds, so the hub can never hold anything up for long.
/// </summary>
public sealed class DirigeraHub : IDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    readonly HouseOptions _o;
    readonly ILogger<DirigeraHub> _log;
    readonly HttpClient? _http;
    readonly string? _pin;
    readonly Lock _lock = new();
    string? _problem, _seen;
    DateTimeOffset? _lastOk, _lastTry;

    public DirigeraHub(IOptions<HqOptions> options, ILogger<DirigeraHub> log)
    {
        (_o, _log) = (options.Value.House, log);
        if (!_o.Configured) return;
        _pin = _o.CertificateSha256?.Replace(":", "").Trim().ToUpperInvariant();
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = Patience,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(50),
            SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && Trusted(certificate.GetRawCertData()) },
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{_o.Hub!.Trim()}:8443/v1/"),
            Timeout = Patience,
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _o.Token!.Trim());
    }

    /// <summary>Whether HQ has a hub and a token to talk to it with.</summary>
    public bool Configured => _http is not null;

    /// <summary>The hub's address from the settings.</summary>
    public string? Address => _o.Hub?.Trim();

    /// <summary>Why the last call to the hub failed, until one works.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock) return _problem;
        }
    }

    /// <summary>When the hub last answered.</summary>
    public DateTimeOffset? LastOk
    {
        get
        {
            lock (_lock) return _lastOk;
        }
    }

    /// <summary>When HQ last tried the hub, answered or not.</summary>
    public DateTimeOffset? LastTry
    {
        get
        {
            lock (_lock) return _lastTry;
        }
    }

    bool Trusted(byte[] certificate)
    {
        var seen = Convert.ToHexString(SHA256.HashData(certificate));
        if (!string.IsNullOrEmpty(_pin) && seen == _pin) return true;
        lock (_lock) _seen = seen;
        return false;
    }

    /// <summary>The hub's lamps and plugs, in their rooms; null when it doesn't answer (<see cref="Problem"/> says why).</summary>
    public async Task<IReadOnlyList<HubDevice>?> DevicesAsync(CancellationToken ct)
    {
        if (_http is null) return null;
        try
        {
            using var response = await _http.GetAsync("devices", ct);
            if (!await OkAsync(response, "read its devices", ct)) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            var devices = json.RootElement.EnumerateArray().Select(Read).OfType<HubDevice>()
                .OrderBy(d => d.Room ?? "~", StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Worked();
            return devices;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException
                                       && !ct.IsCancellationRequested)
        {
            Failed("read its devices", ex);
            return null;
        }
    }

    /// <summary>
    /// Sends one change to a device, such as <c>{ isOn = true }</c>. True when the hub took it. The hub ignores a lamp's
    /// colour and level while it's off, so a lamp goes on before its colour, and gets its colour back before it goes off.
    /// </summary>
    public async Task<bool> SetAsync(string id, object attributes, CancellationToken ct)
    {
        if (_http is null) return false;
        try
        {
            var body = JsonSerializer.Serialize(new[] { new { attributes } });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PatchAsync($"devices/{Uri.EscapeDataString(id)}", content, ct);
            if (!await OkAsync(response, "change a device", ct)) return false;
            Worked();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Failed("change a device", ex);
            return false;
        }
    }

    async Task<bool> OkAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return true;
        var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
        var why = (int)response.StatusCode == 401
            ? "the hub turned the token down (401): pair again and put the new token in hq.env"
            : $"the hub answered {(int)response.StatusCode} {response.ReasonPhrase}{(text.Length > 0 ? $": {text[..Math.Min(text.Length, 120)]}" : "")}";
        Note(what, why);
        return false;
    }

    void Worked()
    {
        string? was;
        lock (_lock)
        {
            was = _problem;
            (_problem, _lastOk, _lastTry) = (null, DateTimeOffset.Now, DateTimeOffset.Now);
        }
        if (was is not null) _log.LogInformation("The house hub at {Hub} answers again", Address);
    }

    void Failed(string what, Exception ex)
    {
        string? seen;
        lock (_lock) seen = _seen;
        var why = ex is OperationCanceledException ? $"no answer from {Address} in {Patience.TotalSeconds:0} s"
            : seen is not null && seen != _pin
                ? string.IsNullOrEmpty(_pin)
                    ? $"no CertificateSha256 in the settings; the hub at {Address} shows {seen}"
                    : $"the certificate at {Address} isn't the hub's: it shows {seen}, not the one in the settings"
            : ex.InnerException?.Message ?? ex.Message;
        Note(what, why);
    }

    /// <summary>Keeps why the hub failed; the log hears of it once, until the reason changes or the hub answers again.</summary>
    void Note(string what, string why)
    {
        string? was;
        lock (_lock)
        {
            was = _problem;
            (_problem, _lastTry) = (why, DateTimeOffset.Now);
        }
        if (was != why) _log.LogWarning("The house hub couldn't {What}: {Why}", what, why);
    }

    /// <summary>A lamp or plug from the hub's list; null for everything else (remotes, sensors, the hub itself).</summary>
    static HubDevice? Read(JsonElement d)
    {
        var type = Str(d, "type");
        if (type is not ("light" or "outlet") || d.TryGetProperty("isHidden", out var hidden) && hidden.ValueKind == JsonValueKind.True)
            return null;
        if (Str(d, "id") is not { } id || !d.TryGetProperty("attributes", out var a)) return null;
        var receives = d.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("canReceive", out var can)
            ? can.EnumerateArray().Select(c => c.GetString()).OfType<string>().ToHashSet()
            : [];
        var kind = type == "outlet" ? DeviceKind.Plug
            : receives.Contains("colorHue") ? DeviceKind.Colour
            : receives.Contains("colorTemperature") ? DeviceKind.White
            : DeviceKind.Dimmable;
        var on = a.TryGetProperty("isOn", out var isOn) && isOn.ValueKind == JsonValueKind.True;
        Look look;
        if (kind == DeviceKind.Plug) look = new Look(on);
        else
        {
            var level = Num(a, "lightLevel") is { } l ? (int)Math.Round(l) : (int?)null;
            var colour = kind == DeviceKind.Colour && Str(a, "colorMode") == "color";
            look = colour
                ? new Look(on, level, Num(a, "colorHue"), Math.Clamp(Num(a, "colorSaturation") ?? 1, 0, 1))
                : new Look(on, level, Kelvin: kind == DeviceKind.Dimmable ? null : Num(a, "colorTemperature") is { } k ? (int)k : null);
        }
        var name = Str(a, "customName") is { Length: > 0 } custom ? custom : Str(a, "model") ?? id;
        var room = d.TryGetProperty("room", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "name") : null;
        var reachable = d.TryGetProperty("isReachable", out var reach) && reach.ValueKind == JsonValueKind.True;
        return new HubDevice(id, name, room, kind, reachable, look);
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public void Dispose() => _http?.Dispose();
}
