using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Santa;
using NorthPole.Hq.Wishes;
using NorthPole.Messaging;

namespace NorthPole.Hq.Cipher;

/// <summary>
/// The Elf Cipher's day: each morning a card waits at the North Pole, the children send the train to fetch it, and once
/// it's home the card opens on their phones. Every card they crack (or the elves crack at bedtime) gives one letter of
/// the password for the Christmas Eve run. Missed days wait at the North Pole, and one run brings them all home. The
/// grown-ups can hold a day back. If the train can't go, Rudolph flies the card, as he does letters.
/// </summary>
public sealed class CipherService(
    CipherStore store,
    CipherWriter writer,
    MailTrainClient train,
    SantaVoice voice,
    MqttLink mqtt,
    IOptions<HqOptions> options,
    ILogger<CipherService> log) : BackgroundService
{
    static readonly TimeSpan FetchShown = TimeSpan.FromMinutes(3); // a finished fetch stays on the page this long
    static readonly TimeSpan LongestTripHome = TimeSpan.FromMinutes(3);

    static readonly string[] Nudges =
    [
        "Not quite, but what a splendid guess! Have another go.",
        "Hmm, that one made the elves scratch their heads too. Try again!",
        "Not this time. The elves have hints if you'd like one.",
        "Not quite. Read the card once more, nice and slowly.",
        "Not yet. Even Rudolph needs a few goes sometimes!",
    ];

    readonly CipherOptions _o = options.Value.Cipher;
    readonly HqOptions _hq = options.Value;
    readonly Lock _lock = new();
    Fetch? _fetch;
    Drafting _drafting = new(false, 0, 0, null, null);
    string? _notice = "\0"; // what the board was last told; nothing yet

    sealed class Fetch(Guid id, List<int> days)
    {
        public Guid Id { get; } = id;
        public List<int> Days { get; } = days;
        public List<string> Steps { get; } = [];
        public string Stage { get; set; } = "start";
        public DateTimeOffset? FinishedAt { get; set; }
    }

    public sealed record Drafting(bool Running, int Done, int Total, int? Current, string? Problem);

    public int Days => store.Days;

    // ---- The timetable ----------------------------------------------------------------------------------------------

    /// <summary>"12-01" as a date this year; a setting that doesn't read as month-day gets the usual day instead.</summary>
    static DateOnly MonthDay(string? monthDay, int year, int fallbackDay) =>
        DateOnly.TryParseExact($"{year}-{monthDay?.Trim()}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : new DateOnly(year, 12, fallbackDay);

    static TimeOnly Time(string? time, TimeOnly fallback) =>
        TimeOnly.TryParse(time, CultureInfo.InvariantCulture, out var t) ? t : fallback;

    DateOnly First => MonthDay(_o.FirstDay, Calendar.Today.Year, 1);
    DateOnly Last => First.AddDays(Days - 1);
    DateOnly? MailUntil => string.IsNullOrWhiteSpace(_o.MailUntil) ? null : MonthDay(_o.MailUntil, Calendar.Today.Year, 6);
    TimeOnly MorningFrom => Time(_o.MorningFrom, new TimeOnly(6, 0));
    TimeOnly Bedtime => Time(_o.Bedtime, new TimeOnly(20, 0));
    TimeOnly? EveningFrom => string.IsNullOrWhiteSpace(_o.EveningFrom) ? null : Time(_o.EveningFrom, new TimeOnly(16, 0));

    public DateOnly DateOf(int day) => First.AddDays(day - 1);

    /// <summary>Its morning has come: the card waits at the North Pole from MorningFrom on its own day.</summary>
    bool Due(CipherCard card, DateTime now)
    {
        var date = DateOf(card.Day);
        var today = DateOnly.FromDateTime(now);
        return date < today || (date == today && TimeOnly.FromDateTime(now) >= MorningFrom);
    }

    /// <summary>Cipher:Enabled: off, the cipher rests, and no card comes.</summary>
    public bool Enabled => _o.Enabled;

    bool Waiting(CipherCard card, DateTime now) => Enabled && card.Day <= Days && !card.Delivered && !card.Held && Due(card, now);

    /// <summary>A day with both jobs: the cipher's in the morning, the mail's from EveningFrom.</summary>
    bool SharedDay(DateOnly day) =>
        Enabled && EveningFrom is not null && day >= First && day <= Last && (MailUntil is not { } until || day <= until);

    /// <summary>
    /// Whether letters to Santa can go now, and if not, what the wish page says instead: the mail season is over, or
    /// it's a shared day's morning.
    /// </summary>
    public (bool Open, string? Note) Mail(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        if (MailUntil is { } until && today > until && today.Month == until.Month)
            return (false, "The North Pole post office has closed for Christmas. Santa has every one of your wishes!");
        if (SharedDay(today) && TimeOnly.FromDateTime(now) < EveningFrom)
            return (false, $"Until {EveningFrom:HH:mm} the mail train is busy with the Elf Cipher. Then the post office opens for your letter to Santa!");
        return (true, null);
    }

    /// <summary>When the elves crack an unsolved card: the bedtime after it arrived.</summary>
    DateTime CrackTime(DateTimeOffset delivered)
    {
        var at = delivered.LocalDateTime;
        var bedtime = at.Date + Bedtime.ToTimeSpan();
        return at < bedtime ? bedtime : bedtime.AddDays(1);
    }

    /// <summary>
    /// The password letter card <paramref name="day"/> wins, or null for a card past the password's length. The cards win
    /// the letters in a jumbled order (<see cref="LetterOrder"/>), so the children's pile gives nothing away before
    /// Christmas Eve, when they put it in order.
    /// </summary>
    static string? LetterFor(CipherState state, int day)
    {
        var letters = CipherCodes.Letters(state.Password);
        return day >= 1 && day <= letters.Length ? letters[LetterOrder(letters)[day - 1]].ToString() : null;
    }

    /// <summary>
    /// Which of the password's letters each card wins: card 1 wins letter <c>[0]</c> of the order, and so on. It's a
    /// shuffle seeded by the letters themselves, so it's the same at every start and for every reader, needs nothing
    /// saved, and changes only if the password does.
    /// </summary>
    internal static int[] LetterOrder(string letters)
    {
        var order = Enumerable.Range(0, letters.Length).ToArray();
        unchecked
        {
            var seed = 14695981039346656037UL; // FNV-1a over the letters
            foreach (var c in letters) seed = (seed ^ c) * 1099511628211UL;
            for (var i = order.Length - 1; i > 0; i--)
            {
                seed = seed * 6364136223846793005UL + 1442695040888963407UL; // a plain LCG step, the same on any machine
                var j = (int)((seed >> 33) % (ulong)(i + 1));
                (order[i], order[j]) = (order[j], order[i]);
            }
        }
        return order;
    }

    // ---- Every half minute: bedtime, and the station board's line ----------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        mqtt.ConnectionChanged += connected =>
        {
            if (connected) lock (_lock) _notice = "\0"; // a new broker knows nothing: tell it again
        };
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                CrackAtBedtime(DateTime.Now);
                await TellTheBoardAsync(DateTime.Now);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "The Elf Cipher's clock stumbled");
            }
        } while (await tick.WaitForNextTickAsync(stoppingToken));
    }

    void CrackAtBedtime(DateTime now)
    {
        if (!Enabled) return;
        var cracked = store.Read(s => s.Cards.Any(c => c.Delivered && !c.Done && now >= CrackTime(c.DeliveredAt!.Value)));
        if (!cracked) return;
        store.Update(s =>
        {
            foreach (var card in s.Cards.Where(c => c.Delivered && !c.Done && now >= CrackTime(c.DeliveredAt!.Value)))
            {
                card.CrackedAt = DateTimeOffset.Now;
                log.LogInformation("Bedtime: the elves cracked cipher card {Day}", card.Day);
            }
        });
    }

    async Task TellTheBoardAsync(DateTime now)
    {
        var line = NoticeFor(now);
        lock (_lock)
        {
            if (line == _notice) return;
        }
        if (await mqtt.PublishAsync(Topics.Notice, new BoardNotice(line), retain: true))
            lock (_lock) _notice = line;
    }

    /// <summary>The board's line: a card waiting, the shift on a shared day, or a card still to crack.</summary>
    string? NoticeFor(DateTime now)
    {
        if (!Enabled) return null; // resting: nothing on the board, and an old line is cleared
        var (waiting, solving) = store.Read(s => (
            s.Cards.Where(c => Waiting(c, now) && c.Ready).Select(c => c.Day).DefaultIfEmpty().Min(),
            s.Cards.Where(c => c.Delivered && !c.Done).Select(c => c.Day).DefaultIfEmpty().Min()));
        var today = DateOnly.FromDateTime(now);
        if (waiting > 0) return $"Cipher {waiting:00} waits";
        if (SharedDay(today)) return TimeOnly.FromDateTime(now) < EveningFrom ? "Morning: cipher" : "Evening: mail";
        if (solving > 0) return $"Crack cipher {solving:00}";
        return null;
    }

    // ---- The morning train: fetching the card -----------------------------------------------------------------------

    /// <summary>
    /// Sends the train for every card waiting at the North Pole (or, from the workshop, for one card whatever its day).
    /// Null if it's on its way, otherwise why not.
    /// </summary>
    public string? StartFetch(int? onlyDay = null)
    {
        var now = DateTime.Now;
        if (!Enabled) return "The Elf Cipher is resting this year.";
        Fetch fetch;
        lock (_lock)
        {
            if (_fetch is { FinishedAt: null }) return "The train is already on its way for a card.";
            var days = store.Read(s => onlyDay is { } d
                ? CipherStore.Card(s, d, Days) is { Ready: true, Delivered: false } ? new List<int> { d } : new List<int>()
                : s.Cards.Where(c => Waiting(c, now) && c.Ready).Select(c => c.Day).ToList());
            if (days.Count == 0)
                return onlyDay is null ? "There's no card waiting at the North Pole right now." : "That card isn't written yet, or it's already been sent.";
            _fetch = fetch = new Fetch(Guid.NewGuid(), days);
            fetch.Steps.Add($"The mail train is off to the North Pole to fetch {Words(days)}!");
        }
        _ = Task.Run(() => RunFetchAsync(fetch));
        return null;
    }

    async Task RunFetchAsync(Fetch fetch)
    {
        var label = fetch.Days.Count switch
        {
            1 => $"Cipher {fetch.Days[0]:00}",
            2 => $"Cipher {fetch.Days[0]:00}+{fetch.Days[1]:00}",
            var n => $"{n} cipher cards",
        };
        var words = Words(fetch.Days);
        string? voiceFile = null;
        try
        {
            var line = $"Ho ho ho! Here's Elf Cipher {words}. The elves have packed it up safely, and the mail train is " +
                       "bringing it home to you. Good luck, code crackers!";
            var voiceTask = voice.SynthesizeAsync($"cipher-{fetch.Id:N}.wav", line, CancellationToken.None);
            var home = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var trip = await train.CarryAsync(fetch.Id, label, p => OnProgress(fetch, p, home, words), CancellationToken.None, cipher: label);
            voiceFile = await voiceTask;
            if (!trip.Arrived)
            {
                log.LogInformation("Train unavailable for {Card} ({Reason}): Rudolph takes it", label, trip.Reason);
                Deliver(fetch, byReindeer: true);
                Step(fetch, "home", $"The mail train is snowed in, so Rudolph flew {words} home to you instead!");
                return;
            }

            Step(fetch, "arrived", $"At the North Pole! The elves are packing {words} onto the train.");
            // A card, not a letter, so none of Santa's arrival lines.
            await voice.PlayOnStationAsync(voiceFile, $"Elf Cipher {words}", CancellationToken.None, arrival: false);
            await train.SendHomeAsync(fetch.Id);

            var gotHome = await Task.WhenAny(home.Task, Task.Delay(LongestTripHome)) == home.Task && home.Task.Result;
            Deliver(fetch, byReindeer: !gotHome);
            Step(fetch, "home", gotHome
                ? $"{Capital(words)} {(fetch.Days.Count == 1 ? "has" : "have")} arrived!"
                : $"Rudolph flew {words} the rest of the way home!");
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Fetching {Card} went wrong: Rudolph takes it", label);
            Deliver(fetch, byReindeer: true);
            Step(fetch, "home", $"Rudolph flew {words} home to you!");
        }
        finally
        {
            lock (_lock) fetch.FinishedAt = DateTimeOffset.Now;
            if (voice.PathOf(voiceFile) is { } path)
            {
                try { File.Delete(path); }
                catch (IOException) { }
            }
        }
    }

    Task OnProgress(Fetch fetch, MailProgress p, TaskCompletionSource<bool> home, string words)
    {
        switch (p.Stage)
        {
            case MailStage.Accepted when p.Detail is not null:
                Step(fetch, "start", "The mail train is out with a letter. Your card is next!");
                break;
            case MailStage.Loading:
                // No greeting at the mailbox for a card: the train may set off straight away.
                _ = train.GreetedAsync(fetch.Id);
                break;
            case MailStage.Departed:
                Step(fetch, "on-way", "Choo choo! The train is on its way to the North Pole.");
                break;
            case MailStage.Returning:
                Step(fetch, "back", $"{Capital(words)} {(fetch.Days.Count == 1 ? "is" : "are")} on the way back to you.");
                break;
            case MailStage.Home:
                home.TrySetResult(true);
                break;
            case MailStage.Failed:
                home.TrySetResult(false);
                break;
        }
        return Task.CompletedTask;
    }

    void Step(Fetch fetch, string stage, string message)
    {
        lock (_lock)
        {
            fetch.Stage = stage;
            fetch.Steps.Add(message);
        }
    }

    void Deliver(Fetch fetch, bool byReindeer) => store.Update(s =>
    {
        foreach (var day in fetch.Days)
            if (CipherStore.Card(s, day, Days) is { Delivered: false } card)
            {
                card.DeliveredAt = DateTimeOffset.Now;
                card.ByReindeer = byReindeer;
            }
    });

    static string Words(IReadOnlyList<int> days) => days.Count switch
    {
        1 => $"card {days[0]}",
        _ => $"cards {string.Join(", ", days.Take(days.Count - 1))} and {days[^1]}",
    };

    static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // ---- Answers, hints and the bonus -------------------------------------------------------------------------------

    public sealed record AnswerResult(bool Right, string Message, string? Letter);

    /// <summary>Checks the children's answer to a card on their phones. Null if there's no such card there.</summary>
    public AnswerResult? Answer(int day, string? text)
    {
        var tried = CipherCodes.Normalise(text);
        if (tried.Length == 0) return new(false, "Type your answer first!", null);
        CipherCard? solved = null;
        var result = store.Update<AnswerResult?>(s =>
        {
            if (CipherStore.Card(s, day, Days) is not { Delivered: true } card) return null;
            var letter = LetterFor(s, day);
            if (card.Done) return new(true, "This one's already cracked!", letter);

            var accepted = new[] { card.Answer }.Concat(card.Alternatives).Select(CipherCodes.Normalise).Where(a => a.Length > 0).ToList();
            if (accepted.Contains(tried))
            {
                card.SolvedAt = DateTimeOffset.Now;
                solved = card;
                return new(true, "You cracked it!", letter);
            }

            card.Tries++;
            if (accepted.Any(a => tried.Contains(a)))
                return new(false, "It's in there somewhere! Type just the answer.", null);
            if (accepted.Any(a => CipherCodes.Distance(tried, a) <= (a.Length >= 8 ? 2 : a.Length >= 4 ? 1 : 0)))
                return new(false, "So close! Check the spelling.", null);
            return new(false, Nudges[(card.Tries - 1) % Nudges.Length], null);
        });
        if (solved is not null)
        {
            log.LogInformation("Cipher card {Day} cracked", day);
            _ = SpeakSolvedAsync(day, solved.SolvedLine, result?.Letter);
        }
        return result;
    }

    /// <summary>The next hint for a card on the phones, if it has one left. Null if there's no such card there.</summary>
    public string? Hint(int day) => store.Update(s =>
        CipherStore.Card(s, day, Days) is { Delivered: true, Done: false } card && card.HintsShown < card.Hints.Count
            ? card.Hints[card.HintsShown++]
            : null);

    public AnswerResult? Bonus(int day, string? text)
    {
        var tried = CipherCodes.Normalise(text);
        if (tried.Length == 0) return new(false, "Type your answer first!", null);
        return store.Update<AnswerResult?>(s =>
        {
            if (CipherStore.Card(s, day, Days) is not { Delivered: true } card || CipherCodes.Normalise(card.BonusAnswer).Length == 0) return null;
            if (card.BonusSolvedAt is not null) return new(true, "Bonus already cracked!", null);
            if (CipherCodes.Normalise(card.BonusAnswer) != tried) return new(false, "Not quite: the bonus is a tough one. Keep thinking!", null);
            card.BonusSolvedAt = DateTimeOffset.Now;
            return new(true, "Bonus cracked! The elves are seriously impressed.", null);
        });
    }

    /// <summary>Santa cheers on his speakers when a card is cracked, and says its letter.</summary>
    async Task SpeakSolvedAsync(int day, string solvedLine, string? letter)
    {
        if (!_hq.Voice.PlayOnStation) return;
        string? file = null;
        try
        {
            var text = $"Ho ho ho! You cracked Elf Cipher card {day}! {solvedLine}" +
                       (letter is null ? "" : $" Today's letter for the password is {letter}.");
            file = await voice.SynthesizeAsync($"cipher-solved-{day}-{Guid.NewGuid():N}.wav", text, CancellationToken.None);
            await voice.PlayOnStationAsync(file, $"Elf Cipher card {day}", CancellationToken.None, arrival: false);
        }
        catch (Exception ex)
        {
            log.LogWarning("Santa couldn't cheer for card {Day}: {Message}", day, ex.Message);
        }
        finally
        {
            if (voice.PathOf(file) is { } path)
            {
                try { File.Delete(path); }
                catch (IOException) { }
            }
        }
    }

    // ---- The workshop ------------------------------------------------------------------------------------------------

    /// <summary>Saves the password; null if it's fine, otherwise why not. It may be shorter while it's being decided.</summary>
    public string? SetPassword(string? password)
    {
        var text = (password ?? "").Trim();
        var letters = CipherCodes.Letters(text).Length;
        if (letters > Days) return $"That's {letters} letters: the password can have at most {Days}, one for each card.";
        store.Update(s => s.Password = text);
        return null;
    }

    public sealed record CardEdit(
        CipherKind Kind, string? Title, string? Story, string? Puzzle, string? Message, int? Shift, string? Answer,
        List<string>? Alternatives, List<string>? Hints, string? Bonus, string? BonusAnswer, string? SolvedLine);

    public bool Edit(int day, CardEdit edit) => store.Update(s =>
    {
        if (CipherStore.Card(s, day, Days) is not { } card) return false;
        card.Kind = edit.Kind;
        card.Title = (edit.Title ?? "").Trim();
        card.Story = (edit.Story ?? "").Trim();
        card.Puzzle = (edit.Puzzle ?? "").Trim();
        card.Message = CipherWriter.IsCode(edit.Kind) ? CipherCodes.Message(edit.Message, edit.Kind) : "";
        card.Shift = Math.Clamp(edit.Shift ?? card.Shift, 1, 25);
        card.Answer = (edit.Answer ?? "").Trim();
        card.Alternatives = (edit.Alternatives ?? []).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct().ToList();
        card.Hints = (edit.Hints ?? []).Select(h => h.Trim()).Where(h => h.Length > 0).Take(2).ToList();
        card.Bonus = (edit.Bonus ?? "").Trim();
        card.BonusAnswer = (edit.BonusAnswer ?? "").Trim();
        card.SolvedLine = (edit.SolvedLine ?? "").Trim();
        card.Brain ??= "elves";
        return true;
    });

    public bool Hold(int day, bool held) => store.Update(s =>
    {
        if (CipherStore.Card(s, day, Days) is not { } card) return false;
        card.Held = held;
        return true;
    });

    /// <summary>For trying it out: every card back to unsent and unsolved. The cards' words and the password stay.</summary>
    public void ClearProgress() => store.Update(s =>
    {
        foreach (var card in s.Cards) card.ClearProgress();
    });

    public Drafting DraftingNow
    {
        get { lock (_lock) return _drafting; }
    }

    /// <summary>Claude drafts every card that isn't written yet, one after another. False if it can't start.</summary>
    public bool StartDraftingEmpty()
    {
        List<int> days;
        lock (_lock)
        {
            if (_drafting.Running || !writer.Available) return false;
            days = store.Read(s => s.Cards.Where(c => c.Day <= Days && !c.Ready && !c.Delivered).Select(c => c.Day).ToList());
            if (days.Count == 0) return false;
            _drafting = new(true, 0, days.Count, days[0], null);
        }
        _ = Task.Run(async () =>
        {
            string? problem = null;
            for (var i = 0; i < days.Count; i++)
            {
                lock (_lock) _drafting = _drafting with { Current = days[i] };
                try { await DraftAsync(days[i], null, CancellationToken.None); }
                catch (Exception ex)
                {
                    problem = $"Card {days[i]}: {ex.Message}";
                    log.LogWarning("Claude couldn't draft cipher card {Day}: {Message}", days[i], ex.Message);
                }
                lock (_lock) _drafting = _drafting with { Done = i + 1, Problem = problem };
            }
            lock (_lock) _drafting = _drafting with { Running = false, Current = null };
        });
        return true;
    }

    /// <summary>Claude drafts one card afresh, with a grown-up's note if there is one. Not once it's been sent.</summary>
    public async Task DraftAsync(int day, string? note, CancellationToken ct)
    {
        var (work, others) = store.Read(s =>
        {
            var card = CipherStore.Card(s, day, Days) ?? throw new ArgumentOutOfRangeException(nameof(day));
            if (card.Delivered) throw new InvalidOperationException("That card has already gone to the children.");
            var copy = JsonSerializer.Deserialize<CipherCard>(JsonSerializer.Serialize(card, NorthPoleJson.Options), NorthPoleJson.Options)!;
            var written = s.Cards.Where(c => c.Day != day && c.Day <= Days && CipherCodes.Normalise(c.Answer).Length > 0)
                .Select(c => new CipherWriter.OtherCard(c.Answer, c.Bonus)).ToList();
            return (copy, written);
        });
        await writer.WriteAsync(work, DateOf(day), others, note, ct);
        store.Update(s =>
        {
            if (work.Usage is { } usage) s.Spend.Add(new CipherSpend(Calendar.Today, usage));
            if (CipherStore.Card(s, day, Days) is not { Delivered: false } card) return;
            card.Title = work.Title;
            card.Story = work.Story;
            card.Puzzle = work.Puzzle;
            card.Message = work.Message;
            card.Shift = work.Shift;
            card.Answer = work.Answer;
            card.Alternatives = work.Alternatives;
            card.Hints = work.Hints;
            card.Bonus = work.Bonus;
            card.BonusAnswer = work.BonusAnswer;
            card.SolvedLine = work.SolvedLine;
            card.Brain = work.Brain;
            card.Usage = work.Usage;
            card.DraftedOn = work.DraftedOn;
        });
    }

    /// <summary>What Claude's drafts have cost, for the workshop's Costs drawer.</summary>
    public IReadOnlyList<(DateOnly Day, TokenUsage Usage)> Usages() =>
        store.Read(s => s.Spend.Select(x => (x.Day, x.Usage)).ToList());

    // ---- What the pages see -------------------------------------------------------------------------------------------

    /// <summary>The children's view: never the password, and never an answer or a hint before its time.</summary>
    public KidCipher KidView(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        KidFetch? fetch;
        lock (_lock) fetch = FetchView();
        return store.Read(s =>
        {
            var cards = s.Cards.Where(c => c.Day <= Days).ToList();
            var letters = cards.Select(c => c.Done ? LetterFor(s, c.Day) ?? "★" : null).ToList();
            var shown = cards.Where(c => c.Delivered)
                .OrderBy(c => c.Done).ThenByDescending(c => c.Day)
                .Select(c => CardView(s, c, preview: false)).ToList();
            var waiting = cards.Where(c => Waiting(c, now) && c.Ready).Select(c => c.Day).ToList();
            var on = Enabled && ((today >= First && today <= Last.AddDays(1)) || shown.Count > 0 || fetch is not null);
            return new KidCipher(on, letters, letters.Count(l => l is not null), Days, waiting, Note(cards, now, waiting), shown,
                fetch, Bedtime.ToString("HH:mm", CultureInfo.InvariantCulture));
        });
    }

    /// <summary>What the page says when no card is waiting: when the next one comes, or why it hasn't.</summary>
    string? Note(List<CipherCard> cards, DateTime now, List<int> waiting)
    {
        if (waiting.Count > 0) return null;
        var unwritten = cards.FirstOrDefault(c => Waiting(c, now) && !c.Ready);
        if (unwritten is not null) return $"The elves are still writing card {unwritten.Day}. Check again soon!";
        var held = cards.FirstOrDefault(c => c.Held && !c.Delivered && Due(c, now));
        if (held is not null) return $"Card {held.Day} is resting at the North Pole today.";
        var next = cards.Where(c => !c.Delivered).OrderBy(c => c.Day).FirstOrDefault();
        if (next is null)
            return now is { Month: 12, Day: 24 }
                ? "That's every card! Keep the password safe for tonight."
                : "That's every card! Keep the password safe for Christmas Eve.";
        var date = DateOf(next.Day);
        var today = DateOnly.FromDateTime(now);
        if (date == today) return $"Card {next.Day} arrives at the North Pole at {MorningFrom:HH:mm}.";
        if (date == today.AddDays(1)) return $"Card {next.Day} arrives at the North Pole tomorrow morning.";
        return $"The first card arrives at the North Pole on {date.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}.";
    }

    KidFetch? FetchView()
    {
        if (_fetch is not { } f) return null;
        if (f.FinishedAt is { } done && DateTimeOffset.Now - done > FetchShown) return null;
        return new KidFetch(f.Steps.ToList(), f.Stage, f.FinishedAt is not null);
    }

    KidCipherCard CardView(CipherState s, CipherCard c, bool preview)
    {
        var state = preview ? "preview" : c.SolvedAt is not null ? "solved" : c.CrackedAt is not null ? "cracked" : "solving";
        var open = preview || c.Done;
        var message = CipherCodes.Message(c.Message, c.Kind);
        string? code = c.Kind switch
        {
            CipherKind.Caesar => CipherCodes.Caesar(message, c.Shift),
            CipherKind.Morse => CipherCodes.Morse(message),
            CipherKind.Numbers => CipherCodes.Numbers(message),
            CipherKind.Anagram => CipherCodes.Scramble(c.Answer, c.Day * 7919),
            _ => null,
        };
        return new KidCipherCard(
            c.Day,
            DateOf(c.Day).ToString("dddd d MMMM", CultureInfo.InvariantCulture),
            c.Kind.ToString(),
            c.Title,
            c.Story,
            c.Puzzle,
            code,
            c.Kind == CipherKind.Pigpen ? CipherCodes.Pigpen(message) : null,
            c.Kind == CipherKind.Caesar ? c.Shift : null,
            preview || c.Done ? c.Hints.ToList() : c.Hints.Take(c.HintsShown).ToList(),
            preview || c.Done ? 0 : Math.Max(0, c.Hints.Count - c.HintsShown),
            string.IsNullOrWhiteSpace(c.Bonus) || CipherCodes.Normalise(c.BonusAnswer).Length == 0 ? null : c.Bonus,
            c.BonusSolvedAt is not null,
            preview || c.BonusSolvedAt is not null ? c.BonusAnswer : null,
            state,
            open ? LetterFor(s, c.Day) ?? "★" : null,
            open ? c.Answer : null,
            open ? c.SolvedLine : null,
            c.ByReindeer);
    }

    /// <summary>The workshop's view: everything, with each card's state and a preview as the children will see it.</summary>
    public ElfCipher ElfView(DateTime now)
    {
        KidFetch? fetch;
        Drafting drafting;
        lock (_lock)
        {
            fetch = FetchView();
            drafting = _drafting;
        }
        return store.Read(s =>
        {
            var order = LetterOrder(CipherCodes.Letters(s.Password));
            var cards = s.Cards.Where(c => c.Day <= Days).Select(c => new ElfCipherCard(
                c.Day,
                DateOf(c.Day),
                Status(c, now),
                LetterFor(s, c.Day),
                CrackAt: c.Delivered && !c.Done ? CrackTime(c.DeliveredAt!.Value) : null,
                c,
                CardView(s, c, preview: true),
                c.Day <= order.Length ? order[c.Day - 1] : null)).ToList();
            return new ElfCipher(s.Password, CipherCodes.Letters(s.Password).Length, Days, First, Last, MailUntil,
                _o.MorningFrom, _o.EveningFrom, _o.Bedtime, writer.Available, drafting, fetch, cards,
                Math.Round(s.Spend.Sum(x => x.Usage.EstimatedCostUsd), 4));
        });
    }

    string Status(CipherCard c, DateTime now) =>
        c.SolvedAt is not null ? "Solved"
        : c.CrackedAt is not null ? "Cracked by the elves"
        : c.Delivered ? "On the phones"
        : !c.Ready ? "Not written"
        : c.Held ? "Held back"
        : Due(c, now) ? "Waiting at the North Pole"
        : "Ready";
}

