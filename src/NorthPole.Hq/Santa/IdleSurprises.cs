using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Cipher;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Santa;

/// <summary>What an idle surprise can be. Board is a line on the station board on its own; the rest play on Santa's speakers too.</summary>
public enum SurpriseKind { Board, Music, Trivia, Weather, Countdown, Rudolph, Workshop, Wave, WishPrompt, Cipher, Spin }

/// <summary>
/// Idle surprises, switched on and off on the dashboard. While nothing else is happening, and only in their hours
/// (<see cref="SurprisesOptions"/>, or the dashboard's), or at any hour with their "All day (24h)" switch, but never in
/// sleep mode: every few minutes a line on the station board on its own, and every half hour or so
/// something on Santa's speakers, always with a line on the board too: a carol, a joke, fact or riddle, the weather at
/// the North Pole and at home, the countdown, Rudolph flying over, the elves' workshop, the mailbox waving, a nudge to
/// send today's wish or crack the Elf Cipher, or the train out for a spin. A letter, a run or anyone else on the speakers
/// comes first: a surprise stops at once, and the station stays quiet a few minutes after.
/// </summary>
public sealed class IdleSurprises(
    IOptions<HqOptions> options,
    MailTrainClient train,
    StationSpeaker speaker,
    SantaVoice voice,
    ChristmasTrivia trivia,
    Weather weather,
    WishStore store,
    FamilyService family,
    CipherService cipher,
    SleepMode sleep,
    ILogger<IdleSurprises> log) : BackgroundService
{
    readonly HqOptions _hq = options.Value;
    readonly SurprisesOptions _o = options.Value.Surprises;
    readonly Lock _lock = new();
    Saved? _saved;
    CancellationTokenSource? _playing; // the surprise on the speakers now, so a letter can stop it
    DateTime _nextBoard, _nextSpeak, _quietUntil;
    DateTime _nextSong = DateTime.MaxValue; // the song halfway to the next speaker surprise; none planned yet
    readonly Queue<string> _songs = new(); // the music still to play this time round, shuffled
    string? _lastSong;
    DateOnly? _countedDown; // the countdown is said once a day
    (SurpriseKind Kind, string What, DateTimeOffset At)? _last;
    Guid? _spin;

    string File => Path.Combine(Path.GetFullPath(_hq.DataDirectory), "surprises.json");

    public bool Enabled => Current.Enabled;

    /// <summary>
    /// The "All day (24h)" switch: the surprises run at any hour, through the night too, except in sleep mode; From and To
    /// wait, kept, until it's switched off. Saved on its own, so it matters only while the surprises are on.
    /// </summary>
    public bool AllDay => Current.AllDay;

    /// <summary>The hours, HH:mm: the dashboard's, or else the settings'.</summary>
    public string From => Current.From ?? _o.From;
    public string To => Current.To ?? _o.To;

    /// <summary>Home for the weather report: the town typed on the dashboard, or else the settings' home.</summary>
    HomePlace? Home => Current.Home ?? weather.SettingsHome;

    /// <summary>Home for the weather, for Ask Santa: the same town as the weather report's.</summary>
    public HomePlace? WeatherHome => Home;

    /// <summary>Every song the station can play, the built-in carols and the family's own music, by title.</summary>
    public IReadOnlyList<(string Title, string File)> Songs()
    {
        var builtIn = Directory.Exists(SoundsDir) ? Directory.GetFiles(SoundsDir, "carol-*.wav") : [];
        var ownDir = Path.Combine(Path.GetFullPath(_hq.DataDirectory), _o.Music);
        var own = Directory.Exists(ownDir) ? Directory.GetFiles(ownDir, "*.wav") : [];
        return builtIn.Concat(own).Select(f => (Title(f), f)).OrderBy(s => s.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// A song Santa chose in a chat (Ask Santa), with its title on the board, at the main volume: someone asked for it.
    /// False if it couldn't play.
    /// </summary>
    public async Task<bool> PlaySongAsync(string file, CancellationToken ct)
    {
        if (!_hq.Voice.PlayOnStation || !System.IO.File.Exists(file)) return false;
        var title = Title(file);
        await train.AnnounceAsync("Christmas music", title, Math.Clamp(WavSeconds(file), 8, 60));
        if (!await speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(5), ct)) return false;
        try
        {
            return await speaker.PlayAsync([file], $"music for Ask Santa: {title}", ct, santa: false) is not null;
        }
        finally
        {
            speaker.OneAtATime.Release();
        }
    }

    Saved Current
    {
        get
        {
            lock (_lock) return _saved ??= Load();
        }
    }

    public void SetEnabled(bool on)
    {
        lock (_lock)
        {
            Save(Current with { Enabled = on });
            if (on) Plan(DateTime.Now);
        }
        log.LogInformation("Idle surprises {State} from the dashboard", on ? "on" : "off");
        if (!on) Interrupt();
    }

    /// <summary>The dashboard's 24h switch: on, the surprises run at any hour; off, between From and To again.</summary>
    public void SetAllDay(bool on)
    {
        lock (_lock)
        {
            Save(Current with { AllDay = on });
            Plan(DateTime.Now);
        }
        log.LogInformation("Idle surprises' 24h switch {State} from the dashboard: {Hours}", on ? "on" : "off",
            on ? "at any hour, except in sleep mode" : $"from {From} to {To}");
    }

    /// <summary>The dashboard's hours, HH:mm. Null if they're fine, else what's wrong with them.</summary>
    public string? SetHours(string from, string to)
    {
        if (!TimeOnly.TryParseExact(from?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var f))
            return "From must be a time such as 08:00";
        if (!TimeOnly.TryParseExact(to?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return "To must be a time such as 20:00";
        if (f == t) return "From and To can't be the same time";
        lock (_lock)
        {
            Save(Current with { From = f.ToString("HH:mm", CultureInfo.InvariantCulture), To = t.ToString("HH:mm", CultureInfo.InvariantCulture) });
            Plan(DateTime.Now);
        }
        log.LogInformation("Idle surprises' hours set from the dashboard: {From} to {To}", From, To);
        return null;
    }

    /// <summary>
    /// The dashboard's town for the weather report, found with Open-Meteo's place search; empty goes back to the
    /// settings' home, if they have one. Null if it worked, else why not.
    /// </summary>
    public async Task<string?> SetHomeAsync(string? town, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(town))
        {
            lock (_lock) Save(Current with { Home = null });
            log.LogInformation("Weather report's home cleared from the dashboard");
            return null;
        }
        if (town.Trim().Length > 80) return "That's a very long name for a town";
        HomePlace? found;
        try
        {
            found = await weather.FindAsync(town, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            log.LogInformation("Couldn't look up {Town}: {Message}", town, ex.Message);
            return "Couldn't reach Open-Meteo's place search just now: is the Pi online?";
        }
        if (found is null) return $"Open-Meteo doesn't know a place called \"{town.Trim()}\". Try the town's name in English, or a bigger town nearby.";
        lock (_lock) Save(Current with { Home = found });
        log.LogInformation("Weather report's home set from the dashboard: {Home}", found.Label);
        return null;
    }

    void Save(Saved saved)
    {
        _saved = saved;
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(saved));
    }

    /// <summary>A letter, a run or a grown-up needs the station: the surprise playing now stops, and the next waits a while.</summary>
    public void Interrupt()
    {
        lock (_lock)
        {
            _quietUntil = DateTime.Now.AddMinutes(_o.QuietAfterMinutes);
            try { _playing?.Cancel(); }
            catch (ObjectDisposedException) { } // it had just finished
        }
    }

    /// <summary>For the dashboard: on or off, the hours or 24h, and when the next ones are due.</summary>
    public object View()
    {
        var now = DateTime.Now;
        lock (_lock)
        {
            return new
            {
                enabled = Current.Enabled,
                from = From,
                to = To,
                allDay = Current.AllDay,
                inHours = InHours(now),
                asleep = sleep.Asleep,
                nextBoard = Current.Enabled && InHours(now) ? (DateTime?)Later(_nextBoard) : null,
                nextSpeak = Current.Enabled && InHours(now) ? (DateTime?)Later(_nextSpeak) : null,
                nextSong = Current.Enabled && InHours(now) && _nextSong < _nextSpeak ? (DateTime?)Later(_nextSong) : null,
                playing = _playing is not null,
                last = _last is { } l ? new { kind = l.Kind.ToString(), what = l.What, at = l.At } : null,
                weatherHome = Home?.Label,
                homeTown = Current.Home?.Name ?? weather.SettingsHome?.Name,
                homeFromSettings = Current.Home is null && weather.SettingsHome is not null,
                weather = weather.Enabled,
                volume = speaker.State.IdleVolume,
                speakersOff = speaker.Off,
            };
        }

        DateTime Later(DateTime at) => at > _quietUntil ? at : _quietUntil;
    }

    /// <summary>
    /// The dashboard's "Try one now": a surprise straight away, whatever the hour and whether they're on, or the
    /// reason it can't. <paramref name="kind"/> null picks one at random.
    /// </summary>
    public async Task<string?> TryAsync(SurpriseKind? kind, CancellationToken ct)
    {
        if (sleep.Asleep) return $"The North Pole is asleep: sleep mode is on {sleep.UntilText}";
        if (BusyWhy() is { } busy) return busy;
        // With the speakers switched off, only the board can surprise anyone.
        if (speaker.Off && kind is not (null or SurpriseKind.Board)) return "Santa's speakers are switched off: switch them on first";
        var pick = kind ?? (speaker.Off ? SurpriseKind.Board : Pick(Available(speaking: true)));
        if (pick != SurpriseKind.Board && !Available(speaking: true).Any(a => a.Kind == pick))
            return $"No {Name(pick)} surprise just now: {NotNow(pick)}";
        await RunAsync(pick, ct);
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Anything else going round the line counts as busy; an idle surprise's own spin doesn't stop itself.
        train.RunProgress += p =>
        {
            if (p.WishId != _spin && p.Stage is MailStage.Accepted or MailStage.Fetching or MailStage.Loading) Interrupt();
        };
        // Sleep mode: a surprise playing stops; on waking, the next ones are planned from then.
        sleep.Changed += asleep =>
        {
            if (asleep) Interrupt();
            else lock (_lock) Plan(DateTime.Now);
        };
        Plan(DateTime.Now);
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await tick.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = DateTime.Now;
                if (!Current.Enabled || sleep.Asleep || !InHours(now)) continue;
                if (BusyWhy() is not null)
                {
                    lock (_lock) _quietUntil = now.AddMinutes(_o.QuietAfterMinutes);
                    continue;
                }
                if (now < _quietUntil) continue;
                if (speaker.Off)
                {
                    // The speakers are switched off: only the board's lines; the speaker surprises and songs wait, and
                    // start again a while after the speakers come back on.
                    if (now >= _nextSpeak) _nextSpeak = now.AddMinutes(Between(_o.SpeakMinMinutes / 2, _o.SpeakMinMinutes));
                    _nextSong = DateTime.MaxValue;
                }
                if (now >= _nextSpeak)
                {
                    await RunAsync(Pick(Available(speaking: true)), stoppingToken);
                    // Counted from when it ended, so a long one (a carol, a spin round the line) doesn't eat the song.
                    var done = DateTime.Now;
                    var gap = Between(_o.SpeakMinMinutes, _o.SpeakMaxMinutes);
                    _nextSpeak = done.AddMinutes(gap);
                    // A song halfway along, give or take a tenth of the gap.
                    _nextSong = _o.SongsBetween ? done.AddMinutes(gap * Between(0.4, 0.6)) : DateTime.MaxValue;
                    _nextBoard = Max(_nextBoard, done.AddMinutes(1));
                }
                else if (now >= _nextSong)
                {
                    _nextSong = DateTime.MaxValue;
                    await RunAsync(SurpriseKind.Music, stoppingToken);
                    _nextBoard = Max(_nextBoard, DateTime.Now.AddMinutes(1));
                }
                else if (now >= _nextBoard)
                {
                    await RunAsync(SurpriseKind.Board, stoppingToken);
                    _nextBoard = now.AddMinutes(Between(_o.BoardMinMinutes, _o.BoardMaxMinutes));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "An idle surprise went wrong");
            }
        }
    }

    void Plan(DateTime now)
    {
        _nextBoard = now.AddMinutes(Between(1, _o.BoardMinMinutes));
        _nextSpeak = now.AddMinutes(Between(_o.SpeakMinMinutes / 2, _o.SpeakMinMinutes));
        _nextSong = DateTime.MaxValue; // the first song comes after the first speaker surprise
    }

    // ---- What's possible now --------------------------------------------------------------------------------------

    /// <summary>Why the station isn't free for a surprise, or null when it is.</summary>
    string? BusyWhy()
    {
        var s = train.State;
        if (s is { Busy: true }) return s.IdleTrip ? "the train is out for a spin" : "the train is on a run";
        if (s is { Driving: true }) return "an elf is driving the train";
        if (s is { DryRun: true }) return "a dry run is on";
        var today = Calendar.Today;
        if (store.Query(ws => ws.Where(w => w.Day == today && w.Status is not (WishStatus.Answered or WishStatus.Failed))).Count > 0)
            return "a letter is on its way";
        if (speaker.OneAtATime.CurrentCount == 0) return "someone is on Santa's speakers";
        if (speaker.InChat) return "Santa is chatting";
        if (speaker.InQuiz) return "Santa's quiz is on";
        return null;
    }

    /// <summary>In their hours, or at any hour with the 24h switch on. Sleep mode is checked on its own.</summary>
    bool InHours(DateTime now)
    {
        if (Current.AllDay) return true;
        var from = Time(From, new TimeOnly(8, 0));
        var to = Time(To, new TimeOnly(20, 0));
        var t = TimeOnly.FromDateTime(now);
        return from <= to ? t >= from && t < to : t >= from || t < to;
    }

    /// <summary>The speaker surprises that make sense right now, each with how often it comes up.</summary>
    List<(SurpriseKind Kind, int Weight)> Available(bool speaking)
    {
        var list = new List<(SurpriseKind, int)> { (SurpriseKind.Music, 20), (SurpriseKind.Trivia, 25), (SurpriseKind.Wave, 5) };
        if (weather.Enabled) list.Add((SurpriseKind.Weather, 10));
        if (_countedDown != Calendar.Today) list.Add((SurpriseKind.Countdown, 10));
        if (Sound("sleigh-flyover.wav") is not null) list.Add((SurpriseKind.Rudolph, 8));
        if (Sound("workshop.wav") is not null) list.Add((SurpriseKind.Workshop, 7));
        if (WishPromptDue()) list.Add((SurpriseKind.WishPrompt, 8));
        if (CipherNudge() is not null) list.Add((SurpriseKind.Cipher, 7));
        if (SpinPossible()) list.Add((SurpriseKind.Spin, 12));
        return list;
    }

    string NotNow(SurpriseKind kind) => kind switch
    {
        SurpriseKind.Spin => "the real train must be awake and resting, with the signal box sure where it is",
        SurpriseKind.WishPrompt => "the post office is closed, or everyone has sent today's wish",
        SurpriseKind.Cipher => "no Elf Cipher card is waiting or unsolved",
        SurpriseKind.Countdown => "Santa has counted down once today already",
        SurpriseKind.Rudolph or SurpriseKind.Workshop => "its sound isn't there",
        SurpriseKind.Weather => "the weather is switched off in the settings",
        _ => "not available",
    };

    static SurpriseKind Pick(List<(SurpriseKind Kind, int Weight)> list)
    {
        var roll = Random.Shared.Next(list.Sum(k => k.Weight));
        foreach (var (kind, weight) in list)
        {
            if (roll < weight) return kind;
            roll -= weight;
        }
        return list[0].Kind;
    }

    bool SpinPossible() => train.TrainCanGo && train.State is { DryRun: false, Driving: false, Busy: false } s
        && s.Position != TrainPosition.Unknown;

    bool WishPromptDue()
    {
        if (cipher.Mail(DateTime.Now) is not (true, _)) return false;
        var today = Calendar.Today;
        return _hq.Family.Any(c => !c.UnlimitedWishes
            && store.Query(ws => ws.Where(w => w.ChildId == c.Id && w.Day == today)).Count < _hq.WishesPerDay + family.ExtraWishesToday(c.Id, today));
    }

    /// <summary>What to say about the Elf Cipher, if a card is waiting at the North Pole or unsolved; null otherwise.</summary>
    (string Spoken, string Board)? CipherNudge()
    {
        var kid = cipher.KidView(DateTime.Now);
        if (!kid.On) return null;
        if (kid.Waiting.Count > 0)
            return (FixedLines.CipherWaiting.Text, "A card is waiting!");
        if (kid.Cards.Any(c => c.State == "solving"))
            return (FixedLines.CipherSolving.Text, "Can you crack it?");
        return null;
    }

    // ---- The surprises ---------------------------------------------------------------------------------------------

    /// <summary>A line on the board on its own shows this long, with the mailbox flag up beside it.</summary>
    const int BoardLineSeconds = 15;

    /// <summary>The most a speaker surprise keeps the flag up, in case it never says it's done: the longest carol and then some.</summary>
    const int SpeakerFlagSeconds = 180;

    async Task RunAsync(SurpriseKind kind, CancellationToken stoppingToken)
    {
        using var playing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_lock) _playing = playing;
        var ct = playing.Token;
        // The mailbox flag goes up while a surprise on Santa's speakers plays, so it shows from across the room too, and
        // comes down when it's done or stopped. A board line raises it for as long as it shows (BoardOnlyAsync); the wave
        // and the spin move the flag and the train themselves.
        var flag = kind is not (SurpriseKind.Board or SurpriseKind.Wave or SurpriseKind.Spin);
        try
        {
            if (flag) await FlagAsync(SpeakerFlagSeconds);
            var what = kind switch
            {
                SurpriseKind.Board => await BoardOnlyAsync(ct),
                SurpriseKind.Music => await MusicAsync(ct),
                SurpriseKind.Trivia => await TriviaAsync(ct),
                SurpriseKind.Weather => await WeatherAsync(ct),
                SurpriseKind.Countdown => await CountdownAsync(ct),
                SurpriseKind.Rudolph => await SoundThenSayAsync("sleigh-flyover.wav", "Rudolph flying over",
                    ("Look up!", "Rudolph is flying over the house!"), FixedLines.Rudolph.Text, ct),
                SurpriseKind.Workshop => await SoundThenSayAsync("workshop.wav", "the elves' workshop",
                    ("Elves at work", "Tap tap tap... the elves are busy in the workshop!"), FixedLines.Workshop.Text, ct),
                SurpriseKind.Wave => await WaveAsync(ct),
                SurpriseKind.WishPrompt => await SayWithBoardAsync(FixedLines.WishNudge.Text, ("Wish today?", "Scan your card at the mailbox!"), "a nudge to send today's wish", ct),
                SurpriseKind.Cipher => CipherNudge() is { } nudge
                    ? await SayWithBoardAsync(nudge.Spoken, ("Elf Cipher", nudge.Board), "an Elf Cipher nudge", ct)
                    : null,
                SurpriseKind.Spin => await SpinAsync(ct),
                _ => null,
            };
            if (what is not null)
            {
                lock (_lock) _last = (kind, what, DateTimeOffset.Now);
                log.LogInformation("Idle surprise: {What}", what);
            }
            else log.LogInformation("Idle surprise: the {Kind} came to nothing this time", Name(kind));
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            log.LogInformation("The idle surprise stopped: the station is needed");
        }
        finally
        {
            lock (_lock) _playing = null;
            if (flag) await FlagAsync(0); // the signal box leaves it alone if a run has taken it over
        }
    }

    /// <summary>The mailbox flag up for at most <paramref name="seconds"/> for a surprise, or down with 0.</summary>
    Task FlagAsync(int seconds) => train.SendCommandAsync(TrainCommandKind.Flag, seconds: seconds);

    /// <summary>A line on the board on its own: the countdown, the weather, a joke, a greeting, or a nudge.</summary>
    async Task<string?> BoardOnlyAsync(CancellationToken ct)
    {
        var options = new List<Func<Task<(string, string)?>>>
        {
            () => Task.FromResult<(string, string)?>(("Ho ho ho!", Calendar.Countdown(Calendar.Today, _hq.PresentsOn))),
            () => Task.FromResult<(string, string)?>(Greetings[Random.Shared.Next(Greetings.Length)]),
            async () =>
            {
                var item = await trivia.NextAsync(ct);
                return (Fit(item.Board, "Santa says..."), item.Answer.Length > 0 ? $"{item.Text} ... {item.Answer}" : item.Text);
            },
        };
        if (weather.Enabled)
        {
            options.Add(async () => await weather.NorthPoleAsync(ct) is { } np ? ("North Pole", np.Board) : null);
            if (Home is { } place)
                options.Add(async () => await weather.HomeAsync(place, ct) is { } home ? (Fit(home.Place, "At home"), home.Board) : null);
        }
        if (WishPromptDue()) options.Add(() => Task.FromResult<(string, string)?>(("Wish today?", "Scan your card at the mailbox!")));
        if (CipherNudge() is { } nudge) options.Add(() => Task.FromResult<(string, string)?>(("Elf Cipher", nudge.Board)));

        var line = await options[Random.Shared.Next(options.Count)]();
        if (line is not { } shown) return null;
        await FlagAsync(BoardLineSeconds); // the flag beside the line, both down together
        await train.AnnounceAsync(shown.Item1, shown.Item2, BoardLineSeconds);
        return $"the board: {shown.Item1} / {shown.Item2}";
    }

    static readonly (string, string)[] Greetings =
    [
        ("Merry Christmas!", "from the North Pole"),
        ("Ho ho ho!", "The elves say hello!"),
        ("Reindeer report", "All eight resting, and Rudolph polishing his nose."),
        ("Elves at work", "Wrapping, painting, and a little bit of singing."),
        ("North Pole Mail", "Every letter matters to Santa."),
        ("Snow forecast", "Plenty of it, as always!"),
    ];

    async Task<string?> MusicAsync(CancellationToken ct)
    {
        var builtIn = Directory.Exists(SoundsDir) ? Directory.GetFiles(SoundsDir, "carol-*.wav") : [];
        var ownDir = Path.Combine(Path.GetFullPath(_hq.DataDirectory), _o.Music);
        var own = Directory.Exists(ownDir) ? Directory.GetFiles(ownDir, "*.wav") : [];
        var all = builtIn.Concat(own).ToArray();
        if (all.Length == 0) return await TriviaAsync(ct); // no music at all: a joke instead
        var file = NextSong(all);
        var title = Title(file);
        await train.AnnounceAsync("Christmas music", title, Math.Clamp(WavSeconds(file), 8, 60));
        return await PlayAsync([file], $"music: {title}", santa: false, ct) ? $"music: {title}" : null;
    }

    /// <summary>
    /// The next song from a shuffled pile of all of them, so each plays once before any plays again, and a new pile never
    /// starts with the one that just ended the last. A file that's gone since the pile was dealt is skipped.
    /// </summary>
    string NextSong(string[] all)
    {
        lock (_lock)
        {
            while (_songs.TryDequeue(out var next))
                if (all.Contains(next)) return _lastSong = next;
            var deck = all.OrderBy(_ => Random.Shared.Next()).ToList();
            if (deck.Count > 1 && deck[0] == _lastSong) (deck[0], deck[^1]) = (deck[^1], deck[0]);
            foreach (var f in deck.Skip(1)) _songs.Enqueue(f);
            return _lastSong = deck[0];
        }
    }

    async Task<string?> TriviaAsync(CancellationToken ct)
    {
        var item = await trivia.NextAsync(ct);
        var board = Fit(item.Board, item.Kind == "riddle" ? "Riddle time!" : item.Kind == "joke" ? "Santa's joke!" : "Did you know?");
        await train.AnnounceAsync(board, item.Text, 25);
        var opener = item.Kind switch
        {
            "fact" => "Here's a Christmas fact! ",
            "riddle" => "Here's a riddle for you! ",
            _ => "Ho ho ho! ",
        };
        if (!await SayAsync(opener + item.Text, $"a {item.Kind}", ct)) return null;
        if (item.Answer.Length > 0)
        {
            var wait = item.Kind == "riddle" ? 8 : 2;
            if (item.Kind == "riddle") await train.AnnounceAsync("Riddle time!", $"The answer in {wait} seconds...", wait + 1);
            await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            await train.AnnounceAsync(item.Kind == "riddle" ? "The answer:" : "Ho ho ho!", item.Answer, 15);
            await SayAsync(item.Kind == "riddle" ? $"The answer is... {item.Answer}" : item.Answer, $"the {item.Kind}'s answer", ct);
        }
        return $"a {item.Kind}: {item.Text}";
    }

    async Task<string?> WeatherAsync(CancellationToken ct)
    {
        var np = await weather.NorthPoleAsync(ct);
        var home = await weather.HomeAsync(Home, ct);
        if (np is null && home is null) return await TriviaAsync(ct); // no weather today: a joke instead
        var words = "Here's Santa's weather report! ";
        if (np is not null)
        {
            words += $"At the North Pole, it's {np.Spoken}. " + (np.Words.Contains("snow") ? "Perfect weather for the reindeer! "
                : np.TemperatureC <= -20 ? "Brrr! The elves are wearing two hats today. " : "The reindeer are ready to fly! ");
            await train.AnnounceAsync("North Pole", np.Board, 12);
        }
        if (home is not null) words += $"And at home in {home.Place}, it's {home.Spoken}.";
        var spoke = await SayAsync(words, "the weather report", ct);
        if (home is not null) await train.AnnounceAsync(Fit(home.Place, "At home"), home.Board, 12);
        return spoke ? "the weather report" : null;
    }

    async Task<string?> CountdownAsync(CancellationToken ct)
    {
        var sleeps = BigDay.SleepsTo(Calendar.Today, _hq.PresentsOn);
        var day = BigDay.Name(_hq.PresentsOn);
        var words = sleeps switch
        {
            0 => FixedLines.BigDay.Text,
            1 => FixedLines.OneMoreSleep(day),
            _ => $"Ho ho ho! Only {sleeps} sleeps until {day}! The elves are busy in the workshop, and the reindeer are practising their flying.",
        };
        await train.AnnounceAsync("Ho ho ho!", Calendar.Countdown(Calendar.Today, _hq.PresentsOn), 15);
        if (!await SayLineAsync(words, "the countdown", ct)) return null;
        _countedDown = Calendar.Today;
        return "the countdown";
    }

    async Task<string?> SoundThenSayAsync(string sound, string what, (string Top, string Bottom) board, string line, CancellationToken ct)
    {
        if (Sound(sound) is not { } file) return null;
        await train.AnnounceAsync(board.Top, board.Bottom, Math.Clamp(WavSeconds(file) + 6, 8, 30));
        if (!await PlayAsync([file], what, santa: false, ct)) return null;
        await SayLineAsync(line, what, ct);
        return what;
    }

    async Task<string?> WaveAsync(CancellationToken ct)
    {
        await train.AnnounceAsync("Hello from the", "mailbox!", 8);
        await train.SendCommandAsync(TrainCommandKind.Wave);
        await SayLineAsync(FixedLines.Wave.Text, "the mailbox waving", ct);
        return "the mailbox waving";
    }

    async Task<string?> SayWithBoardAsync(string words, (string Top, string Bottom) board, string what, CancellationToken ct)
    {
        await train.AnnounceAsync(board.Top, board.Bottom, 15);
        return await SayLineAsync(words, what, ct) ? what : null;
    }

    /// <summary>The real train out for a spin: a lap, or to the other station. The signal box says no if it can't.</summary>
    async Task<string?> SpinAsync(CancellationToken ct)
    {
        if (!SpinPossible()) return await TriviaAsync(ct);
        var trip = Random.Shared.Next(2) == 0 ? IdleTrip.Lap : IdleTrip.HalfLoop;
        await SayLineAsync(FixedLines.Spin.Text, "the train's spin", ct);
        var id = Guid.NewGuid();
        _spin = id;
        await train.SpinAsync(id, trip);
        return $"the train's spin ({(trip == IdleTrip.Lap ? "a lap" : "half a loop")})";
    }

    // ---- Speaking and playing --------------------------------------------------------------------------------------

    /// <summary>
    /// One of Santa's fixed lines (<see cref="FixedLines"/>), when the speakers are free: its recording when there is one,
    /// kept for next time, or else Piper's voice. False if he couldn't.
    /// </summary>
    async Task<bool> SayLineAsync(string line, string what, CancellationToken ct) =>
        voice.Recording(line) is { } recording
            ? await PlayAsync([recording], what, santa: true, ct)
            : await SayAsync(line, what, ct);

    /// <summary>Santa says it, in Piper's voice (free, offline), when the speakers are free. False if he couldn't.</summary>
    async Task<bool> SayAsync(string words, string what, CancellationToken ct)
    {
        var name = $"surprise-{Guid.NewGuid():N}.wav";
        var file = await voice.SynthesizeAsync(name, words, ct, santa: false);
        if (file is null || voice.PathOf(file) is not { } path) return false;
        try
        {
            return await PlayAsync([path], what, santa: true, ct);
        }
        finally
        {
            try { System.IO.File.Delete(path); }
            catch (IOException) { } // still open somewhere: a leftover does no harm
        }
    }

    async Task<bool> PlayAsync(IReadOnlyList<string> files, string what, bool santa, CancellationToken ct)
    {
        if (!_hq.Voice.PlayOnStation) return false;
        if (!await speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(2), ct)) return false;
        try
        {
            await using var level = await speaker.IdleVolumeAsync(true, ct); // the surprises' own volume, then back
            return await speaker.PlayAsync(files, $"a surprise: {what}", ct, santa) is not null;
        }
        finally
        {
            speaker.OneAtATime.Release();
        }
    }

    // ---- Small helpers ---------------------------------------------------------------------------------------------

    static string SoundsDir => Path.Combine(AppContext.BaseDirectory, "sounds");

    static string? Sound(string name) => System.IO.File.Exists(Path.Combine(SoundsDir, name)) ? Path.Combine(SoundsDir, name) : null;

    /// <summary>"carol-jingle-bells.wav" → "Jingle Bells"; your own files by their names.</summary>
    static string Title(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        if (name.StartsWith("carol-", StringComparison.Ordinal))
        {
            name = name[6..];
            if (CarolTitles.TryGetValue(name, out var title)) return title;
        }
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('-', ' ').Replace('_', ' '));
    }

    /// <summary>
    /// The built-in carols whose titles a file name can't spell: small words, apostrophes, commas, Polish letters. The
    /// board takes the accents off itself; the rest are made from the name ("silent-night" → "Silent Night").
    /// </summary>
    static readonly Dictionary<string, string> CarolTitles = new()
    {
        ["we-wish-you-a-merry-christmas"] = "We Wish You a Merry Christmas",
        ["deck-the-halls"] = "Deck the Halls",
        ["o-come-all-ye-faithful"] = "O Come, All Ye Faithful",
        ["hark-the-herald-angels-sing"] = "Hark! The Herald Angels Sing",
        ["god-rest-ye-merry-gentlemen"] = "God Rest Ye Merry, Gentlemen",
        ["joy-to-the-world"] = "Joy to the World",
        ["the-holly-and-the-ivy"] = "The Holly and the Ivy",
        ["away-in-a-manger"] = "Away in a Manger",
        ["ding-dong-merrily-on-high"] = "Ding Dong Merrily on High",
        ["angels-we-have-heard-on-high"] = "Angels We Have Heard on High",
        ["o-little-town-of-bethlehem"] = "O Little Town of Bethlehem",
        ["once-in-royal-davids-city"] = "Once in Royal David's City",
        ["it-came-upon-the-midnight-clear"] = "It Came Upon the Midnight Clear",
        ["coventry-carol"] = "The Coventry Carol",
        ["carol-of-the-bells"] = "Carol of the Bells",
        ["wsrod-nocnej-ciszy"] = "Wśród nocnej ciszy",
        ["dzisiaj-w-betlejem"] = "Dzisiaj w Betlejem",
        ["lulajze-jezuniu"] = "Lulajże, Jezuniu",
    };

    /// <summary>A board line: the text if it fits the board's 16 characters, otherwise the fallback.</summary>
    static string Fit(string? text, string fallback) => text is { Length: > 0 and <= 16 } ? text : fallback;

    /// <summary>How long a WAV plays, from its header's byte rate; 20 s if it can't tell.</summary>
    static double WavSeconds(string file)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(file);
            var header = new byte[44];
            if (stream.Read(header, 0, 44) < 44) return 20;
            var byteRate = BitConverter.ToInt32(header, 28);
            return byteRate > 0 ? (stream.Length - 44) / (double)byteRate : 20;
        }
        catch (IOException)
        {
            return 20;
        }
    }

    static double Between(double min, double max) => min + Random.Shared.NextDouble() * Math.Max(0, max - min);

    static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    static TimeOnly Time(string? text, TimeOnly fallback) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : fallback;

    public static string Name(SurpriseKind kind) => kind switch
    {
        SurpriseKind.WishPrompt => "wish nudge",
        SurpriseKind.Cipher => "Elf Cipher",
        _ => kind.ToString().ToLowerInvariant(),
    };

    Saved Load()
    {
        try
        {
            if (System.IO.File.Exists(File) && JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File)) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File} ({Message}): idle surprises stay off", File, ex.Message);
        }
        return new Saved(false);
    }

    /// <param name="From">The dashboard's hours, HH:mm; null keeps the settings' (Surprises:From and Surprises:To).</param>
    /// <param name="Home">The dashboard's town for the weather report; null keeps the settings' home.</param>
    /// <param name="AllDay">The 24h switch: at any hour, except in sleep mode. Off in a file saved before it existed.</param>
    sealed record Saved(bool Enabled, string? From = null, string? To = null, HomePlace? Home = null, bool AllDay = false);
}
