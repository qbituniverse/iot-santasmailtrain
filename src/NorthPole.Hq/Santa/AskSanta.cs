using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Wishes;
using NorthPole.Messaging;

namespace NorthPole.Hq.Santa;

/// <summary>One question in the dashboard's log, with Santa's answer.</summary>
/// <param name="Chat">The chat it was part of.</param>
/// <param name="Actions">What Santa did along the way: a joke, the weather, a song...</param>
/// <param name="HeadsUp">What Santa thought the grown-ups should know.</param>
/// <param name="Note">How it went when Claude didn't answer: a goodbye, the day's limit, a problem.</param>
public sealed record AskedQuestion(Guid Chat, DateTimeOffset At, string Question, string? Answer,
    IReadOnlyList<string>? Actions = null, string? HeadsUp = null, TokenUsage? Usage = null, string? Note = null);

/// <summary>
/// Ask Santa: someone says "Hello Santa" at the station, or a grown-up presses Talk to Santa on the dashboard, and Santa
/// chats. The mailbox flag goes up and a chime plays; Santa's ears (the northpole-ears service) record one question at a
/// time and turn it into words on the Pi; Claude answers as Santa (<see cref="SantaChat"/>), and Piper speaks each
/// sentence as it comes. After each answer Santa listens a few seconds more for the next question, without the wake word.
/// The chat ends on silence, a goodbye, the day's limit, or anything that needs the station: a letter, sleep mode, the
/// speakers or the microphone switched off. Then the flag comes down.
/// <para>The microphone's switch and hours are the dashboard's; the ears listen for the wake word only while it's on, in
/// its hours, and the station is free and quiet (the microphone shares the room with Santa's speakers). Talk to Santa
/// starts a chat whatever the switch and the hours. Every question and answer is kept a while for the dashboard.</para>
/// </summary>
public sealed partial class AskSanta(
    IOptions<HqOptions> options,
    MqttLink mqtt,
    MailTrainClient train,
    StationSpeaker speaker,
    SantaVoice voice,
    SantaChat brain,
    IdleSurprises surprises,
    SleepMode sleep,
    WishStore store,
    ILogger<AskSanta> log) : BackgroundService
{
    /// <summary>How long the flag stays up at most, in case HQ never lowers it; every question puts it up afresh.</summary>
    const int FlagSeconds = 120;

    /// <summary>How long Whisper may take on the Pi, on top of the question itself.</summary>
    const double ThinkingSeconds = 30;

    /// <summary>
    /// After Santa's answer, the wait before listening for the next question: the sound card plays on a moment after
    /// aplay returns, and the room's echo of him follows. A quarter of a second was too short at the station: the ears
    /// caught the tail of his voice. Anything wordless they still hear, they let go and keep listening.
    /// </summary>
    static readonly TimeSpan EchoSettles = TimeSpan.FromMilliseconds(700);

    static readonly string[] Goodbyes =
    [
        "Ho ho ho! Goodbye for now, and Merry Christmas!",
        "Bye bye! The reindeer send their love. Ho ho ho!",
        "Goodbye! It was lovely to talk. The elves and I will be right here.",
    ];

    const string TooMany = "Ho ho ho! The elves need me in the workshop now. Let's talk again tomorrow!";
    const string NoBrain = "Ho ho ho! I'd love to chat, but my magic radio needs the elves to look at it. Ask a grown-up to check!";
    const string Crackling = "Oh dear, my magic radio is crackling. Let's try again in a little while!";

    readonly HqOptions _hq = options.Value;
    readonly AskSantaOptions _o = options.Value.AskSanta;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<Guid, TaskCompletionSource<EarsHeard>> _turns = new();
    Saved? _saved;
    List<AskedQuestion>? _asked;
    EarsStatus? _ears;
    DateTimeOffset? _earsSeen;
    EarsSettings? _told;
    Chat? _chat;
    (DateTimeOffset At, string? Ignored)? _lastWake;
    CancellationToken _stopping;

    string SettingsFile => Path.Combine(Path.GetFullPath(_hq.DataDirectory), "ask-santa.json");
    string LogFile => Path.Combine(Path.GetFullPath(_hq.DataDirectory), "ask-santa-log.json");

    Saved Current
    {
        get
        {
            lock (_lock) return _saved ??= LoadSettings();
        }
    }

    /// <summary>The dashboard's microphone switch: whether Santa listens for "Hello Santa".</summary>
    public bool Enabled => Current.Enabled;

    public string From => Current.From ?? _o.From;
    public string To => Current.To ?? _o.To;

    /// <summary>A chat is going on.</summary>
    public bool Chatting
    {
        get
        {
            lock (_lock) return _chat is not null;
        }
    }

    /// <summary>
    /// Someone asked for the quiz in a chat: the chat is over, and the quiz (<see cref="SantaQuiz"/>) takes the station.
    /// </summary>
    public event Action? QuizWanted;

    /// <summary>
    /// Why nothing can use the station's speakers and microphone now (a chat, the quiz, a letter...), or null. With
    /// <paramref name="ignoreChat"/>, the chat going on now doesn't count: it's about to end.
    /// </summary>
    public string? StationWhyNot(bool ignoreChat = false) => WhyNot(byVoice: false, ignoreChat);

    /// <summary>Tells the ears at once whether to listen for "Hello Santa", say as a quiz starts or ends.</summary>
    public void RefreshEars() => _ = TellEarsAsync();

    /// <summary>The dashboard: the microphone on or off, and its hours (HH:mm). Null leaves that part as it is.</summary>
    public string? Set(bool? on, string? from, string? to)
    {
        if (from is not null && !IsTime(from)) return "From must be a time such as 08:00";
        if (to is not null && !IsTime(to)) return "To must be a time such as 20:00";
        if (from is not null && to is not null && Normal(from) == Normal(to)) return "From and To can't be the same time";
        lock (_lock)
        {
            _saved = Current with
            {
                Enabled = on ?? Current.Enabled,
                From = from is null ? Current.From : Normal(from),
                To = to is null ? Current.To : Normal(to),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(_saved));
        }
        log.LogInformation("Ask Santa set from the dashboard: microphone {State}, from {From} to {To}",
            Current.Enabled ? "on" : "off", From, To);
        if (on == false) Interrupt("the microphone was switched off");
        _ = TellEarsAsync();
        return null;
    }

    /// <summary>The dashboard's Talk to Santa: a chat straight away, whatever the switch and the hours. Null if it started,
    /// else why not.</summary>
    public string? Talk()
    {
        if (WhyNot(byVoice: false) is { } why) return why;
        return Start(byVoice: false) ? null : "Santa is already chatting";
    }

    /// <summary>The dashboard's End chat, or anything that needs the station: the chat stops at once.</summary>
    public void Interrupt(string why)
    {
        Chat? chat;
        lock (_lock) chat = _chat;
        if (chat is null || chat.Stop.IsCancellationRequested) return;
        log.LogInformation("Ask Santa: the chat ends, as {Why}", why);
        chat.EndedBecause = why;
        try { chat.Stop.Cancel(); }
        catch (ObjectDisposedException) { } // it had just ended
    }

    /// <summary>What Claude's answers have cost, for the workshop's Costs drawer.</summary>
    public IReadOnlyList<(DateOnly Day, TokenUsage Usage)> Usages()
    {
        lock (_lock)
            return Asked.Where(q => q.Usage is not null)
                .Select(q => (DateOnly.FromDateTime(q.At.LocalDateTime), q.Usage!)).ToList();
    }

    /// <summary>For the dashboard's Microphone section.</summary>
    public object View()
    {
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            var today = Calendar.Today;
            var todays = Asked.Where(q => DateOnly.FromDateTime(q.At.LocalDateTime) == today).ToList();
            var earsOnline = _ears is { Online: true };
            return new
            {
                enabled = Current.Enabled,
                from = From,
                to = To,
                inHours = InHours(DateTime.Now),
                listening = _told?.Wake == true && earsOnline && (_ears!.WakeModel || _ears.Keyboard),
                notListening = !Current.Enabled ? null
                    : WakeWhyNot() ?? (earsOnline && !_ears!.WakeModel && !_ears.Keyboard
                        ? "there's no \"Hello Santa\" model on the Pi yet" : null),
                claude = brain.Available,
                chat = _chat is { } c
                    ? new { since = c.Started, state = c.State, questions = c.Questions, byVoice = c.ByVoice }
                    : null,
                ears = _ears is { } e
                    ? new
                    {
                        online = e.Online, wakeModel = e.WakeModel, whisper = e.Whisper, mic = e.Mic, card = e.Card,
                        problem = e.Problem, floorDb = e.FloorDb, mode = e.Mode, keyboard = e.Keyboard, seen = _earsSeen,
                    }
                    : null,
                lastWake = _lastWake is { } w ? new { at = w.At, ignored = w.Ignored } : null,
                today = new
                {
                    questions = todays.Count(q => q.Usage is not null),
                    limit = _o.QuestionsPerDay,
                    spendUsd = Math.Round(todays.Where(q => q.Usage is not null).Sum(q => q.Usage!.EstimatedCostUsd), 4),
                },
                asked = Asked.OrderByDescending(q => q.At).Take(60).Select(q => new
                {
                    chat = q.Chat, at = q.At, question = q.Question, answer = q.Answer, actions = q.Actions,
                    headsUp = q.HeadsUp, note = q.Note,
                }),
                headsUps = Asked.Where(q => !string.IsNullOrWhiteSpace(q.HeadsUp)).OrderByDescending(q => q.At)
                    .Select(q => new { at = q.At, question = q.Question, headsUp = q.HeadsUp }),
                keepDays = _o.KeepDays,
                now,
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        mqtt.On<EarsStatus>(Topics.EarsStatus, status =>
        {
            bool came;
            lock (_lock)
            {
                came = status.Online && _ears is not { Online: true };
                (_ears, _earsSeen) = (status, DateTimeOffset.Now);
            }
            if (came)
                log.LogInformation("Santa's ears are listening: wake word {Wake}, Whisper {Whisper}, microphone {Mic}",
                    status.WakeModel ? "ready" : "missing", status.Whisper ?? "none", status.Mic switch
                    {
                        true => "on", false => $"off ({status.Problem})", null => "starting",
                    });
            else if (!status.Online) log.LogWarning("Santa's ears went offline");
            return Task.CompletedTask;
        });
        mqtt.On<EarsWake>(Topics.EarsWake, OnWakeAsync);
        mqtt.On<EarsHeard>(Topics.EarsHeard, heard =>
        {
            if (_turns.TryGetValue(heard.Turn, out var waiting)) waiting.TrySetResult(heard);
            return Task.CompletedTask;
        });
        mqtt.ConnectionChanged += connected =>
        {
            if (connected) lock (_lock) _told = null; // the broker may have lost the retained settings: send them again
        };
        // A letter, or anything else going round the line, needs the station: the chat gives way at once.
        train.RunProgress += p =>
        {
            if (p.Stage is MailStage.Accepted or MailStage.Fetching or MailStage.Loading && !train.IsSpin(p.WishId))
                Interrupt("the train is off on a run");
        };
        sleep.Changed += asleep =>
        {
            if (asleep) Interrupt("sleep mode began");
        };

        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var pruned = DateOnly.MinValue;
        while (await tick.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (speaker.Off) Interrupt("Santa's speakers were switched off");
                await TellEarsAsync();
                if (pruned != Calendar.Today)
                {
                    pruned = Calendar.Today;
                    Prune();
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Ask Santa's check went wrong");
            }
        }
    }

    // ---- The ears --------------------------------------------------------------------------------------------------

    /// <summary>Tells the ears whether to listen for the wake word now, when that changes.</summary>
    async Task TellEarsAsync()
    {
        var card = string.IsNullOrWhiteSpace(_o.MicCard) ? _hq.Voice.SoundCard ?? "" : _o.MicCard.Trim();
        var measure = !Chatting && !speaker.InQuiz && speaker.OneAtATime.CurrentCount > 0;
        var want = new EarsSettings(Current.Enabled && WakeWhyNot() is null, card, _o.WakeThreshold, measure);
        lock (_lock)
        {
            if (_told == want) return;
            _told = want;
        }
        if (!await mqtt.PublishAsync(Topics.EarsSettings, want, retain: true))
            lock (_lock) _told = null; // try again on the next tick
    }

    /// <summary>Why the ears shouldn't listen for the wake word now (the switch aside), or null when they should.</summary>
    string? WakeWhyNot()
    {
        if (!InHours(DateTime.Now)) return $"outside its hours, {From} to {To}";
        if (WhyNot(byVoice: false) is { } why) return why;
        if (speaker.OneAtATime.CurrentCount == 0) return "something is playing on Santa's speakers";
        return null;
    }

    /// <summary>Why a chat can't start now, or null when it can.</summary>
    string? WhyNot(bool byVoice, bool ignoreChat = false)
    {
        if (Chatting && !ignoreChat) return "Santa is already chatting";
        if (speaker.InQuiz) return "Santa's quiz is on";
        if (!_hq.Voice.PlayOnStation) return "Santa doesn't speak at the station (Voice:PlayOnStation is off)";
        if (sleep.Asleep) return $"sleep mode is on until {sleep.To}";
        if (speaker.Off) return "Santa's speakers are switched off";
        if (byVoice && !Current.Enabled) return "the microphone is switched off";
        if (byVoice && !InHours(DateTime.Now)) return $"it's outside Ask Santa's hours, {From} to {To}";
        if (_ears is not { Online: true }) return "Santa's ears aren't running (the northpole-ears service on the Pi)";
        var s = train.State;
        if (s is { Busy: true }) return s.IdleTrip ? "the train is out for a spin" : "the train is on a run";
        if (s is { Driving: true }) return "an elf is driving the train";
        if (s is { DryRun: true }) return "a dry run is on";
        var today = Calendar.Today;
        if (store.Query(ws => ws.Where(w => w.Day == today && w.Status is not (WishStatus.Answered or WishStatus.Failed))).Count > 0)
            return "a letter is on its way";
        return null;
    }

    async Task OnWakeAsync(EarsWake wake)
    {
        var why = WhyNot(byVoice: true);
        lock (_lock) _lastWake = (DateTimeOffset.Now, why);
        if (why is not null)
        {
            log.LogInformation("Hello Santa heard (score {Score:0.00}), but not now: {Why}", wake.Score, why);
            await mqtt.PublishAsync(Topics.EarsStop, new EarsStop());
            return;
        }
        if (!Start(byVoice: true))
        {
            log.LogInformation("Hello Santa heard (score {Score:0.00}), but Santa is already chatting", wake.Score);
            await mqtt.PublishAsync(Topics.EarsStop, new EarsStop());
            return;
        }
        log.LogInformation("Hello Santa heard (score {Score:0.00}): Santa is listening", wake.Score);
    }

    // ---- The chat --------------------------------------------------------------------------------------------------

    bool Start(bool byVoice)
    {
        Chat chat;
        lock (_lock)
        {
            if (_chat is not null) return false;
            _chat = chat = new Chat(byVoice, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
        }
        speaker.InChat = true;
        surprises.Interrupt(); // a carol or a joke stops: Santa is listening
        _ = Task.Run(() => RunAsync(chat), CancellationToken.None);
        return true;
    }

    async Task RunAsync(Chat chat)
    {
        var ct = chat.Stop.Token;
        try
        {
            await TellEarsAsync(); // no wake word while the chat goes on
            await train.SendCommandAsync(TrainCommandKind.Flag, seconds: FlagSeconds);
            await train.AnnounceAsync("Ask Santa", "Santa is listening...", 10);
            await CueAsync("ask-santa-listening.wav", ct);
            var wait = _o.FirstWaitSeconds;
            while (!ct.IsCancellationRequested)
            {
                chat.State = "listening";
                var heard = await ListenAsync(wait, _o.QuestionSeconds, ct);
                if (heard?.Text is not { Length: > 0 } question)
                {
                    log.LogInformation("Ask Santa: nobody spoke ({Why}), so the chat ends", heard?.Why ?? "the ears didn't answer");
                    break;
                }
                chat.Questions++;
                await train.SendCommandAsync(TrainCommandKind.Flag, seconds: FlagSeconds);
                await train.AnnounceAsync("You asked:", question, 12, theirWords: true);
                // The question stays in the dashboard's list of questions; the log says only that one came.
                log.LogInformation("Ask Santa heard a question: {Words} words", Words(question));

                if (Goodbye().IsMatch(question) && question.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6)
                {
                    var bye = Goodbyes[Random.Shared.Next(Goodbyes.Length)];
                    await SayAsync(bye, ct);
                    Record(new AskedQuestion(chat.Id, DateTimeOffset.Now, question, bye, Note: "goodbye"));
                    break;
                }
                if (QuestionsToday() >= _o.QuestionsPerDay)
                {
                    await SayAsync(TooMany, ct);
                    Record(new AskedQuestion(chat.Id, DateTimeOffset.Now, question, TooMany,
                        Note: $"the day's limit of {_o.QuestionsPerDay} questions"));
                    break;
                }
                if (!brain.Available)
                {
                    await SayAsync(NoBrain, ct);
                    Record(new AskedQuestion(chat.Id, DateTimeOffset.Now, question, NoBrain, Note: "Claude is off"));
                    break;
                }

                chat.State = "answering";
                ChatReply reply;
                await using (var speech = new SantaSpeech(voice, speaker, log, ct, "Ask Santa"))
                {
                    try
                    {
                        reply = await brain.AnswerAsync(chat.Conversation, question, speech.Say, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        log.LogWarning("Claude couldn't answer Santa's question: {Message}", ex.Message);
                        _ = speech.Say(Crackling);
                        await speech.FinishAsync();
                        Record(new AskedQuestion(chat.Id, DateTimeOffset.Now, question, Crackling, Note: $"Claude failed: {ex.Message}"));
                        break;
                    }
                    await speech.FinishAsync();
                }
                Record(new AskedQuestion(chat.Id, DateTimeOffset.Now, question, reply.Answer, reply.Actions, reply.HeadsUp,
                    reply.Usage));
                if (reply.HeadsUp is not null) log.LogWarning("Ask Santa: a heads-up for the grown-ups, on the dashboard");
                if (reply.Song is { } song)
                {
                    chat.State = "song";
                    await surprises.PlaySongAsync(song, ct);
                }
                if (reply.StartQuiz)
                {
                    chat.StartQuiz = true;
                    chat.EndedBecause = "the quiz is starting"; // no goodbye chime: the quiz's own music follows
                    break;
                }
                if (reply.EndChat) break;
                wait = _o.FollowUpSeconds;
                await Task.Delay(EchoSettles, ct); // the speakers finish and the room's echo of Santa dies down first
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Something needed the station, or HQ is stopping.
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Ask Santa's chat went wrong");
        }
        finally
        {
            await EndAsync(chat);
        }
    }

    async Task EndAsync(Chat chat)
    {
        try
        {
            await mqtt.PublishAsync(Topics.EarsStop, new EarsStop(ChatOver: true));
            await train.SendCommandAsync(TrainCommandKind.Flag, seconds: 0); // the signal box leaves it if a run took it
            // A chat that ends of itself ends with a chime; one stopped for a letter or the night just stops.
            if (chat.EndedBecause is null && !_stopping.IsCancellationRequested)
                await CueAsync("ask-santa-done.wav", _stopping);
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested)
        {
            log.LogDebug(ex, "Ending the chat went wrong");
        }
        finally
        {
            lock (_lock) _chat = null;
            speaker.InChat = false;
            surprises.Interrupt(); // the station stays quiet a few minutes after a chat, as after a letter
            chat.Stop.Dispose();
            log.LogInformation("Ask Santa: the chat is over after {Questions} {Word}", chat.Questions,
                chat.Questions == 1 ? "question" : "questions");
            if (chat.StartQuiz) QuizWanted?.Invoke();
            await TellEarsAsync();
        }
    }

    /// <summary>
    /// Asks the ears for one question (or a quiz answer): they wait up to <paramref name="wait"/> seconds for someone to
    /// start speaking, and take up to <paramref name="most"/>. Waits for its words; null if the ears never answer.
    /// </summary>
    public async Task<EarsHeard?> ListenAsync(double wait, double most, CancellationToken ct)
    {
        var turn = Guid.NewGuid();
        var answer = new TaskCompletionSource<EarsHeard>(TaskCreationOptions.RunContinuationsAsynchronously);
        _turns[turn] = answer;
        try
        {
            if (!await mqtt.PublishAsync(Topics.EarsListen, new EarsListen(turn, wait, most), ct: ct))
                return null;
            var longest = TimeSpan.FromSeconds(wait + most + ThinkingSeconds);
            var done = await Task.WhenAny(answer.Task, Task.Delay(longest, ct));
            if (done != answer.Task)
            {
                ct.ThrowIfCancellationRequested();
                log.LogWarning("Santa's ears didn't answer within {Seconds} s", (int)longest.TotalSeconds);
                return null;
            }
            return await answer.Task;
        }
        finally
        {
            _turns.TryRemove(turn, out _);
        }
    }

    /// <summary>A fixed line in Piper's voice, on the speakers.</summary>
    async Task SayAsync(string words, CancellationToken ct)
    {
        await using var speech = new SantaSpeech(voice, speaker, log, ct, "Ask Santa");
        _ = speech.Say(words);
        await speech.FinishAsync();
    }

    /// <summary>A short chime on the speakers: Santa is listening, or the chat is over.</summary>
    async Task CueAsync(string name, CancellationToken ct)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "sounds", name);
        if (!File.Exists(file)) return;
        if (!await speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(5), ct)) return;
        try
        {
            await speaker.PlayAsync([file], "Ask Santa's chime", ct, santa: false);
        }
        finally
        {
            speaker.OneAtATime.Release();
        }
    }

    int QuestionsToday()
    {
        var today = Calendar.Today;
        lock (_lock) return Asked.Count(q => q.Usage is not null && DateOnly.FromDateTime(q.At.LocalDateTime) == today);
    }

    sealed class Chat(bool byVoice, CancellationTokenSource stop)
    {
        public Guid Id => Conversation.Id;
        public ChatConversation Conversation { get; } = new();
        public bool ByVoice { get; } = byVoice;
        public CancellationTokenSource Stop { get; } = stop;
        public DateTimeOffset Started { get; } = DateTimeOffset.Now;
        public string State { get; set; } = "starting";
        public int Questions { get; set; }
        public string? EndedBecause { get; set; }
        public bool StartQuiz { get; set; }
    }

    // ---- The log ---------------------------------------------------------------------------------------------------

    List<AskedQuestion> Asked => _asked ??= LoadLog();

    void Record(AskedQuestion asked)
    {
        lock (_lock)
        {
            Asked.Add(asked);
            SaveLog();
        }
    }

    /// <summary>Questions older than KeepDays go.</summary>
    void Prune()
    {
        var since = DateTimeOffset.Now.AddDays(-Math.Max(1, _o.KeepDays));
        lock (_lock)
        {
            if (Asked.RemoveAll(q => q.At < since) > 0) SaveLog();
        }
    }

    List<AskedQuestion> LoadLog()
    {
        try
        {
            if (File.Exists(LogFile) && JsonSerializer.Deserialize<List<AskedQuestion>>(File.ReadAllText(LogFile)) is { } list)
                return list;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File}: {Message}", LogFile, ex.Message);
        }
        return [];
    }

    void SaveLog()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        File.WriteAllText(LogFile, JsonSerializer.Serialize(_asked));
    }

    // ---- Settings --------------------------------------------------------------------------------------------------

    bool InHours(DateTime now)
    {
        var from = Time(From, new TimeOnly(8, 0));
        var to = Time(To, new TimeOnly(20, 0));
        var t = TimeOnly.FromDateTime(now);
        return from <= to ? t >= from && t < to : t >= from || t < to;
    }

    Saved LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFile) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(SettingsFile)) is { } saved)
                return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File} ({Message}): the microphone stays off", SettingsFile, ex.Message);
        }
        return new Saved(false);
    }

    /// <summary>How many words someone said: all the log may know of it, as their words never go in the log.</summary>
    internal static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    static bool IsTime(string text) =>
        TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    static string Normal(string text) =>
        TimeOnly.ParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture).ToString("HH:mm", CultureInfo.InvariantCulture);

    static TimeOnly Time(string? text, TimeOnly fallback) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : fallback;

    /// <param name="Enabled">The microphone's switch: Santa listens for "Hello Santa".</param>
    /// <param name="From">The dashboard's hours, HH:mm; null keeps the settings' (AskSanta:From and AskSanta:To).</param>
    sealed record Saved(bool Enabled, string? From = null, string? To = null);

    /// <summary>"Bye Santa", "goodbye", "that's all", "see you": the chat is over.</summary>
    [GeneratedRegex(@"^\W*(ok(ay)?\W+|well\W+)?(good\s*bye|bye(\s*bye)?|see\s+you|that'?s\s+all|no\s+thank(s|\s+you)|night\s+night|good\s*night)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Goodbye();
}
