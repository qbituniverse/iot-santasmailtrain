using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Santa;

namespace NorthPole.Hq.House;

/// <summary>What a device does while a run is on, as the elves chose it on the dashboard.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RunPart>))]
public enum RunPart
{
    /// <summary>The run leaves it alone.</summary>
    Leave,
    /// <summary>On for the run.</summary>
    On,
    /// <summary>Off for the run.</summary>
    Off,
    /// <summary>On for the run, green from the mailbox on and red at the North Pole. Colour lamps only.</summary>
    Colours,
}

/// <summary>Whether HQ may use a device, and what it does on a run.</summary>
public sealed record DeviceChoice(bool Allowed, RunPart Run = RunPart.Leave);

/// <summary>
/// The house joins in: the lamps and plugs the elves allowed on the dashboard play along with the mail train.
/// <list type="bullet">
/// <item>A run (a letter, an Elf Cipher card, a test run; a dry run's too, but no spins, quiz laps or Reset train): as
/// its routine starts at the mailbox, with the letter loading and the greeting, each device does its run part, the
/// colour lamps green until the North Pole and red there. A minute after the train is home, everything goes back to how
/// it was before.</item>
/// <item>While Santa speaks, the lamps that are on dim to a warm 40% (keeping a run's colours), then go back.</item>
/// <item>Ask Santa may switch them on or off and give the lamps Christmas colours, until "back to normal" or half an
/// hour.</item>
/// </list>
/// Only while the station is awake and the dashboard's House joins in switch is on. One loop here talks to the hub,
/// one call at a time, so nothing else ever waits for it: a hub that doesn't answer is left alone a while and tried again.
/// </summary>
public sealed class HouseLights : BackgroundService
{
    static readonly Look Green = new(true, Hue: 120, Saturation: 1);
    static readonly Look Red = new(true, Hue: 0, Saturation: 1);
    static readonly Look Gold = new(true, Hue: 38, Saturation: 0.85);
    static readonly TimeSpan HubRest = TimeSpan.FromSeconds(30); // after the hub fails, before it's tried again
    static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(30); // a scene the hub never takes is dropped after this
    static readonly TimeSpan SantaQuiet = TimeSpan.FromSeconds(4); // between his sentences, the lamps stay dimmed
    static readonly TimeSpan LongestRun = TimeSpan.FromMinutes(15); // a run that never says it's home ends after this
    static readonly TimeSpan FreshEnough = TimeSpan.FromSeconds(10); // the dashboard's device list, before it's read again

    readonly HouseOptions _o;
    readonly DirigeraHub _hub;
    readonly MailTrainClient _train;
    readonly StationSpeaker _speaker;
    readonly SleepMode _sleep;
    readonly ILogger<HouseLights> _log;
    readonly string _file;
    readonly Lock _lock = new();
    readonly SemaphoreSlim _oneCall = new(1, 1); // one call to the hub at a time
    readonly SemaphoreSlim _wake = new(0);

    Saved? _saved;
    IReadOnlyList<HubDevice> _devices = [];
    long? _readAt; // a Stopwatch timestamp: when the device list was read

    // The scene: how the allowed devices looked when it began, what HQ has told each since, and the parts playing now.
    Dictionary<string, (DeviceKind Kind, Look Look)>? _before;
    readonly Dictionary<string, Look> _told = [];
    Run? _run;
    bool _santa;
    int _speaking;
    long _quietAt;
    Dictionary<string, Look>? _chat;
    DateTimeOffset _chatUntil;
    DateTimeOffset _restUntil; // the hub failed: leave it alone till then
    DateTimeOffset? _failingSince; // the first of the hub's failures in a row in a scene

    sealed record Run(Guid Id, bool AtNorthPole, DateTimeOffset Touched, DateTimeOffset? EndAt = null, bool Trial = false);

