using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Wishes;
using NorthPole.Messaging;

namespace NorthPole.Hq.Santa;

/// <summary>The dashboard's buttons while a quiz is on.</summary>
public enum QuizControl { Again, Skip, Right }

/// <summary>An elf's change to one question of the next quiz. Null leaves that part as it is.</summary>
public sealed record QuizEdit(string? Text, string? Answer, string? Also, string? Hint, string? Fact);

/// <summary>
/// Santa's quiz, on demand: the whole family plays as one team, with Santa as quizmaster on the station's speakers. A
/// grown-up starts it on the dashboard, or someone asks for it in a chat ("Hello Santa, let's do a quiz").
/// <para>Three rounds by default (Christmas and winter, the sound round, "Who am I?"), each of four questions and a
/// harder bonus. Santa asks; the music box plays while they talk it over; then "What's your answer?", the bells, and the
/// mailbox flag rises while Santa's ears listen. A plain match is right at once; anything else Claude judges, kindly. A
/// wrong answer or none gets a hint and one more go, and then Santa gives the answer with a fun fact: nobody fails. Each
/// right answer wins the team a snowflake, a bonus two. Between rounds the mail train does a lap, carrying the next round,
/// and at the end a victory lap, then a carol.</para>
/// <para>Claude writes the next quiz as soon as one is over, so it's there to read, change or swap on the dashboard, and
/// Start is instant. With no Claude, a built-in quiz stands in. A letter, sleep mode or the speakers switched off stop it
/// at once.</para>
/// </summary>
public sealed class SantaQuiz(
    IOptions<HqOptions> options,
    MqttLink mqtt,
    MailTrainClient train,
    StationSpeaker speaker,
    SantaVoice voice,
    QuizWriter writer,
    SantaChat chat,
    AskSanta ask,
    IdleSurprises surprises,
    SleepMode sleep,
    ILogger<SantaQuiz> log) : BackgroundService
{
    /// <summary>The flag stands while Santa listens for an answer, at most this long; it comes down once he's heard.</summary>
    const int FlagSeconds = 30;

    /// <summary>Questions in a row with no answer at all before Santa decides everyone has gone.</summary>
    const int MostSilent = 3;

    static readonly TimeSpan LongestLap = TimeSpan.FromMinutes(4);
    static readonly TimeSpan LongestQuiz = TimeSpan.FromMinutes(45);
    static readonly TimeSpan ThinkingWithoutMusic = TimeSpan.FromSeconds(15);
    const string ElfEnded = "an elf ended it on the dashboard";

    static readonly string[] Cheers =
    [
        "Ho ho ho! That's right!", "Yes! Well done, team!", "Spot on!", "Brilliant, that's it!",
        "Correct! The elves are cheering!", "That's right! What a clever team!",
    ];

    static readonly string[] TimesUp = ["Time's up! What's your answer?", "The music's stopped! What's your answer?",
        "What do you think, team? What's your answer?"];

    readonly HqOptions _hq = options.Value;
    readonly QuizOptions _o = options.Value.Quiz;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<Guid, TaskCompletionSource<MailStage>> _laps = new();
    Saved? _saved;
    Run? _run;
    bool _writing;
    DateTimeOffset? _writeFailed;
    CancellationToken _stopping;

    string File => Path.Combine(Path.GetFullPath(_hq.DataDirectory), "quiz.json");

    Saved Current
    {
        get
        {
            lock (_lock) return _saved ??= Load();
        }
    }

    /// <summary>A quiz is on.</summary>
    public bool Playing
    {
        get
        {
            lock (_lock) return _run is not null;
        }
    }

    // ---- Starting, stopping, the dashboard's buttons ---------------------------------------------------------------

    /// <summary>Starts the next quiz now. Null if it started, else why not.</summary>
    public string? Start(bool byVoice)
    {
        if (WhyNot(ignoreChat: false) is { } why) return why;
        Run run;
        lock (_lock)
        {
            if (_run is not null) return "Santa's quiz is already on";
            var quiz = Current.Next ?? BuiltIn();
            run = _run = new Run(quiz, byVoice, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
            // The quiz is used up as it starts, and the next one is written once this one is over.
            var played = new PlayedQuiz(run.Id, quiz.Id, run.Started, byVoice, null, null, 0, run.Most, [], []);
            Save(Current with { Next = null, Played = [.. Current.Played, played] });
        }
        speaker.InQuiz = true;
        surprises.Interrupt(); // a carol or a joke stops: the quiz has the speakers
        ask.RefreshEars();     // no "Hello Santa" while the quiz is on
        log.LogInformation("Santa's quiz starts ({How}): the {By} quiz, {Rounds} rounds", byVoice ? "asked for in a chat" : "from the dashboard",
            run.Quiz.By, run.Quiz.Rounds.Count);
        _ = Task.Run(() => RunAsync(run), CancellationToken.None);
        return null;
    }

    /// <summary>The dashboard's End quiz: Santa stops, and says goodbye.</summary>
    public void End() => Interrupt(ElfEnded);

    /// <summary>Anything that needs the station: the quiz stops at once.</summary>
    public void Interrupt(string why)
    {
        Run? run;
        lock (_lock) run = _run;
        if (run is null || run.Stop.IsCancellationRequested) return;
        log.LogInformation("Santa's quiz stops, as {Why}", why);
        run.EndedBecause = why;
        try { run.Stop.Cancel(); }
        catch (ObjectDisposedException) { } // it had just ended
    }

    /// <summary>
    /// The dashboard's buttons: Say it again, Skip, and Right after all. Null if it took, else why not.
    /// </summary>
    public string? Control(QuizControl control)
    {
        lock (_lock)
        {
            if (_run is not { } run) return "No quiz is on";
            // Once Santa has counted it right or is giving the answer, the question can't be asked again or skipped.
            var live = run.Question is not null && !run.Resolved && run.Step is not null
                && run.Verdict is not ("right" or "answer given");
            if (control == QuizControl.Right)
            {
                switch (RightTarget(run))
                {
                    case "this":
                        break;
                    case "last":
                        run.Owed = run.Turns[^1];
                        return null;
                    default:
                        return run.Owed is not null ? "Santa is about to say so" : "There's no answer to put right just now";
                }
            }
            else if (!live) return "Wait for the next question";
            run.Pending = control;
            try { run.Step!.Cancel(); }
            catch (ObjectDisposedException) { }
            return null;
        }
    }

    /// <summary>
    /// What Right after all would count: "this" question, once Santa has heard an answer to it (or none) and not counted
    /// it, even while he gives the answer; else the "last" one, if it won nothing; else this one, before it's answered;
    /// null for none. With the lock held.
    /// </summary>
    static string? RightTarget(Run run)
    {
        var live = run.Question is not null && !run.Resolved && run.Step is not null;
        if (live && run.Verdict is "not right" or "not clear" or "no answer" or "answer given") return "this";
        if (run.Owed is null && run.Turns.Count > 0 && run.Turns[^1].Snowflakes == 0) return "last";
        return live && run.Verdict != "right" ? "this" : null;
    }

    /// <summary>Why a quiz can't start now, or null when it can.</summary>
    string? WhyNot(bool ignoreChat)
    {
        if (Playing) return "Santa's quiz is already on";
        var today = QuizzesToday();
        if (today >= _o.PerDay) return $"that's today's {_o.PerDay} {(_o.PerDay == 1 ? "quiz" : "quizzes")} played";
        return ask.StationWhyNot(ignoreChat);
    }

    int QuizzesToday()
    {
        var today = Calendar.Today;
        return Current.Played.Count(p => DateOnly.FromDateTime(p.Started.LocalDateTime) == today);
    }

    // ---- The next quiz, on the dashboard ---------------------------------------------------------------------------

    /// <summary>An elf's change to one question of the next quiz. Null if it's saved, else why not.</summary>
    public string? Edit(int round, int number, QuizEdit edit)
    {
        lock (_lock)
        {
            if (NextToShow() is not { } quiz) return "Santa hasn't written the next quiz yet";
            if (Find(quiz, round, number) is not { } q) return "There's no such question";
            var text = edit.Text?.Trim();
            var answer = edit.Answer?.Trim();
            if (q.Song is null && text is "") return "The question can't be empty";
            if (q.Song is null && answer is "") return "The answer can't be empty";
            if ((text?.Length ?? 0) > 300 || (answer?.Length ?? 0) > 80 || (edit.Hint?.Length ?? 0) > 200
                || (edit.Fact?.Length ?? 0) > 300 || (edit.Also?.Length ?? 0) > 300)
                return "That's too long for Santa to say";
            var changed = q with
            {
                // A carol's question and answer are its title: swap it for another carol instead.
                Text = q.Song is null ? text ?? q.Text : q.Text,
                Answer = q.Song is null ? answer ?? q.Answer : q.Answer,
                Also = edit.Also is null ? q.Also
                    : [.. edit.Also.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                Hint = string.IsNullOrWhiteSpace(edit.Hint) ? q.Hint : edit.Hint.Trim(),
                Fact = edit.Fact is null ? q.Fact : edit.Fact.Trim(),
            };
            Save(Current with { Next = Replace(quiz, round, number, changed) with { Edited = true } });
        }
        log.LogInformation("An elf changed question {Number} of round {Round} of the next quiz", number, round);
        return null;
    }

    /// <summary>Claude writes a new question in place of one (a carol swaps for another carol). Null if it did, else why not.</summary>
    public async Task<string?> SwapAsync(int round, int number, CancellationToken ct)
    {
        QuizSet? shown;
        lock (_lock) shown = NextToShow();
        if (shown is not { } quiz) return "Santa hasn't written the next quiz yet";
        if (Find(quiz, round, number) is not { } old) return "There's no such question";
        var kind = quiz.Rounds[round - 1].Kind;
        var inQuiz = quiz.Rounds.SelectMany(r => r.Questions).ToList();
        var songs = FreshSongs().Where(s => inQuiz.All(q => q.Song != s)).ToList();
        QuizQuestion? fresh;
        TokenUsage? usage = null;
        if (await writer.SwapAsync(kind, old.Bonus, songs, [.. inQuiz.Select(Asked).OfType<string>(), .. Current.Recent], ct) is { } swapped)
            (fresh, usage) = swapped;
        else if (kind == QuizKinds.Sound && songs.Count > 0)
            fresh = BuiltInQuiz.SongQuestion(songs[0], old.Bonus); // no Claude: the freshest carol, with a first-word hint
        else
            return writer.Available ? "Claude couldn't write a new question just now" : "Swapping a question needs Claude";
        lock (_lock)
        {
            var now = Current.Next ?? quiz;
            if (now.Id != quiz.Id) return "The next quiz changed meanwhile: try again";
            var next = Replace(now, round, number, fresh with { Bonus = old.Bonus }) with { Edited = true, Usage = Add(now.Usage, usage) };
            Save(Current with
            {
                Next = next,
                Writing = usage is null ? Current.Writing : [.. Current.Writing, new UsageDay(Calendar.Today, usage)],
                Recent = Keep([.. Current.Recent, .. new[] { Asked(fresh) }.OfType<string>()]),
            });
        }
        log.LogInformation("Question {Number} of round {Round} of the next quiz swapped for a new one", number, round);
        return null;
    }

    /// <summary>Claude writes a whole new next quiz, in place of the one waiting. Null if it began, else why not.</summary>
    public string? Rewrite()
    {
        if (!writer.Available) return "Writing a quiz needs Claude";
        return WriteNext(force: true) ? null : "Santa is already writing one";
    }

    /// <summary>Starts writing the next quiz if there isn't one (or <paramref name="force"/>); false if one is being written.</summary>
    bool WriteNext(bool force = false)
    {
        lock (_lock)
        {
            if (_writing || !writer.Available) return false;
            if (!force && Current.Next is not null) return false;
            if (!force && _writeFailed is { } failed && DateTimeOffset.Now - failed < TimeSpan.FromHours(1)) return false;
            _writing = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var quiz = await writer.WriteAsync(FreshSongs(), Current.Recent, _stopping);
                lock (_lock)
                {
                    if (quiz is null)
                    {
                        _writeFailed = DateTimeOffset.Now;
                        return;
                    }
                    _writeFailed = null;
                    Save(Current with
                    {
                        Next = quiz,
                        Writing = quiz.Usage is { } u ? [.. Current.Writing, new UsageDay(Calendar.Today, u)] : Current.Writing,
                        Recent = Keep([.. Current.Recent, .. quiz.Rounds.SelectMany(r => r.Questions).Select(Asked).OfType<string>()]),
                    });
                }
            }
            catch (Exception ex) when (!_stopping.IsCancellationRequested)
            {
                log.LogWarning(ex, "Writing the next quiz went wrong");
                lock (_lock) _writeFailed = DateTimeOffset.Now;
            }
            finally
            {
                lock (_lock) _writing = false;
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>The station's carols by title, the ones played least lately first.</summary>
    List<string> FreshSongs()
    {
        var recent = Current.RecentSongs;
        return surprises.Songs().Select(s => s.Title).Distinct()
            .OrderBy(t => recent.LastIndexOf(t)) // -1, never played, comes first; then the longest ago
            .ThenBy(_ => Random.Shared.Next()).ToList();
    }

    /// <summary>
    /// The quiz Start would play: the one written, or the built-in one when Claude can't write one. Null while Claude is
    /// still to write it (as a quiz plays, the next is written once it's over). With the lock held.
    /// </summary>
    QuizSet? NextToShow() => Current.Next ?? (writer.Available && _writeFailed is null ? null : BuiltIn());

    QuizSet BuiltIn() => BuiltInQuiz.Make(Math.Clamp(_o.Rounds, 1, 6), Math.Clamp(_o.QuestionsPerRound, 1, 8), FreshSongs());

    static QuizQuestion? Find(QuizSet quiz, int round, int number) =>
        round >= 1 && round <= quiz.Rounds.Count && number >= 1 && number <= quiz.Rounds[round - 1].Questions.Count
            ? quiz.Rounds[round - 1].Questions[number - 1]
            : null;

    static QuizSet Replace(QuizSet quiz, int round, int number, QuizQuestion q) => quiz with
    {
        Rounds = [.. quiz.Rounds.Select((r, i) => i != round - 1 ? r : r with
        {
            Questions = [.. r.Questions.Select((old, j) => j == number - 1 ? q : old)],
        })],
    };

    /// <summary>
    /// A question in the list Claude is told not to repeat: its words and answer. Not the sound round's: with only so many
    /// carols, those go round by being offered freshest first.
    /// </summary>
    static string? Asked(QuizQuestion q) => q.Song is null ? $"{q.Text} ({q.Answer})" : null;

    static List<string> Keep(List<string> recent) => recent.Count > 150 ? recent[^150..] : recent;

    static TokenUsage? Add(TokenUsage? a, TokenUsage? b) => a is null ? b : b is null ? a
        : a with
        {
            InputTokens = a.InputTokens + b.InputTokens, OutputTokens = a.OutputTokens + b.OutputTokens,
            CacheReadTokens = a.CacheReadTokens + b.CacheReadTokens, CacheWriteTokens = a.CacheWriteTokens + b.CacheWriteTokens,
        };

    // ---- For the dashboard -----------------------------------------------------------------------------------------

    /// <summary>What Claude has cost: writing quizzes, swapping questions and judging answers.</summary>
    public IReadOnlyList<(DateOnly Day, TokenUsage Usage)> Usages()
    {
        lock (_lock)
            return Current.Writing.Select(w => (w.Day, w.Usage))
                .Concat(Current.Played.SelectMany(p => p.Usages.Select(u => (DateOnly.FromDateTime(p.Started.LocalDateTime), u))))
                .ToList();
    }

    /// <summary>For the dashboard's Quiz section.</summary>
    public object View()
    {
        var whyNot = Playing ? null : WhyNot(ignoreChat: false); // asks the station, so not inside the lock
        lock (_lock)
        {
            var today = Calendar.Today;
            var todays = Current.Played.Where(p => DateOnly.FromDateTime(p.Started.LocalDateTime) == today).ToList();
            var next = NextToShow();
            return new
            {
                playing = _run is { } r
                    ? new
                    {
                        state = r.State,
                        round = r.Round + 1,
                        rounds = r.Quiz.Rounds.Count,
                        roundTitle = r.Round >= 0 ? r.Quiz.Rounds[r.Round].Title : null,
                        number = r.Number,
                        bonus = r.Question?.Bonus ?? false,
                        question = r.Question is { } q ? (q.Song is null ? q.Text : "Name that carol") : null,
                        answer = r.Question?.Answer,
                        heard = r.Heard,
                        verdict = r.Verdict,
                        resolved = r.Resolved,
                        snowflakes = r.Snowflakes,
                        most = r.Most,
                        since = r.Started,
                        byVoice = r.ByVoice,
                        rightTarget = RightTarget(r),
                        last = r.Turns.Count > 0 ? r.Turns[^1] is var t ? new
                        {
                            question = t.Question, t.Answer, heard = t.Heard, t.Outcome, t.Snowflakes,
                        } : null : null,
                    }
                    : null,
                whyNot = _run is null ? whyNot : null,
                claude = writer.Available,
                writing = _writing,
                today = new
                {
                    quizzes = todays.Count,
                    limit = _o.PerDay,
                    spendUsd = Math.Round(todays.Sum(p => p.Usages.Sum(u => u.EstimatedCostUsd))
                        + Current.Writing.Where(w => w.Day == today).Sum(w => w.Usage.EstimatedCostUsd), 4),
                },
                next = next is null ? null : new
                {
                    id = next.Id,
                    builtIn = Current.Next is null,
                    by = next.By,
                    written = next.Written,
                    edited = next.Edited,
                    rounds = next.Rounds.Select(round => new
                    {
                        round.Kind, round.Title, round.Intro,
                        questions = round.Questions.Select(q => new { q.Text, q.Answer, q.Also, q.Hint, q.Fact, q.Song, q.Bonus }),
                    }),
                },
                played = Current.Played.OrderByDescending(p => p.Started).Take(30).Select(p => new
                {
                    p.Started, p.Ended, p.EndedBecause, p.Snowflakes, p.Most, p.ByVoice,
                    turns = p.Turns.Select(t => new { t.Round, t.Number, t.Bonus, t.Question, t.Answer, t.Heard, t.Outcome, t.Snowflakes }),
                }),
                keepDays = _o.KeepDays,
                settings = new { _o.Rounds, _o.QuestionsPerRound, _o.PerDay, _o.Laps },
            };
        }
    }

    // ---- The quiz --------------------------------------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        chat.QuizWhyNot = () => WhyNot(ignoreChat: true); // asked in a chat, which ends as the quiz starts
        ask.QuizWanted += () =>
        {
            if (Start(byVoice: true) is { } why) log.LogInformation("The quiz was asked for in a chat, but not now: {Why}", why);
        };
        train.RunProgress += p =>
        {
            if (_laps.TryGetValue(p.WishId, out var lap))
            {
                if (p.Stage is MailStage.Home or MailStage.Arrived or MailStage.Failed or MailStage.Rejected) lap.TrySetResult(p.Stage);
                return;
            }
            // A letter, or anything else going round the line, needs the station: the quiz gives way at once.
            if (p.Stage is MailStage.Accepted or MailStage.Fetching or MailStage.Loading && !train.IsSpin(p.WishId))
                Interrupt("the train is off on a run");
        };
        sleep.Changed += asleep =>
        {
            if (asleep) Interrupt("sleep mode began");
        };

        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var pruned = DateOnly.MinValue;
        do
        {
            try
            {
                if (speaker.Off) Interrupt("Santa's speakers were switched off");
                if (!Playing) WriteNext();
                if (pruned != Calendar.Today)
                {
                    pruned = Calendar.Today;
                    Prune();
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "The quiz's check went wrong");
            }
        }
        while (await tick.WaitForNextTickAsync(stoppingToken));
    }

    async Task RunAsync(Run run)
    {
        var ct = run.Stop.Token;
        run.Stop.CancelAfter(LongestQuiz);
        try
        {
            await IntroAsync(run, ct);
            for (var r = 0; r < run.Quiz.Rounds.Count; r++)
            {
                var round = run.Quiz.Rounds[r];
                if (r > 0) await LapAsync(run, $"Here comes round {Words(r + 1)}, on the mail train! All aboard!",
                    ($"Round {r + 1}", "is on its way!"), ct);
                run.Round = r;
                run.State = "round";
                await AnnounceAsync($"Round {r + 1} of {run.Quiz.Rounds.Count}", round.Title, 12);
                await SayAsync($"Round {Words(r + 1)}: {round.Title}! {round.Intro}", ct);
                for (var i = 0; i < round.Questions.Count; i++)
                {
                    await SettleOwedAsync(run, ct);
                    await QuestionAsync(run, r, i + 1, round.Questions[i], ct);
                    if (run.Silent >= MostSilent)
                    {
                        run.EndedBecause = $"nobody answered {MostSilent} questions in a row";
                        await SayAsync("Hello? Is anybody there? Let's stop the quiz here. Come back and play again soon! " +
                            "Ho ho ho!", ct);
                        return;
                    }
                }
            }
            await SettleOwedAsync(run, ct);
            await FinaleAsync(run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.EndedBecause ??= _stopping.IsCancellationRequested ? "HQ stopped" : "it ran too long";
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Santa's quiz went wrong");
            run.EndedBecause ??= $"something went wrong: {ex.Message}";
        }
        finally
        {
            await EndAsync(run);
        }
    }

    async Task IntroAsync(Run run, CancellationToken ct)
    {
        run.State = "intro";
        await AnnounceAsync("Santa's Quiz!", "Get ready, team!", 25);
        await PlayAsync("quiz-fanfare.wav", "the quiz's fanfare", ct);
        await SayAsync("Ho ho ho! Welcome to Santa's quiz! You all play together, as one team. I'll ask a question, then " +
            "the music box plays while you talk it over. When the music stops, wait for the bells, and say your answer " +
            "out loud. Every right answer wins a snowflake, and each round ends with a bonus question for two. Let's begin!", ct);
    }

    /// <summary>One question, from asking it to its answer: two goes, with a hint between, and never a fail.</summary>
    async Task QuestionAsync(Run run, int round, int number, QuizQuestion q, CancellationToken ct)
    {
        lock (_lock)
        {
            (run.Question, run.Number, run.Heard, run.Verdict, run.Resolved) = (q, number, null, null, false);
        }
        var heardAll = new List<string>();
        var second = false;    // the next answer is their second go
        var pose = true;       // ask the question (again)
        string? outcome = null;
        var flakes = 0;
        while (outcome is null)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_lock) (run.Step, run.Pending) = (step, null);
            try
            {
                if (pose)
                {
                    if (!await PoseAsync(run, q, number, step.Token))
                    {
                        log.LogWarning("The quiz skipped a question: the carol {Song} isn't on the station", q.Song);
                        lock (_lock) run.Resolved = true;
                        return;
                    }
                    await ThinkAsync(run, step.Token);
                    pose = false;
                }
                var heard = await AnswerAsync(run, second ? "Have another go! What's your answer?" : Pick(TimesUp), step.Token);
                if (heard is null)
                {
                    if (!second)
                    {
                        second = true;
                        await SayAsync($"I didn't hear an answer. Here's a hint: {q.Hint} Have another go!", step.Token);
                        continue;
                    }
                    outcome = "answer given";
                    await RevealAsync(run, q, "Never mind!", step.Token);
                    continue;
                }
                heardAll.Add(heard);
                var shortly = heard.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6;
                if (QuizText.Heard(heard, q))
                {
                    (outcome, flakes) = (second ? "right after a hint" : "right", q.Bonus ? 2 : 1);
                    await RightAsync(run, q, null, step.Token);
                    continue;
                }
                if (shortly && QuizText.Again().IsMatch(heard))
                {
                    run.Verdict = "say it again";
                    await SayAsync("Of course! Here it is again.", step.Token);
                    pose = true;
                    continue;
                }
                if (shortly && QuizText.Hint().IsMatch(heard) && !second)
                {
                    run.Verdict = "a hint";
                    second = true;
                    await SayAsync($"Here's a hint: {q.Hint}", step.Token);
                    continue;
                }
                if (shortly && (QuizText.GiveUp().IsMatch(heard) || QuizText.Hint().IsMatch(heard)))
                {
                    outcome = "answer given"; // they gave up, or want a second hint
                    await RevealAsync(run, q, "That's all right!", step.Token);
                    continue;
                }
                run.State = "judging";
                var judged = await writer.JudgeAsync(q, heard, step.Token);
                if (judged is { } j) lock (_lock) run.Usages.Add(j.Usage);
                var verdict = judged?.Verdict.Verdict ?? "wrong";
                var say = judged?.Verdict.Say is { Length: > 0 } s ? s.Trim() : null;
                if (verdict == "right")
                {
                    (outcome, flakes) = (second ? "right after a hint" : "right", q.Bonus ? 2 : 1);
                    await RightAsync(run, q, say, step.Token);
                    continue;
                }
                run.Verdict = verdict == "unclear" ? "not clear" : "not right";
                if (!second)
                {
                    second = true;
                    var lead = say ?? (verdict == "unclear" ? "Hmm, I didn't quite catch that." : "Ooh, not quite!");
                    await SayAsync($"{lead} Here's a hint: {q.Hint} Have another go!", step.Token);
                    continue;
                }
                outcome = "answer given";
                await RevealAsync(run, q, say ?? "Ooh, not quite!", step.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // One of the dashboard's buttons.
                QuizControl? control;
                lock (_lock) control = run.Pending;
                await StopListeningAsync();
                switch (control)
                {
                    case QuizControl.Again:
                        log.LogInformation("Quiz: an elf asked for the question again");
                        pose = true;
                        break;
                    case QuizControl.Skip:
                        log.LogInformation("Quiz: an elf skipped the question");
                        outcome = "skipped";
                        run.Verdict = "skipped";
                        await SayAsync($"Let's skip that one. The answer was {q.Answer}.", ct);
                        break;
                    case QuizControl.Right:
                        log.LogInformation("Quiz: an elf said the answer was right after all");
                        (outcome, flakes) = ("right (an elf said so)", q.Bonus ? 2 : 1);
                        await RightAsync(run, q, "The elves say that's right!", ct);
                        break;
                    default:
                        throw;
                }
            }
            finally
            {
                lock (_lock) run.Step = null;
            }
        }
        lock (_lock)
        {
            run.Snowflakes += flakes;
            run.Resolved = true;
            run.Silent = heardAll.Count == 0 && outcome == "answer given" ? run.Silent + 1 : 0;
            run.Turns.Add(new QuizTurn(round + 1, number, q.Bonus, q.Song is null ? q.Text : $"Name that carol: {q.Song}",
                q.Answer, heardAll, outcome, flakes));
            SaveProgress(run);
        }
    }

    /// <summary>Asks the question: its words, or the music box's carol. False if the carol isn't on the station.</summary>
    async Task<bool> PoseAsync(Run run, QuizQuestion q, int number, CancellationToken ct)
    {
        run.State = "asking";
        var label = q.Bonus ? "Bonus question!" : $"Question {number}";
        var lead = q.Bonus ? "And now the bonus question, for two snowflakes!" : $"Question {Words(number)}.";
        if (q.Song is { } title)
        {
            var file = surprises.Songs().FirstOrDefault(s => s.Title == title).File;
            if (file is null || WavClip.Cut(file, _o.SongSeconds) is not { } clip) return false;
            try
            {
                await AnnounceAsync(label, "Name that carol!", 30);
                await SayAsync($"{lead} Listen to the music box.", ct);
                run.State = "song";
                await PlayFilesAsync([clip], "the quiz's carol", ct);
            }
            finally
            {
                WavClip.Delete(clip);
            }
            run.State = "asking";
            await SayAsync(q.Text, ct);
            return true;
        }
        var text = QuizText.WithoutLabel(q.Text); // a quiz written before Claude was told not to label its bonus
        await AnnounceAsync(label, text, 30);
        await SayAsync($"{lead} {text}", ct);
        return true;
    }

    /// <summary>Thinking time: the music box plays while they talk it over. The ears aren't listening.</summary>
    async Task ThinkAsync(Run run, CancellationToken ct)
    {
        run.State = "thinking";
        await AnnounceAsync("Thinking time!", "Talk it over together...", 16);
        if (Sound("quiz-thinking.wav") is { } music) await PlayFilesAsync([music], "the quiz's thinking music", ct);
        else await Task.Delay(ThinkingWithoutMusic, ct);
    }

    /// <summary>"What's your answer?", the bells, and the flag up while the ears listen. Their words, or null for none.</summary>
    async Task<string?> AnswerAsync(Run run, string line, CancellationToken ct)
    {
        await SayAsync(line, ct);
        try
        {
            await train.SendCommandAsync(TrainCommandKind.Flag, seconds: FlagSeconds);
            await AnnounceAsync("Your answer?", "Say it after the bells!", 12);
            await PlayAsync("ask-santa-listening.wav", "the quiz's bells", ct);
            run.State = "listening";
            var heard = await ask.ListenAsync(_o.AnswerSeconds, _o.LongestAnswerSeconds, ct);
            var text = heard?.Text?.Trim();
            run.Heard = string.IsNullOrEmpty(text) ? $"(nothing: {heard?.Why ?? "the ears didn't answer"})" : text;
            if (string.IsNullOrEmpty(text))
            {
                run.Verdict = "no answer";
                log.LogInformation("Quiz: no answer ({Why})", heard?.Why ?? "the ears didn't answer");
                return null;
            }
            // What they said shows on the dashboard's quiz; the log says only that an answer came.
            log.LogInformation("Quiz: an answer came: {Words} words", AskSanta.Words(text));
            return text;
        }
        finally
        {
            if (ct.IsCancellationRequested) await StopListeningAsync();
            await train.SendCommandAsync(TrainCommandKind.Flag, seconds: 0);
        }
    }

    async Task RightAsync(Run run, QuizQuestion q, string? say, CancellationToken ct)
    {
        run.Verdict = "right";
        run.State = "answer";
        await AnnounceAsync("That's right!", q.Answer, 12);
        await PlayAsync("quiz-right.wav", "the quiz's right-answer bells", ct);
        var cheer = say ?? Pick(Cheers);
        var song = q.Song is not null && !cheer.Contains(q.Answer, StringComparison.OrdinalIgnoreCase) ? $" It was {q.Answer}." : "";
        var flakes = q.Bonus ? "That's two snowflakes!" : "";
        await SayAsync($"{cheer}{song} {flakes} {q.Fact}", ct);
    }

    async Task RevealAsync(Run run, QuizQuestion q, string lead, CancellationToken ct)
    {
        run.Verdict = "answer given";
        run.State = "answer";
        await AnnounceAsync("The answer:", q.Answer, 15);
        await SayAsync($"{lead} The answer was {q.Answer}. {q.Fact}", ct);
    }

    /// <summary>An elf said a finished question was right after all: Santa says so, and the snowflakes are added.</summary>
    async Task SettleOwedAsync(Run run, CancellationToken ct)
    {
        QuizTurn? owed;
        lock (_lock)
        {
            owed = run.Owed;
            if (owed is null) return;
            var flakes = owed.Bonus ? 2 : 1;
            var i = run.Turns.IndexOf(owed);
            if (i >= 0) run.Turns[i] = owed with { Outcome = "right (an elf said so)", Snowflakes = flakes };
            run.Snowflakes += flakes;
            run.Owed = null;
            SaveProgress(run);
        }
        log.LogInformation("Quiz: an elf said the last answer was right after all");
        await SayAsync($"Wait a moment! The elves say your answer was right after all! " +
            $"{(owed.Bonus ? "That's two more snowflakes" : "That's one more snowflake")}. Ho ho ho!", ct);
    }

    async Task FinaleAsync(Run run, CancellationToken ct)
    {
        run.State = "finale";
        (run.Question, run.Resolved) = (null, true);
        var n = run.Snowflakes;
        var share = run.Most > 0 ? (double)n / run.Most : 0;
        var earlier = Current.Played.Where(p => p.Id != run.Id && p.Ended is not null && p.EndedBecause is null && p.Most > 0)
            .Select(p => (double)p.Snowflakes / p.Most).ToList();
        var best = earlier.Count > 0 && share > earlier.Max();
        await AnnounceAsync("Snowflakes:", $"{n} out of {run.Most}!", 30);
        await PlayAsync("quiz-fanfare.wav", "the quiz's fanfare", ct);
        var praise = share >= 0.8 ? "What a team! The elves are dancing in the snow!"
            : share >= 0.5 ? "Well played, team! The reindeer are very impressed."
            : "Thank you for playing! Every snowflake makes the North Pole sparkle.";
        await SayAsync($"That's the end of Santa's quiz! You won {n} {(n == 1 ? "snowflake" : "snowflakes")} out of " +
            $"{run.Most}. {(best ? "That's your best quiz yet! " : "")}{praise}", ct);
        if (_o.Laps) await LapAsync(run, "Time for a victory lap on the mail train!", ("Victory lap!", $"{n} snowflakes!"), ct);
        run.State = "song";
        await SayAsync("Merry Christmas, quiz team! Here's a carol to end with. Ho ho ho!", ct);
        var songs = surprises.Songs();
        if (songs.Count > 0) await surprises.PlaySongAsync(songs[Random.Shared.Next(songs.Count)].File, ct);
    }

    /// <summary>
    /// The mail train goes round, carrying the next round (or for a victory lap). When it can't go, its sounds play
    /// instead; with laps switched off in the settings, nothing.
    /// </summary>
    async Task LapAsync(Run run, string words, (string Top, string Bottom) board, CancellationToken ct)
    {
        if (!_o.Laps) return;
        run.State = "lap";
        (run.Question, run.Resolved) = (null, true);
        await AnnounceAsync(board.Top, board.Bottom, 20);
        await SayAsync(words, ct);
        if (SpinPossible())
        {
            var id = Guid.NewGuid();
            var done = new TaskCompletionSource<MailStage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _laps[id] = done;
            run.Lap = id;
            try
            {
                if (await train.SpinAsync(id, IdleTrip.Lap, idle: false))
                {
                    var ended = await Task.WhenAny(done.Task, Task.Delay(LongestLap, ct));
                    ct.ThrowIfCancellationRequested();
                    var stage = ended == done.Task ? done.Task.Result : (MailStage?)null;
                    if (stage != MailStage.Rejected)
                    {
                        // Round it went, or it set off and stopped, or it's taking too long: the quiz carries on.
                        log.LogInformation("Quiz: the train's lap is over ({Stage})", stage?.ToString() ?? "it took too long");
                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                        return;
                    }
                    log.LogInformation("Quiz: the signal box said no to the lap: the train's sounds instead");
                }
            }
            finally
            {
                _laps.TryRemove(id, out _);
                run.Lap = null;
            }
        }
        await PlayFilesAsync(new[] { "train-start.wav", "train-rolling.wav", "train-rolling.wav", "train-stop.wav" }
            .Select(Sound).OfType<string>().ToList(), "the quiz's train sounds", ct);
    }

    bool SpinPossible() => train.TrainCanGo && train.State is { DryRun: false, Driving: false, Busy: false } s
        && s.Position != TrainPosition.Unknown;

    async Task EndAsync(Run run)
    {
        try
        {
            await StopListeningAsync();
            await train.SendCommandAsync(TrainCommandKind.Flag, seconds: 0);
            if (run.EndedBecause == ElfEnded && !_stopping.IsCancellationRequested)
                await SayAsync("Let's stop the quiz there. Thank you for playing, team! Ho ho ho!", _stopping);
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested)
        {
            log.LogDebug(ex, "Ending the quiz went wrong");
        }
        finally
        {
            lock (_lock)
            {
                run.Ended = DateTimeOffset.Now;
                SaveProgress(run);
                var songs = run.Quiz.Rounds.Take(run.Round + 1).SelectMany(r => r.Questions).Select(q => q.Song).OfType<string>();
                Save(Current with { RecentSongs = [.. Current.RecentSongs.Where(s => !songs.Contains(s)), .. songs] });
                _run = null;
            }
            speaker.InQuiz = false;
            surprises.Interrupt(); // the station stays quiet a few minutes after the quiz, as after a letter
            ask.RefreshEars();
            run.Stop.Dispose();
            log.LogInformation("Santa's quiz is over: {Snowflakes} of {Most} snowflakes{Why}", run.Snowflakes, run.Most,
                run.EndedBecause is { } why ? $", stopped early as {why}" : "");
        }
    }

    /// <summary>The played quiz's record brought up to date. Call it holding the lock.</summary>
    void SaveProgress(Run run)
    {
        var played = Current.Played.Select(p => p.Id != run.Id ? p : p with
        {
            Ended = run.Ended, EndedBecause = run.Ended is null ? null : run.EndedBecause, Snowflakes = run.Snowflakes,
            Turns = [.. run.Turns], Usages = [.. run.Usages],
        }).ToList();
        Save(Current with { Played = played });
    }

    // ---- Speaking and playing --------------------------------------------------------------------------------------

    /// <summary>Santa says it in Piper's voice, a sentence at a time.</summary>
    async Task SayAsync(string words, CancellationToken ct)
    {
        await using (var speech = new SantaSpeech(voice, speaker, log, ct, "Santa's quiz"))
        {
            var splitter = new SentenceSplitter();
            foreach (var sentence in splitter.Add(words.Trim() + " ")) await speech.Say(sentence);
            if (splitter.Flush() is { } rest) await speech.Say(rest);
            await speech.FinishAsync();
        }
        ct.ThrowIfCancellationRequested();
    }

    async Task PlayAsync(string sound, string what, CancellationToken ct)
    {
        if (Sound(sound) is { } file) await PlayFilesAsync([file], what, ct);
    }

    async Task PlayFilesAsync(IReadOnlyList<string> files, string what, CancellationToken ct)
    {
        if (files.Count == 0) return;
        await speaker.OneAtATime.WaitAsync(ct);
        try
        {
            await speaker.PlayAsync(files, what, ct, santa: false);
        }
        finally
        {
            speaker.OneAtATime.Release();
        }
        ct.ThrowIfCancellationRequested();
    }

    Task AnnounceAsync(string top, string bottom, double seconds) => train.AnnounceAsync(top, bottom, seconds);

    Task StopListeningAsync() => mqtt.PublishAsync(Topics.EarsStop, new EarsStop(ChatOver: true));

    static string? Sound(string name) =>
        Path.Combine(AppContext.BaseDirectory, "sounds", name) is var path && System.IO.File.Exists(path) ? path : null;

    static string Pick(string[] lines) => lines[Random.Shared.Next(lines.Length)];

    static string Words(int n) => n switch
    {
        1 => "one", 2 => "two", 3 => "three", 4 => "four", 5 => "five", 6 => "six", 7 => "seven", 8 => "eight",
        9 => "nine", _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    // ---- Saved -----------------------------------------------------------------------------------------------------

    /// <summary>Played quizzes older than KeepDays go.</summary>
    void Prune()
    {
        var since = DateTimeOffset.Now.AddDays(-Math.Max(1, _o.KeepDays));
        lock (_lock)
        {
            if (Current.Played.Any(p => p.Started < since && (_run is null || p.Id != _run.Id)))
                Save(Current with { Played = [.. Current.Played.Where(p => p.Started >= since || p.Id == _run?.Id)] });
        }
    }

    Saved Load()
    {
        try
        {
            if (System.IO.File.Exists(File) && JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File)) is { } saved)
                return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File}: {Message}", File, ex.Message);
        }
        return new Saved(null, [], [], [], []);
    }

    /// <summary>Call it holding the lock.</summary>
    void Save(Saved saved)
    {
        _saved = saved;
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(saved));
    }

    /// <param name="Next">The quiz Start plays; null until Claude has written one, when the built-in quiz stands in.</param>
    /// <param name="Writing">What writing quizzes and swapping questions cost, by day.</param>
    /// <param name="Recent">The questions asked or written lately, which Claude is told not to repeat.</param>
    /// <param name="RecentSongs">The carols the sound round played, the latest last.</param>
    sealed record Saved(QuizSet? Next, List<PlayedQuiz> Played, List<UsageDay> Writing, List<string> Recent,
        List<string> RecentSongs);

    sealed record UsageDay(DateOnly Day, TokenUsage Usage);

    sealed class Run(QuizSet quiz, bool byVoice, CancellationTokenSource stop)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public QuizSet Quiz { get; } = quiz;
        public bool ByVoice { get; } = byVoice;
        public CancellationTokenSource Stop { get; } = stop;
        public DateTimeOffset Started { get; } = DateTimeOffset.Now;
        public DateTimeOffset? Ended { get; set; }
        public int Most { get; } = quiz.Rounds.Sum(r => r.Questions.Sum(q => q.Bonus ? 2 : 1));
        public string State { get; set; } = "starting";
        public int Round { get; set; } = -1;
        public int Number { get; set; }
        public QuizQuestion? Question { get; set; }
        public bool Resolved { get; set; }
        public string? Heard { get; set; }
        public string? Verdict { get; set; }
        public int Snowflakes { get; set; }
        public int Silent { get; set; }
        public List<QuizTurn> Turns { get; } = [];
        public List<TokenUsage> Usages { get; } = [];
        public CancellationTokenSource? Step { get; set; }
        public QuizControl? Pending { get; set; }
        public QuizTurn? Owed { get; set; }
        public Guid? Lap { get; set; }
        public string? EndedBecause { get; set; }
    }
}

