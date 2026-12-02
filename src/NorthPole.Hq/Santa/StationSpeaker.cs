using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using static NorthPole.Hq.Processes;

namespace NorthPole.Hq.Santa;

/// <summary>What the dashboard shows about Santa's speakers.</summary>
/// <param name="Card">The sound card Santa plays on, by its ALSA id (Voice:SoundCard); null for the Pi's default output.</param>
/// <param name="Name">The card's own name, such as "Generic USB Audio", while it's plugged in.</param>
/// <param name="Present">Whether the card is plugged in; null when no card is named, so there's nothing to watch.</param>
/// <param name="PluggedInSince">Since when HQ has seen it plugged in, this time round.</param>
/// <param name="Volume">The card's volume, 0 to 100 as the ear hears it (amixer -M), when it has a volume control.</param>
/// <param name="Muted">The card's own mute switch is off.</param>
/// <param name="Speaking">What Santa is saying right now, if anything.</param>
/// <param name="LastSpoke">When Santa last finished speaking on it.</param>
/// <param name="Problem">Why the last try to play went wrong, until one works.</param>
/// <param name="IdleVolume">The idle surprises' own volume, 0 to 100; null plays them at <paramref name="Volume"/>.</param>
/// <param name="Asleep">Sleep mode: the speakers are turned down to nothing, and nothing plays, until it ends.</param>
/// <param name="Off">The dashboard's speakers switch is off: turned down to nothing, and nothing plays, until it's on.</param>
public sealed record SpeakerState(string? Card, string? Name, bool? Present, DateTimeOffset? PluggedInSince, int? Volume,
    bool Muted, string? Speaking, DateTimeOffset? LastSpoke, string? Problem, int? IdleVolume = null, bool Asleep = false,
    bool Off = false);

/// <summary>
/// Santa's speakers at the North Pole station: small speakers on a USB sound card on the Pi, named in Voice:SoundCard.
/// Plays Santa on that card, looks every few seconds whether it's plugged in and reads its volume, and sets the volume
/// from the dashboard, kept in the data directory and put back whenever the card is plugged in again. The speakers' own
/// power and knob are out of its sight. With no card named, Santa plays on the Pi's default output.
/// <para>Two volumes: the dashboard's main one, for letters, the train and the speaker test, and the idle surprises' own,
/// which the card is turned to only while a surprise plays, then back. Sleep mode turns it down to nothing, and so does
/// the dashboard's speakers switch, kept with the volumes until it's switched back on.</para>
/// </summary>
public sealed partial class StationSpeaker(IOptions<HqOptions> options, ILogger<StationSpeaker> log) : BackgroundService
{
    static readonly TimeSpan Look = TimeSpan.FromSeconds(5);
    const string Cards = "/proc/asound/cards";