    public HouseLights(IOptions<HqOptions> options, DirigeraHub hub, MailTrainClient train, StationSpeaker speaker,
        SleepMode sleep, ILogger<HouseLights> log)
    {
        (_o, _hub, _train, _speaker, _sleep, _log) = (options.Value.House, hub, train, speaker, sleep, log);
        _file = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "house.json");
    }

    Saved Settings
    {
        get
        {
            lock (_lock) return _saved ??= Load();
        }
    }

    /// <summary>The house joins in now: a hub to talk to, the dashboard's switch on, and the station awake.</summary>
    public bool Joining => _hub.Configured && Settings.On && !_sleep.Asleep;

    DeviceChoice Choice(string id) => Settings.Devices?.GetValueOrDefault(id) ?? new DeviceChoice(false);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_hub.Configured)
        {
            _log.LogInformation("No house hub (House:Hub and House:Token): the house lights don't join in");
            return;
        }
        _train.RunProgress += OnRun;
        _speaker.SantaSpeaking += OnSantaSpeaking;
        _sleep.Changed += asleep =>
        {
            if (asleep) Drop("sleep mode began");
        };

        if (await ReadAsync(stoppingToken) is { } devices)
            _log.LogInformation("The house hub at {Hub} answered: {Count} lamps and plugs, {Allowed} of them allowed",
                _hub.Address, devices.Count, devices.Count(d => Choice(d.Id).Allowed));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
                await StepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "The house lights stumbled");
            }
        }
    }

    void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    // ---- What starts and ends the scene's parts ----------------------------------------------------------------------

    void OnRun(MailProgress p)
    {
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            switch (p.Stage)
            {
                // The lights start with the routine at the mailbox, as the letter loads and the greeting plays; Departed
                // catches a run they missed there. Reset train never loads or departs, and spins and quiz laps are left out.
                case MailStage.Loading or MailStage.Departed when !_train.IsLap(p.WishId) && Joining:
                    if (_run?.Id != p.WishId)
                        _log.LogInformation("The house joins the run: {Where}",
                            p.Stage == MailStage.Loading ? "the letter is loading at the mailbox" : "the train is on its way");
                    _run = new Run(p.WishId, false, now);
                    break;
                case MailStage.Arrived when _run?.Id == p.WishId:
                    _run = _run with { AtNorthPole = true, Touched = now };
                    break;
                case MailStage.Returning when _run?.Id == p.WishId:
                    _run = _run with { AtNorthPole = false, Touched = now };
                    break;
                case MailStage.Home or MailStage.Failed when _run?.Id == p.WishId && _run.EndAt is null:
                    _run = _run with { Touched = now, EndAt = now.AddSeconds(Math.Max(0, _o.RestoreAfterSeconds)) };
                    break;
                default:
                    return;
            }
        }
        Wake();
    }

    void OnSantaSpeaking(bool speaking)
    {
        lock (_lock)
        {
            _speaking = Math.Max(0, _speaking + (speaking ? 1 : -1));
            if (!speaking) _quietAt = Stopwatch.GetTimestamp();
            else if (!_santa && Settings.DimForSanta && Joining) _santa = true;
            else return;
        }
        Wake();
    }

    /// <summary>Everything goes back to how it was: sleep mode, the main switch off, or the hub given up on.</summary>
    void Drop(string why)
    {
        lock (_lock)
        {
            if (_run is null && !_santa && _chat is null) return;
            (_run, _santa, _chat) = (null, false, null);
        }
        _log.LogInformation("The house lights go back to how they were: {Why}", why);
        Wake();
    }

    bool Playing => _run is not null || _santa || _chat is not null;

    /// <summary>Ends the parts whose time is up. Under the lock.</summary>
    void Expire(DateTimeOffset now)
    {
        if (_run is { } run && (run.EndAt is { } end ? now >= end : now - run.Touched > LongestRun)) _run = null;
        if (_santa && _speaking == 0 && Stopwatch.GetElapsedTime(_quietAt) > SantaQuiet && !_speaker.InChat) _santa = false;
        if (_chat is not null && now >= _chatUntil) _chat = null;
    }

    // ---- The loop: one step a second, or sooner when something changes -------------------------------------------------

    async Task StepAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        bool playing;
        lock (_lock)
        {
            Expire(now);
            playing = Playing;
            if (_before is not null && _failingSince is { } failing && now - failing > GiveUp)
            {
                _log.LogWarning("The house hub hasn't answered for {Minutes} min: the house lights stop trying", GiveUp.TotalMinutes);
                (_run, _santa, _chat, _before, _failingSince) = (null, false, null, null, null);
                _told.Clear();
                return;
            }
            if (!playing && _before is null) return;
        }
        if (now < _restUntil) return;

        // The scene begins: how the allowed devices look now is what they go back to.
        if (_before is null)
        {
            if (await ReadAsync(ct) is not { } devices)
            {
                Rest();
                return;
            }
            lock (_lock)
            {
                if (!Playing) return;
                _before = devices.Where(d => d.Reachable && Choice(d.Id).Allowed).ToDictionary(d => d.Id, d => (d.Kind, d.Look));
                _told.Clear();
                foreach (var (id, (_, look)) in _before) _told[id] = look;
            }
        }

        List<(string Id, DeviceKind Kind, Look From, Look To)> changes;
        lock (_lock)
        {
            if (_before is null) return;
            changes = [.. _before.Select(b => (b.Key, b.Value.Kind, From: _told[b.Key], To: Wanted(b.Key, b.Value.Kind, b.Value.Look)))
                .Where(c => !Same(c.Kind, c.From, c.To))];
            if (changes.Count == 0 && !Playing)
            {
                _before = null;
                _told.Clear();
                _log.LogInformation("The house lights are back to how they were");
                return;
            }
        }

        var started = Stopwatch.GetTimestamp();
        foreach (var (id, kind, from, to) in changes)
        {
            var told = await SendAsync(id, kind, from, to, ct);
            lock (_lock)
            {
                if (_told.ContainsKey(id)) _told[id] = told;
                _devices = [.. _devices.Select(d => d.Id == id ? d with { Look = told } : d)]; // the dashboard sees it at once
            }
            if (!Same(kind, told, to))
            {
                Rest();
                return;
            }
        }
        _log.LogDebug("House lights: {Count} changed in {Seconds:0.0} s", changes.Count, Stopwatch.GetElapsedTime(started).TotalSeconds);
        lock (_lock) _failingSince = null;
    }

    /// <summary>The hub failed: it's left alone a while, and the failures in a row are counted from the first.</summary>
    void Rest()
    {
        var now = DateTimeOffset.Now;
        _restUntil = now + HubRest;
        lock (_lock) _failingSince ??= now;
    }

    /// <summary>How a device should look now, from how it was, Ask Santa's colours, the run and Santa speaking. Under the lock.</summary>
    Look Wanted(string id, DeviceKind kind, Look before)
    {
        var choice = Choice(id);
        if (!choice.Allowed || !Settings.On) return before;
        var look = before;
        var painted = false;
        if (_chat?.GetValueOrDefault(id) is { } colour)
            (look, painted) = (Paint(look, kind, colour), colour.Coloured);
        if (_run is { } run)
            switch (choice.Run)
            {
                case RunPart.On:
                    look = look with { On = true };
                    break;
                case RunPart.Off:
                    look = look with { On = false };
                    break;
                case RunPart.Colours when kind == DeviceKind.Colour:
                    (look, painted) = (Paint(look, kind, run.AtNorthPole ? Red : Green), true);
                    break;
                case RunPart.Colours:
                    look = look with { On = true };
                    break;
            }
        if (_santa && Settings.DimForSanta && kind != DeviceKind.Plug && look.On)
        {
            look = look with { Level = Math.Min(look.Level ?? 100, Math.Clamp(_o.SantaLevel, 1, 100)) };
            if (!painted && kind is DeviceKind.Colour or DeviceKind.White)
                look = look with { Hue = null, Saturation = null, Kelvin = _o.SantaKelvin };
        }
        return look;
    }

    static Look Paint(Look look, DeviceKind kind, Look colour) => kind switch
    {
        DeviceKind.Plug or DeviceKind.Dimmable => look with { On = true },
        DeviceKind.White when colour.Coloured => look with { On = true },
        _ => look with { On = true, Hue = colour.Hue, Saturation = colour.Saturation, Kelvin = colour.Kelvin },
    };

    /// <summary>Two looks a device can't tell apart: the same on or off, and while on, the same level and colour.</summary>
    static bool Same(DeviceKind kind, Look a, Look b)
    {
        if (a.On != b.On) return false;
        if (!b.On || kind == DeviceKind.Plug) return true; // the hub ignores colours and levels while a lamp is off
        if (b.Level is { } level && a.Level != level) return false;
        return kind == DeviceKind.Dimmable || SameColour(a, b);
    }

    /// <summary>The same colour, or the same white; a look with neither keeps whatever the lamp has.</summary>
    static bool SameColour(Look a, Look b) =>
        b.Coloured
            ? a.Coloured && Math.Abs(a.Hue!.Value - b.Hue!.Value) < 1 && Math.Abs((a.Saturation ?? 1) - (b.Saturation ?? 1)) < 0.02
            : b.Kelvin is not { } k || !a.Coloured && a.Kelvin is { } ak && Math.Abs(ak - k) < 50;

    /// <summary>
    /// Takes a device from one look to another, a change at a time, and returns how far it got. The hub ignores a lamp's
    /// colour and level while it's off: so on first, then the colour and level; or the colour and level first, then off.
    /// </summary>
    async Task<Look> SendAsync(string id, DeviceKind kind, Look from, Look to, CancellationToken ct)
    {
        await _oneCall.WaitAsync(ct);
        try
        {
            var now = from;
            if (to.On && !now.On)
            {
                if (!await _hub.SetAsync(id, new { isOn = true }, ct)) return now;
                now = now with { On = true };
            }
            if (kind != DeviceKind.Plug && now.On)
            {
                if (kind != DeviceKind.Dimmable && to.Coloured && !SameColour(now, to))
                {
                    if (!await _hub.SetAsync(id, new { colorHue = Math.Round(to.Hue!.Value, 1), colorSaturation = to.Saturation ?? 1 }, ct)) return now;
                    now = now with { Hue = to.Hue, Saturation = to.Saturation, Kelvin = null };
                }
                else if (kind != DeviceKind.Dimmable && !to.Coloured && to.Kelvin is { } k && !SameColour(now, to))
                {
                    if (!await _hub.SetAsync(id, new { colorTemperature = k }, ct)) return now;
                    now = now with { Hue = null, Saturation = null, Kelvin = k };
                }
                if (to.Level is { } level && now.Level != level)
                {
                    if (!await _hub.SetAsync(id, new { lightLevel = Math.Clamp(level, 1, 100) }, ct)) return now;
                    now = now with { Level = level };
                }
            }
            if (!to.On && now.On)
            {
                if (!await _hub.SetAsync(id, new { isOn = false }, ct)) return now;
                now = now with { On = false };
            }
            return to.On ? now : to; // a lamp put away keeps the colour and level it had
        }
        finally
        {
            _oneCall.Release();
        }
    }

    async Task<IReadOnlyList<HubDevice>?> ReadAsync(CancellationToken ct)
    {
        await _oneCall.WaitAsync(ct);
        try
        {
            if (await _hub.DevicesAsync(ct) is not { } devices) return null;
            lock (_lock) (_devices, _readAt) = (devices, Stopwatch.GetTimestamp());
            return devices;
        }
        finally
        {
            _oneCall.Release();
        }
    }

    // ---- The dashboard ---------------------------------------------------------------------------------------------------

    /// <summary>The House lights drawer: the hub, the switches, the lamps and plugs with their choices, and what's on now.</summary>
    public async Task<object> ViewAsync(CancellationToken ct)
    {
        bool stale;
        lock (_lock) stale = _readAt is not { } t || Stopwatch.GetElapsedTime(t) > FreshEnough;
        if (_hub.Configured && stale && DateTimeOffset.Now >= _restUntil)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(3));
            try { await ReadAsync(quick.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // the loop holds the hub: show the last list
        }
        lock (_lock)
        {
            var s = _saved ??= Load();
            return new
            {
                configured = _hub.Configured,
                hub = new { address = _hub.Address, problem = _hub.Problem, lastOk = _hub.LastOk },
                on = s.On,
                dimForSanta = s.DimForSanta,
                asleep = _sleep.Asleep,
                joining = Joining,
                scene = Scene(),
                restoreAfterSeconds = _o.RestoreAfterSeconds,
                santaLevel = _o.SantaLevel,
                devices = _devices.Select(d =>
                {
                    var choice = s.Devices?.GetValueOrDefault(d.Id) ?? new DeviceChoice(false);
                    return new
                    {
                        d.Id, d.Name, d.Room, kind = d.Kind.ToString(), d.Reachable, on = d.Look.On, level = d.Look.Level,
                        allowed = choice.Allowed, run = choice.Run,
                    };
                }),
                now = DateTimeOffset.Now,
            };
        }
    }

    /// <summary>What the house is doing now, in words, or null. Under the lock.</summary>
    string? Scene()
    {
        var parts = new List<string>();
        if (_run is { } run)
            parts.Add(run.EndAt is { } end ? $"run over, back to normal at {end:HH:mm:ss}"
                : (run.Trial ? "trying the run's lights: " : "run: ") + (run.AtNorthPole ? "red at the North Pole" : "green"));
        if (_santa) parts.Add("dimmed while Santa speaks");
        if (_chat is not null) parts.Add($"Ask Santa's colours until {_chatUntil:HH:mm}");
        if (parts.Count == 0 && _before is not null) parts.Add("putting the lights back");
        if (parts.Count > 0 && DateTimeOffset.Now < _restUntil) parts.Add("waiting for the hub");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>The House joins in switch and the Dim for Santa switch, each only when given.</summary>
    public void Set(bool? on, bool? dimForSanta)
    {
        lock (_lock)
        {
            var s = _saved ??= Load();
            Save(s with { On = on ?? s.On, DimForSanta = dimForSanta ?? s.DimForSanta });
        }
        if (on is { } o) _log.LogInformation(o ? "The house joins in: switched on on the dashboard" : "The house lights switched off on the dashboard");
        if (on == false) Drop("switched off on the dashboard");
        if (dimForSanta == false)
            lock (_lock) _santa = false;
        Wake();
    }

    /// <summary>A device's choices: allowed or not, and its part in a run. Null when it went, or why not.</summary>
    public string? SetDevice(string id, bool? allowed, RunPart? run)
    {
        HubDevice? device;
        lock (_lock) device = _devices.FirstOrDefault(d => d.Id == id);
        if (device is null) return "The hub has no such lamp or plug.";
        if (run == RunPart.Colours && device.Kind != DeviceKind.Colour) return $"{device.Name} takes no colours.";
        lock (_lock)
        {
            var s = _saved ??= Load();
            var devices = new Dictionary<string, DeviceChoice>(s.Devices ?? []);
            var choice = devices.GetValueOrDefault(id) ?? new DeviceChoice(false);
            devices[id] = choice with { Allowed = allowed ?? choice.Allowed, Run = run ?? choice.Run };
            Save(s with { Devices = devices });
            _log.LogInformation("House lights: {Name} {Allowed}, on a run: {Run}", device.Name,
                devices[id].Allowed ? "allowed" : "not allowed", devices[id].Run);
        }
        Wake();
        return null;
    }

    /// <summary>
    /// Switches an allowed device on or off now, from the dashboard or Ask Santa. In a scene, it's what the device goes
    /// back to afterwards too (a run's own part still wins until the run is over). Null when it went, or why not.
    /// </summary>
    public async Task<string?> SwitchAsync(string id, bool on, CancellationToken ct)
    {
        if (!_hub.Configured) return "There's no house hub in the settings.";
        HubDevice? device;
        lock (_lock) device = _devices.FirstOrDefault(d => d.Id == id);
        if (device is null || !Choice(id).Allowed) return "That isn't one of the allowed lamps and plugs.";
        await _oneCall.WaitAsync(ct);
        try
        {
            if (!await _hub.SetAsync(id, new { isOn = on }, ct)) return $"The hub didn't take it: {_hub.Problem}";
        }
        finally
        {
            _oneCall.Release();
        }
        lock (_lock)
        {
            if (_before?.GetValueOrDefault(id) is { } before) _before[id] = before with { Look = before.Look with { On = on } };
            if (_told.TryGetValue(id, out var told)) _told[id] = told with { On = on };
            _devices = [.. _devices.Select(d => d.Id == id ? d with { Look = d.Look with { On = on } } : d)];
        }
        _log.LogInformation("House lights: {Name} switched {OnOff}", device.Name, on ? "on" : "off");
        Wake();
        return null;
    }

    /// <summary>Blinks a device twice, then leaves it as it was, to find which is which. Null when it went, or why not.</summary>
    public async Task<string?> BlinkAsync(string id, CancellationToken ct)
    {
        if (!_hub.Configured) return "There's no house hub in the settings.";
        lock (_lock)
            if (_before?.ContainsKey(id) == true) return "The house lights are playing along just now: try again once they're back.";
        if (await ReadAsync(ct) is not { } devices) return $"The hub isn't answering: {_hub.Problem}";
        if (devices.FirstOrDefault(d => d.Id == id) is not { } device) return "The hub has no such lamp or plug.";
        var was = device.Look.On;
        await _oneCall.WaitAsync(ct);
        try
        {
            foreach (var on in new[] { !was, was, !was, was })
            {
                if (!await _hub.SetAsync(id, new { isOn = on }, ct)) return $"The hub didn't take it: {_hub.Problem}";
                await Task.Delay(TimeSpan.FromMilliseconds(800), ct);
            }
        }
        finally
        {
            _oneCall.Release();
        }
        _log.LogInformation("House lights: {Name} blinked for the elves", device.Name);
        return null;
    }

    /// <summary>
    /// The run's lights without the train: green, red at the North Pole, green again, a few seconds each, then back to
    /// how they were. A real run takes over. Null when it started, or why not.
    /// </summary>
    public string? TryRun()
    {
        if (!_hub.Configured) return "There's no house hub in the settings.";
        if (!Settings.On) return "The house lights are switched off.";
        if (_sleep.Asleep) return "Sleep mode is on.";
        var id = Guid.NewGuid();
        lock (_lock)
        {
            if (_run is not null) return "A run's lights are on just now.";
            if (Settings.Devices?.Values.Any(c => c.Allowed && c.Run != RunPart.Leave) != true)
                return "No allowed lamp or plug has a part in a run yet.";
            _run = new Run(id, false, DateTimeOffset.Now, Trial: true);
        }
        _log.LogInformation("House lights: trying the run's lights for the elves");
        Wake();
        _ = Task.Run(async () =>
        {
            foreach (var (seconds, step) in new (int, Func<Run, Run>)[]
            {
                (8, r => r with { AtNorthPole = true }),
                (8, r => r with { AtNorthPole = false }),
                (8, r => r with { EndAt = DateTimeOffset.Now }),
            })
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                lock (_lock)
                {
                    if (_run?.Id != id) return; // a real run took over, or it was dropped
                    _run = step(_run) with { Touched = DateTimeOffset.Now };
                }
                Wake();
            }
        });
        return null;
    }

    // ---- Ask Santa -----------------------------------------------------------------------------------------------------

    /// <summary>For Santa's chat: the lights he may change, by name, or null when the house isn't joining in.</summary>
    public string? ForSanta()
    {
        if (!Joining) return null;
        List<string> names;
        lock (_lock)
            names = [.. _devices.Where(d => Choice(d.Id).Allowed).Select(d => $"{d.Name} ({Kind(d.Kind)})")];
        return names.Count == 0 ? null : "The house lights Santa may change with house_lights: " + string.Join(", ", names) + ".";

        static string Kind(DeviceKind kind) => kind switch
        {
            DeviceKind.Plug => "a plug",
            DeviceKind.Colour => "a colour lamp",
            _ => "a lamp",
        };
    }

    /// <summary>
    /// Santa's house_lights tool: <paramref name="light"/> is an allowed device's name, "lamps" or "everything", and
    /// <paramref name="action"/> is on, off, green, red, gold, white, christmas or normal. Says what happened, for Claude.
    /// </summary>
    public async Task<string> AskAsync(string? light, string? action, CancellationToken ct)
    {
        if (!Joining) return "The house lights aren't joining in just now.";
        action = action?.Trim().ToLowerInvariant();
        if (action == "normal")
        {
            lock (_lock) _chat = null;
            Wake();
            return "Done: the lamps are going back to how they were.";
        }
        List<HubDevice> allowed;
        lock (_lock) allowed = [.. _devices.Where(d => d.Reachable && Choice(d.Id).Allowed)];
        var wanted = (light ?? "").Trim();
        var all = wanted.Length == 0 || wanted.Equals("everything", StringComparison.OrdinalIgnoreCase)
            || wanted.Equals("all", StringComparison.OrdinalIgnoreCase);
        var lamps = wanted.Equals("lamps", StringComparison.OrdinalIgnoreCase);
        var picked = all ? allowed
            : lamps ? [.. allowed.Where(d => d.IsLamp)]
            : allowed.Where(d => d.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } exact ? exact
            : [.. allowed.Where(d => d.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))];
        if (picked.Count == 0)
            return $"There's no light called \"{wanted}\". The lights are: {string.Join(", ", allowed.Select(d => d.Name))}.";

        if (action is "on" or "off")
        {
            var failed = new List<string>();
            foreach (var d in picked)
                if (await SwitchAsync(d.Id, action == "on", ct) is not null) failed.Add(d.Name);
            return failed.Count == 0
                ? $"Done: {string.Join(", ", picked.Select(d => d.Name))} {(picked.Count == 1 ? "is" : "are")} {action}."
                : $"{string.Join(", ", failed)} didn't answer just now.";
        }

        Look[] colours = action switch
        {
            "green" => [Green],
            "red" => [Red],
            "gold" => [Gold],
            "white" => [new Look(true, Kelvin: 2700)],
            "christmas" => [Red, Green, Gold],
            _ => [],
        };
        if (colours.Length == 0)
            return "Santa can say on, off, green, red, gold, white, christmas or normal.";
        var takers = picked.Where(d => d.Kind == DeviceKind.Colour || d.Kind == DeviceKind.White && !colours[0].Coloured).ToList();
        if (takers.Count == 0) return $"{string.Join(", ", picked.Select(d => d.Name))} can't change colour.";
        lock (_lock)
        {
            _chat ??= [];
            for (var i = 0; i < takers.Count; i++) _chat[takers[i].Id] = colours[i % colours.Length];
            _chatUntil = DateTimeOffset.Now.AddMinutes(Math.Max(1, _o.ChatColourMinutes));
        }
        Wake();
        return $"Done: {string.Join(", ", takers.Select(d => d.Name))} {(takers.Count == 1 ? "is" : "are")} turning {action}. " +
            $"They go back to normal when asked, or after {_o.ChatColourMinutes} minutes.";
    }

    // ---- Kept in the data directory ----------------------------------------------------------------------------------

    Saved Load()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _log.LogWarning("Couldn't read the house lights' settings from {File}: {Message}", _file, ex.Message);
        }
        return new Saved();
    }

    /// <summary>Under the lock.</summary>
    void Save(Saved saved)
    {
        _saved = saved;
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <param name="On">The House joins in switch.</param>
    /// <param name="DimForSanta">The lamps dim while Santa speaks.</param>
    /// <param name="Devices">By the hub's device id: allowed or not, and its part in a run.</param>
    sealed record Saved(bool On = true, bool DimForSanta = true, Dictionary<string, DeviceChoice>? Devices = null);
}