/// <summary>The start of a carol, for the sound round: a few seconds of its WAV, fading out at the end.</summary>
public static class WavClip
{
    const double FadeSeconds = 1.5;

    /// <summary>A new WAV file of the first <paramref name="seconds"/> of <paramref name="file"/>; null if it can't.</summary>
    public static string? Cut(string file, double seconds)
    {
        try
        {
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length < 44 || System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF"
                || System.Text.Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
                return null;
            int channels = 0, rate = 0, bits = 0, format = 0, dataAt = -1, dataSize = 0;
            for (var at = 12; at + 8 <= bytes.Length;)
            {
                var id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
                var size = BitConverter.ToInt32(bytes, at + 4);
                if (id == "fmt ")
                {
                    format = BitConverter.ToInt16(bytes, at + 8);
                    channels = BitConverter.ToInt16(bytes, at + 10);
                    rate = BitConverter.ToInt32(bytes, at + 12);
                    bits = BitConverter.ToInt16(bytes, at + 22);
                }
                else if (id == "data")
                {
                    dataAt = at + 8;
                    dataSize = Math.Min(size, bytes.Length - dataAt);
                    break;
                }
                at += 8 + size + (size & 1);
            }
            if (format != 1 || bits != 16 || channels < 1 || rate <= 0 || dataAt < 0) return null;
            var block = channels * 2;
            var frames = Math.Min(dataSize / block, (int)(seconds * rate));
            var pcm = new short[frames * channels];
            Buffer.BlockCopy(bytes, dataAt, pcm, 0, frames * block);
            var fade = Math.Min(frames, (int)(FadeSeconds * rate));
            for (var f = frames - fade; f < frames; f++)
            {
                var gain = (frames - f) / (double)fade;
                for (var c = 0; c < channels; c++) pcm[f * channels + c] = (short)(pcm[f * channels + c] * gain);
            }
            var path = Path.Combine(Path.GetTempPath(), $"quiz-carol-{Guid.NewGuid():N}.wav");
            using var output = new BinaryWriter(File.Create(path));
            output.Write("RIFF"u8);
            output.Write(36 + frames * block);
            output.Write("WAVEfmt "u8);
            output.Write(16);
            output.Write((short)1);
            output.Write((short)channels);
            output.Write(rate);
            output.Write(rate * block);
            output.Write((short)block);
            output.Write((short)16);
            output.Write("data"u8);
            output.Write(frames * block);
            var data = new byte[frames * block];
            Buffer.BlockCopy(pcm, 0, data, 0, data.Length);
            output.Write(data);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { } // still open somewhere: a leftover does no harm
    }
}
