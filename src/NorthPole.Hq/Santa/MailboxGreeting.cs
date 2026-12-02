using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Options;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Santa;

/// <summary>
/// The elves' hello at the mailbox: when the train stops to take a letter, a line on Santa's speakers that greets the
/// letter's writer by name. Claude writes a fresh one for each of the family once a day, Piper speaks it, and it's
/// ready long before the train is: it's made when the wish page opens, or at the latest when the letter is posted. With
/// no Claude, a friendly line of the elves' own stands in. When Santa has recorded greetings (<see cref="SantaLines"/>),
/// one of those plays instead, the same for everyone, and nothing is written or spoken for it.
/// </summary>
public sealed partial class MailboxGreeting(
    IOptions<HqOptions> options,
    IServiceProvider services,
    StationSpeaker speaker,
    ILogger<MailboxGreeting> log)
{
    static readonly string[] OwnLines =
    [
        "Hello {0}! The elves are ready to take today's wish to the North Pole.",
        "Ho ho, {0}! Your letter is on the mail train, and the elves are ready for today's wish.",
        "Welcome to the mailbox, {0}! The elves are all set to carry today's wish to Santa.",
    ];

    readonly HqOptions _o = options.Value;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<string, Task> _making = new();
    Dictionary<string, Greeting>? _greetings;

    /// <param name="Brain">Who wrote it: the model's name, or "offline" for the elves' own line.</param>
    public sealed record Greeting(string Text, string? VoiceFile, string Brain, TokenUsage? Usage);

    string File => Path.Combine(Path.GetFullPath(_o.DataDirectory), "greetings.json");

    static string Key(string childId, DateOnly day) => $"{childId}|{day:yyyy-MM-dd}";

    /// <summary>Makes today's greeting for <paramref name="child"/> if there isn't one yet. Never throws.</summary>
    public Task PrepareAsync(ChildOptions child)
    {
        if (Recorded() is not null) return Task.CompletedTask; // Santa's recording plays: nothing to make
        var key = Key(child.Id, Calendar.Today);
        if (Find(key) is not null) return Task.CompletedTask;
        return _making.GetOrAdd(key, _ => MakeAsync(child, key));
    }

    /// <summary>Waits up to <paramref name="wait"/> for today's greeting, making it if need be.</summary>
    public async Task ReadyAsync(ChildOptions child, TimeSpan wait, CancellationToken ct)
    {
        try { await PrepareAsync(child).WaitAsync(wait, ct); }
        catch (TimeoutException) { log.LogInformation("{Child}'s greeting isn't ready yet: the train goes without it", child.Tag); }
    }

    /// <summary>
    /// The train has stopped at the mailbox for <paramref name="child"/>'s letter: today's greeting on Santa's speakers,
    /// if it's ready and the speakers are free within a few seconds. The train's sounds wait for it to finish. Santa's
    /// recorded greeting, when there is one, plays instead of the elves'.
    /// </summary>
    public async Task PlayAsync(ChildOptions child)
    {
        if (!_o.Voice.PlayOnStation) return;
        try
        {
            var recorded = Recorded();
            var path = recorded;
            if (path is null)
            {
                var voice = services.GetRequiredService<SantaVoice>();
                if (Find(Key(child.Id, Calendar.Today)) is not { VoiceFile: { } file } || voice.PathOf(file) is not { } made
                    || !System.IO.File.Exists(made)) return;
                path = made;
            }
            // The train's stopping sound from its trip to the mailbox may still be playing: the greeting waits for it.
            if (!await speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(10)))
            {
                log.LogInformation("The speakers stayed busy, so the train loads {Child}'s letter without a greeting", child.Tag);
                return;
            }
            try
            {
                await speaker.PlayAsync([path],
                    recorded is null ? $"the elves greeting {child.Tag}" : $"Santa greeting {child.Tag}",
                    CancellationToken.None, santa: recorded is not null);
            }
            finally
            {
                speaker.OneAtATime.Release();
            }
        }
        catch (Exception ex)
        {
            log.LogWarning("The elves' greeting didn't play: {Message}", ex.Message);
        }
    }

    /// <summary>What Claude's greetings have cost, for the workshop's Costs drawer.</summary>
    public IReadOnlyList<(DateOnly Day, TokenUsage Usage)> Usages()
    {
        lock (_lock)
        {
            return Loaded().Where(g => g.Value.Usage is not null)
                .Select(g => (DateOnly.ParseExact(g.Key[(g.Key.IndexOf('|') + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture), g.Value.Usage!))
                .ToList();
        }
    }

    async Task MakeAsync(ChildOptions child, string key)
    {
        try
        {
            var today = Calendar.Today;
            var (text, brain, usage) = await WriteAsync(child, today);
            var voice = services.GetRequiredService<SantaVoice>();
            // The elves speak with Piper even when Santa speaks from the cloud. The file goes by the child's tag, so a
            // speaker's error that names it names no child.
            var file = await voice.SynthesizeAsync($"greeting-{child.Tag}-{today:yyyy-MM-dd}.wav", text, CancellationToken.None,
                santa: false);
            Save(key, new Greeting(text, file, brain, usage));
            // Its words stay in data/greetings.json; the log says only that it's ready.
            log.LogInformation("Today's mailbox greeting for {Child} is ready ({Brain})", child.Tag, brain);
        }
        catch (Exception ex)
        {
            log.LogWarning("Couldn't make {Child}'s mailbox greeting: {Message}", child.Tag, ex.Message);
        }
        finally
        {
            _making.TryRemove(key, out _);
        }
    }

    /// <summary>Claude's line for today, or the elves' own when Claude is off, away or wrote something unusable.</summary>
    async Task<(string Text, string Brain, TokenUsage? Usage)> WriteAsync(ChildOptions child, DateOnly today)
    {
        var own = string.Format(OwnLines[Math.Abs(today.DayNumber) % OwnLines.Length], child.Name);
        // HQ has a Claude client only when Santa's brain is Claude.
        if (_o.Santa.Brain != BrainMode.Claude || services.GetService<AnthropicClient>() is not { } client)
            return (own, "offline", null);
        try
        {
            var yesterday = Find(Key(child.Id, today.AddDays(-1)))?.Text;
            var about = (child.Age is { } age ? $", age {age}" : "") +
                        (string.IsNullOrWhiteSpace(child.AboutMe) ? "" : $". About them: {child.AboutMe}");
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = _o.Santa.Model,
                MaxTokens = 1024,
                OutputConfig = new OutputConfig { Effort = Effort.Low },
                System = $"""
                    You are one of Santa's elves at the mailbox station of a toy mail train in a family home. Someone in
                    the family has just posted a letter to Santa, and the train has stopped to carry it to the North Pole.
                    Write ONE cheerful sentence, at most 20 words, that you say out loud to greet them by name and tell them
                    the elves are ready to take today's wish. Use their name exactly as given. Make it feel fresh today:
                    you may mention the day, the countdown to Christmas, snow, the reindeer or the workshop. Never promise
                    presents, never ask a question, and never mention being an AI. Plain text only: no emoji, no quotation
                    marks. Write in {_o.Santa.Language}.
                    """,
                Messages =
                [
                    new UserMessageParam
                    {
                        Content = $"Their name: {child.Name}{about}.\n" +
                                  $"Today: {today.ToString("dddd d MMMM", CultureInfo.InvariantCulture)} " +
                                  $"({Calendar.Countdown(today, _o.PresentsOn)})." +
                                  (yesterday is null ? "" : $"\nYesterday you said: {yesterday} Say something different."),
                    },
                ],
            });
            var text = Spaces().Replace(string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text)), " ")
                .Trim().Trim('"', '“', '”');
            var usage = new TokenUsage(_o.Santa.Model, response.Usage.InputTokens, response.Usage.OutputTokens,
                response.Usage.CacheReadInputTokens ?? 0, response.Usage.CacheCreationInputTokens ?? 0);
            return text.Length is > 0 and <= 220 && text.Contains(child.Name, StringComparison.OrdinalIgnoreCase)
                ? (text, _o.Santa.Model, usage)
                : (own, "offline", usage); // paid for, but not one to say: the elves' own instead
        }
        catch (Exception ex)
        {
            log.LogWarning("Claude couldn't write {Child}'s greeting, so the elves use their own: {Message}", child.Tag, ex.Message);
            return (own, "offline", null);
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Santa's recorded greeting for today, if he has any.</summary>
    string? Recorded() => services.GetRequiredService<SantaLines>().Greeting(Calendar.Today);

    Greeting? Find(string key)
    {
        lock (_lock) return Loaded().GetValueOrDefault(key);
    }

    /// <summary>Keeps today's and yesterday's greetings; older ones go, with their recordings.</summary>
    void Save(string key, Greeting greeting)
    {
        lock (_lock)
        {
            var all = Loaded();
            all[key] = greeting;
            var keep = Calendar.Today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var old in all.Where(g => string.CompareOrdinal(g.Key[(g.Key.IndexOf('|') + 1)..], keep) < 0).ToList())
            {
                all.Remove(old.Key);
                if (old.Value.VoiceFile is { } file)
                {
                    try { System.IO.File.Delete(services.GetRequiredService<SantaVoice>().PathOf(file)!); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(all));
        }
    }

    Dictionary<string, Greeting> Loaded()
    {
        if (_greetings is not null) return _greetings;
        try
        {
            if (System.IO.File.Exists(File))
                _greetings = JsonSerializer.Deserialize<Dictionary<string, Greeting>>(System.IO.File.ReadAllText(File));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read the greetings from {File} ({Message}); starting afresh", File, ex.Message);
        }
        return _greetings ??= [];
    }
}
