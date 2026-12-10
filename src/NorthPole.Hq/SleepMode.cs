using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Santa;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq;

/// <summary>
/// Sleep mode, from the workshop's Power and night: between its From and To times the station sleeps, or at any hour with
/// its "All day (24h)" switch on, with the Pi itself
/// staying on and reachable. The signal box lets the hub go, switches the Bluetooth radio off, puts "Sleep mode" and the
/// wake time on the board, and rests the signal and flag; Santa's speakers are turned down and play nothing; the idle surprises stop; and the
/// children's pages say the North Pole is asleep, so no letter, greeting or Elf Cipher run (and no call to Claude) starts.
/// With "Keep the train connected" on, the hub stays connected instead, stopped and with its headlights off, and the
/// radio stays on, so the train is ready in the morning with no green button (for a train on USB power).
/// A letter or a run already going finishes first. Switching it off, or the To time, wakes everything up; in a 24h sleep
/// there's no To time, so only switching sleep mode or 24h off does.
/// </summary>
public sealed class SleepMode(IOptions<HqOptions> options, StationSpeaker speaker, MailTrainClient train, WishStore store,
    ILogger<SleepMode> log) : BackgroundService
{
    readonly SleepOptions _o = options.Value.Sleep;
    readonly string _file = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "sleep.json");
    readonly Lock _lock = new();
    readonly SemaphoreSlim _turn = new(1, 1);
    Saved? _saved;
    bool? _asleep;
    string? _waiting; // why it hasn't gone to sleep yet, in its hours

    /// <summary>Asleep (true) or awake (false): the speakers and the surprises follow it.</summary>
    public event Action<bool>? Changed;

    /// <summary>Asleep or awake, or new hours: what the signal box is told, with the wake time for its board.</summary>
    public event Action? Updated;

    Saved Current
    {
        get
        {
            lock (_lock) return _saved ??= Load();
        }
    }

    public string From => Current.From ?? _o.From;
    public string To => Current.To ?? _o.To;

    /// <summary>The "Keep the train connected" switch: sleep mode keeps the hub connected rather than letting it go.</summary>
    public bool KeepTrain => Current.KeepTrain;

    /// <summary>
    /// The "All day (24h)" switch: with sleep mode on, the station sleeps at any hour, and From and To wait, kept, until
    /// it's switched off. Saved on its own, so it matters only while sleep mode is on.
    /// </summary>
    public bool AllDay => Current.AllDay;

    /// <summary>When the station wakes, HH:mm, for the board and the pages; null in a 24h sleep, which has no wake time.</summary>
    public string? WakesAt => AllDay ? null : To;

    /// <summary>"all day", or "until 07:00": how long the station sleeps, for the refusals and the logs.</summary>
    public string UntilText => AllDay ? "all day" : $"until {To}";

    /// <summary>Whether the station is asleep now. Known from the start, so the signal box hears it with its first settings.</summary>
    public bool Asleep
    {
        get
        {
            lock (_lock) return _asleep ??= Wanted(DateTime.Now);
        }
    }

    /// <summary>What the children's pages say while it's asleep; null while it's awake.</summary>
    public string? Note => !Asleep ? null
        : AllDay ? "Shh! The North Pole is asleep just now. Send your wish later!"
        : $"Shh! The North Pole is asleep until {To}. Send your wish after that!";

    bool Wanted(DateTime now) => Current.Enabled && (Current.AllDay || InHours(now));

    bool InHours(DateTime now)
    {
        var from = Time(From, new TimeOnly(21, 0));
        var to = Time(To, new TimeOnly(7, 0));
        var t = TimeOnly.FromDateTime(now);
        return from == to ? false : from < to ? t >= from && t < to : t >= from || t < to;
    }

    /// <summary>For the workshop's Power and night.</summary>
    public object View() => new
    {
        enabled = Current.Enabled,
        from = From,
        to = To,
        keepTrain = KeepTrain,
        allDay = AllDay,
        asleep = Asleep,
        inHours = InHours(DateTime.Now),
        waiting = _waiting,
    };

    /// <summary>The dashboard: on or off, the hours (HH:mm), whether the train stays connected, and the 24h switch. Null
    /// leaves that part as it is.</summary>
    public async Task<string?> SetAsync(bool? on, string? from, string? to, bool? keepTrain = null, bool? allDay = null)
    {
        if (from is not null && !IsTime(from)) return "From must be a time such as 21:00";
        if (to is not null && !IsTime(to)) return "To must be a time such as 07:00";
        lock (_lock)
        {
            _saved = Current with
            {
                Enabled = on ?? Current.Enabled,
                From = from is null ? Current.From : Normal(from),
                To = to is null ? Current.To : Normal(to),
                KeepTrain = keepTrain ?? Current.KeepTrain,
                AllDay = allDay ?? Current.AllDay,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(_saved));
        }
        log.LogInformation("Sleep mode set from the dashboard: {State}, {Hours}, {Train}", Current.Enabled ? "on" : "off",
            AllDay ? $"all day (24h), with From {From} and To {To} kept" : $"from {From} to {To}",
            KeepTrain ? "the train stays connected" : "the train is let go");
        await CheckAsync(CancellationToken.None);
        Tell(); // new hours or 24h while asleep: the board's wake time follows, and so does the keep-connected switch
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Asleep) await GoAsync(true, stoppingToken); // asleep from the start: tell the speakers and the rest
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await tick.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Sleep mode's check went wrong");
            }
        }
    }

    async Task CheckAsync(CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            var want = Wanted(DateTime.Now);
            if (want == Asleep)
            {
                _waiting = null;
                return;
            }
            if (want && Busy() is { } busy)
            {
                if (_waiting != busy) log.LogInformation("Sleep mode waits: {Busy}", busy);
                _waiting = busy;
                return;
            }
            _waiting = null;
            await GoAsync(want, ct);
        }
        finally
        {
            _turn.Release();
        }
    }

    async Task GoAsync(bool asleep, CancellationToken ct)
    {
        lock (_lock) _asleep = asleep;
        log.LogInformation(asleep ? "Sleep mode: the North Pole goes to sleep {Until}" : "Sleep mode over: the North Pole wakes up", UntilText);
        try { Changed?.Invoke(asleep); }
        catch (Exception ex) { log.LogWarning(ex, "Something listening for sleep mode went wrong"); }
        Tell();
        await speaker.SetAsleepAsync(asleep, ct);
    }

    void Tell()
    {
        try { Updated?.Invoke(); }
        catch (Exception ex) { log.LogWarning(ex, "Couldn't tell the signal box about sleep mode"); }
    }

    /// <summary>Why the station can't go to sleep just yet, or null. A letter or a run finishes first.</summary>
    string? Busy()
    {
        if (train.State is { Busy: true, IdleTrip: false }) return "the train is on a run";
        var today = Calendar.Today;
        if (store.Query(ws => ws.Where(w => w.Day == today && w.Status is not (WishStatus.Answered or WishStatus.Failed))).Count > 0)
            return "a letter is on its way";
        return null;
    }

    static bool IsTime(string text) => TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    static string Normal(string text) =>
        TimeOnly.ParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture).ToString("HH:mm", CultureInfo.InvariantCulture);

    static TimeOnly Time(string? text, TimeOnly fallback) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : fallback;

    Saved Load()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File} ({Message}): sleep mode stays off", _file, ex.Message);
        }
        return new Saved(false);
    }

    /// <param name="From">The dashboard's hours, HH:mm; null keeps the settings' (Sleep:From and Sleep:To).</param>
    /// <param name="KeepTrain">Keep the train connected through sleep mode; off (letting it go) until it's switched on.</param>
    /// <param name="AllDay">The 24h switch: sleep at any hour while sleep mode is on. Off in a file saved before it existed.</param>
    sealed record Saved(bool Enabled, string? From = null, string? To = null, bool KeepTrain = false, bool AllDay = false);
}