public sealed record KidCipher(
    bool On,
    IReadOnlyList<string?> Letters,
    int Collected,
    int Days,
    IReadOnlyList<int> Waiting,
    string? Note,
    IReadOnlyList<KidCipherCard> Cards,
    KidFetch? Fetch,
    string Bedtime);

/// <param name="Code">The coded message (Caesar, Morse, Numbers) or the jumbled letters (Anagram); null otherwise.</param>
/// <param name="Pigpen">A pigpen card's symbols as tokens the page draws (see <see cref="CipherCodes.Pigpen"/>).</param>
/// <param name="State">solving, solved, cracked (by the elves at bedtime), or preview (the workshop's).</param>
public sealed record KidCipherCard(
    int Day,
    string Date,
    string Kind,
    string Title,
    string Story,
    string Puzzle,
    string? Code,
    IReadOnlyList<string>? Pigpen,
    int? Shift,
    IReadOnlyList<string> Hints,
    int HintsLeft,
    string? Bonus,
    bool BonusSolved,
    string? BonusAnswer,
    string State,
    string? Letter,
    string? Answer,
    string? SolvedLine,
    bool ByReindeer);

/// <param name="Stage">Where the train is, for the page's little railway: start, on-way, arrived, back or home.</param>
public sealed record KidFetch(IReadOnlyList<string> Steps, string Stage, bool Done);

/// <param name="LetterAt">Where the card's letter sits in the password, from 0; null for a card past its length.</param>
public sealed record ElfCipherCard(
    int Day, DateOnly Date, string Status, string? Letter, DateTime? CrackAt, CipherCard Card, KidCipherCard Preview,
    int? LetterAt = null);

public sealed record ElfCipher(
    string Password,
    int PasswordLetters,
    int Days,
    DateOnly FirstDay,
    DateOnly LastDay,
    DateOnly? MailUntil,
    string MorningFrom,
    string? EveningFrom,
    string Bedtime,
    bool ClaudeAvailable,
    CipherService.Drafting Drafting,
    KidFetch? Fetch,
    IReadOnlyList<ElfCipherCard> Cards,
    decimal SpendUsd);