    readonly VoiceOptions _o = options.Value.Voice;
    readonly string _file = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "speaker.json");
    readonly Lock _lock = new();

    /// <summary>One sound at a time on the speakers: Santa waits his turn, the train's sounds don't wait for him.</summary>
    public SemaphoreSlim OneAtATime { get; } = new(1, 1);
    string? _name, _speaking, _problem;
    bool? _present;
    long? _pluggedAt; // a Stopwatch timestamp, so the clock jumping at boot (the Pi has no battery clock) can't upset it
    int? _volume;
    bool _muted;
    DateTimeOffset? _lastSpoke;
    int? _chosen; // the volume an elf chose on the dashboard
    int? _idleChosen; // the idle surprises' volume, from the dashboard
    bool _idle; // an idle surprise holds the card at its own volume
    bool _asleep; // sleep mode: turned down to nothing
    bool _off; // the dashboard's speakers switch is off: turned down to nothing

    string? Card => string.IsNullOrWhiteSpace(_o.SoundCard) ? null : _o.SoundCard.Trim();

    public SpeakerState State
    {
        get
        {
            lock (_lock)
                return new(Card, _name, _present, _pluggedAt is { } t ? DateTimeOffset.Now - Stopwatch.GetElapsedTime(t) : null,
                    _volume, _muted, _speaking, _lastSpoke, _problem, _idleChosen, _asleep, _off);
        }
    }

    /// <summary>
    /// Ask Santa is in a chat: the speakers are his between his answers too, while he listens for the next question, so
    /// the idle surprises wait.
    /// </summary>
    public bool InChat
    {
        get
        {
            lock (_lock) return _inChat;
        }
        set
        {
            lock (_lock) _inChat = value;
        }
    }

    bool _inChat;

    /// <summary>Santa's quiz is on: the speakers are the quizmaster's, so the idle surprises and Ask Santa wait.</summary>
    public bool InQuiz
    {
        get
        {
            lock (_lock) return _inQuiz;
        }
        set
        {
            lock (_lock) _inQuiz = value;
        }
    }

    bool _inQuiz;

    /// <summary>The dashboard's speakers switch is off: nothing plays at the station until it's on again.</summary>
    public bool Off
    {
        get
        {
            lock (_lock) return _off;
        }
    }

    /// <summary>Where Santa plays, in words: "the speakers (Generic USB Audio)", or the Pi's own output.</summary>
    public string Where
    {
        get
        {
            lock (_lock) return Card is null ? "the Pi's own output" : $"the speakers ({_name ?? Card})";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        (_chosen, _idleChosen, _off) = LoadVolumes();
        if (_off) log.LogInformation("Santa's speakers are switched off on the dashboard: nothing plays at the station");
        if (Card is null)
        {
            log.LogInformation("No Voice:SoundCard named: Santa plays on the Pi's default output");
            return;
        }
        using var timer = new PeriodicTimer(Look);
        do await LookAsync(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Is the card there, and how loud is it? Says so in the log when it comes or goes.</summary>
    async Task LookAsync(CancellationToken ct)
    {
        var name = FindCard(Card!);
        bool? was;
        lock (_lock)
        {
            was = _present;
            _present = name is not null;
            _name = name;
            if (name is null) (_pluggedAt, _volume, _muted) = (null, null, false);
            else if (was != true) _pluggedAt = Stopwatch.GetTimestamp();
        }
        if (name is null)
        {
            if (was != false)
                log.LogWarning("Santa's speakers aren't plugged in: no sound card {Card}. He can't be heard at the station until they are", Card);
            return;
        }
        if (was != true)
        {
            log.LogInformation("Santa's speakers are plugged in: {Name} (card {Card})", name, Card);
            if (Wanted() is { } volume) await SetMixerAsync(volume, ct); // plugged in again: back to the elves' volume
        }
        await ReadMixerAsync(ct);
    }

    /// <summary>The level the card should be at now: nothing asleep or switched off, the surprise's own while one plays,
    /// else the main.</summary>
    int? Wanted()
    {
        lock (_lock) return _asleep || _off ? 0 : _idle ? _idleChosen ?? _chosen : _chosen ?? _volume;
    }

    /// <summary>The dashboard's slider: sets the card's volume now, and again whenever it's plugged back in.</summary>
    public async Task<bool> SetVolumeAsync(int percent, CancellationToken ct)
    {
        percent = Math.Clamp(percent, 0, 100);
        bool held;
        lock (_lock)
        {
            _chosen = percent;
            held = _idle || _asleep || _off;
            if (held) _volume = percent; // shown at once; the card takes it when the surprise, the night or the off is over
        }
        SaveVolumes();
        if (Card is null || FindCard(Card) is null) return false;
        if (held)
        {
            log.LogInformation("Santa's volume set from the dashboard: {Percent}%, from the next letter", percent);
            return true;
        }
        if (!await SetMixerAsync(percent, ct)) return false;
        log.LogInformation("Santa's volume set from the dashboard: {Percent}%", percent);
        await ReadMixerAsync(ct);
        return true;
    }

    /// <summary>The idle surprises' own volume, 0 to 100, kept beside the main one; it's used from the next surprise.</summary>
    public void SetIdleVolume(int percent)
    {
        lock (_lock) _idleChosen = Math.Clamp(percent, 0, 100);
        SaveVolumes();
        log.LogInformation("Idle surprises' volume set from the dashboard: {Percent}%", _idleChosen);
    }

    /// <summary>
    /// For an idle surprise, the train's spin included: turns the card to the surprises' own volume until the result is
    /// disposed, then back to the main one. Call it holding <see cref="OneAtATime"/>. Nothing changes when
    /// <paramref name="idle"/> is false, no card is named, or the two volumes are the same.
    /// </summary>
    public async Task<IAsyncDisposable> IdleVolumeAsync(bool idle, CancellationToken ct)
    {
        int? level;
        lock (_lock) level = idle && !_asleep && !_off && _present == true && _idleChosen is { } v && v != (_chosen ?? _volume) ? v : null;
        if (level is not { } percent || Card is null) return Nothing.Instance;
        lock (_lock) _idle = true;
        await SetMixerAsync(percent, ct);
        return new Restore(this);
    }

    sealed class Restore(StationSpeaker speaker) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            lock (speaker._lock) speaker._idle = false;
            if (speaker.Wanted() is { } back) await speaker.SetMixerAsync(back, CancellationToken.None);
        }
    }

    sealed class Nothing : IAsyncDisposable
    {
        public static readonly Nothing Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Sleep mode: the card turned down to nothing and nothing played, or the main volume back.</summary>
    public async Task SetAsleepAsync(bool asleep, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_asleep == asleep) return;
            _asleep = asleep;
        }
        log.LogInformation(asleep ? "Santa's speakers are turned down for the night" : "Santa's speakers are back up");
        if (Card is not null && FindCard(Card) is not null && Wanted() is { } level) await SetMixerAsync(level, ct);
    }

    /// <summary>
    /// The dashboard's speakers switch: off turns the card down to nothing and plays nothing, letters, the train's sounds
    /// and the surprises included; on brings the main volume back. Kept with the volumes, so it holds through restarts.
    /// </summary>
    public async Task SetOnAsync(bool on, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_off == !on) return;
            _off = !on;
        }
        SaveVolumes();
        log.LogInformation(on ? "Santa's speakers switched on from the dashboard"
            : "Santa's speakers switched off from the dashboard: nothing plays at the station until they're on");
        if (Card is not null && FindCard(Card) is not null && Wanted() is { } level)
        {
            await SetMixerAsync(level, ct);
            await ReadMixerAsync(ct);
        }
    }

    /// <summary>
    /// Plays the files one after another. Returns where, or null when it couldn't, with <see cref="SpeakerState.Problem"/>
    /// saying why. In sleep mode, or with the speakers switched off, it plays nothing.
    /// </summary>
    public async Task<string?> PlayAsync(IReadOnlyList<string> files, string what, CancellationToken ct, bool santa = true)
    {
        lock (_lock)
        {
            if (_asleep || _off)
            {
                log.LogInformation(_asleep ? "Not played, as sleep mode is on: {What}"
                    : "Not played, as Santa's speakers are switched off: {What}", what);
                return null;
            }
        }
        if (Card is not null && FindCard(Card) is null)
            return Fail($"No sound card \"{Card}\": is the speakers' USB sound card plugged into the Pi?");
        var parts = _o.PlayCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Fail("Voice:PlayCommand is empty");
        var args = parts.Skip(1).ToList();
        // aplay on its own goes to the Pi's default output (HDMI): send it to the speakers' card instead.
        if (Card is not null && Path.GetFileName(parts[0]) == "aplay" && !args.Contains("-D"))
            args.AddRange(["-D", $"plughw:CARD={Card},DEV=0"]);

        lock (_lock) _speaking = what;
        if (santa) Tell(true);
        try
        {
            foreach (var file in files)
            {
                var (code, output) = await RunAsync(parts[0], [.. args, file], ct);
                if (code != 0) return Fail($"{parts[0]} said: {FirstLine(output) ?? $"exit code {code}"}");
            }
            lock (_lock) (_problem, _lastSpoke) = (null, santa ? DateTimeOffset.Now : _lastSpoke);
            return Where;
        }
        finally
        {
            lock (_lock) _speaking = null;
            if (santa) Tell(false);
        }

        void Tell(bool speaking)
        {
            try { SantaSpeaking?.Invoke(speaking); }
            catch (Exception ex) { log.LogWarning("Something listening for Santa's voice failed: {Message}", ex.Message); }
        }
    }

    /// <summary>
    /// Santa starts (true) or stops (false) speaking on the speakers: each of his recordings, a sentence at a time in a
    /// chat. Not the train's sounds, the chime, the music or the quiz. The house lights dim for him.
    /// </summary>
    public event Action<bool>? SantaSpeaking;

    string? Fail(string why)
    {
        lock (_lock) _problem = why;
        log.LogWarning("Santa couldn't speak at the station: {Why}", why);
        return null;
    }

    async Task<bool> SetMixerAsync(int percent, CancellationToken ct)
    {
        var (code, output) = await RunAsync("amixer", ["-q", "-M", "-c", Card!, "sset", _o.VolumeControl, $"{percent}%", "unmute"], ct);
        if (code != 0)
            log.LogWarning("Couldn't set the volume on sound card {Card} ({Control}): {Output}", Card, _o.VolumeControl, FirstLine(output));
        return code == 0;
    }

    async Task ReadMixerAsync(CancellationToken ct)
    {
        var (code, output) = await RunAsync("amixer", ["-M", "-c", Card!, "sget", _o.VolumeControl], ct);
        var volume = code == 0 && Percent().Match(output) is { Success: true } m ? int.Parse(m.Groups[1].Value) : (int?)null;
        lock (_lock)
        {
            // While a surprise or the night holds the card at another level, the dashboard keeps showing the main one.
            if (!_idle && !_asleep && !_off) _volume = volume;
            _muted = code == 0 && output.Contains("[off]");
        }
    }

    /// <summary>The card's own name if it's plugged in, from /proc/asound/cards; null if it isn't (or this isn't Linux).</summary>
    static string? FindCard(string id)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(Cards);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        //  2 [Audio          ]: USB-Audio - USB Audio
        //                       Generic USB Audio at usb-xhci-hcd.1-2, full speed
        for (var i = 0; i < lines.Length; i++)
        {
            if (CardLine().Match(lines[i]) is not { Success: true } m || m.Groups[1].Value != id) continue;
            var name = i + 1 < lines.Length ? lines[i + 1].Trim() : "";
            var at = name.IndexOf(" at ", StringComparison.Ordinal);
            return at > 0 ? name[..at] : name.Length > 0 ? name : m.Groups[2].Value.Trim();
        }
        return null;
    }

    static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    (int? Volume, int? IdleVolume, bool Off) LoadVolumes()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) is { } saved)
                return (saved.Volume, saved.IdleVolume, saved.Off);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read Santa's volume from {File}: {Message}", _file, ex.Message);
        }
        return (null, null, false);
    }

    void SaveVolumes()
    {
        Saved saved;
        lock (_lock) saved = new Saved(_chosen, _idleChosen, _off);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(saved));
    }

    /// <param name="IdleVolume">The idle surprises' own volume; null plays them at the main one.</param>
    /// <param name="Off">The dashboard's speakers switch is off.</param>
    sealed record Saved(int? Volume, int? IdleVolume = null, bool Off = false);

    [GeneratedRegex(@"^\s*\d+\s+\[(\S+?)\s*\]:\s*(.*)$")]
    private static partial Regex CardLine();

    [GeneratedRegex(@"\[(\d+)%\]")]
    private static partial Regex Percent();
}
