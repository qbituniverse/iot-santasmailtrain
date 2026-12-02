using System.Text.Json;
using Anthropic;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Anthropic.Services;
using Microsoft.Extensions.Options;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Santa;

/// <summary>One joke, fact or riddle for an idle surprise.</summary>
[SchemaClass("A short, kind Christmas joke, fact or riddle that Santa says out loud to a family.")]
public sealed class TriviaItem
{
    [SchemaProperty("What it is.", Enum = new object[] { "joke", "fact", "riddle" })]
    public string Kind { get; set; } = "fact";

    [SchemaProperty("What Santa says first: a joke's question, the whole fact, or a riddle's question. Under 30 words, " +
        "written for the ear.")]
    public string Text { get; set; } = "";

    [SchemaProperty("A joke's punchline or a riddle's answer, under 12 words; an empty string for a fact.")]
    public string Answer { get; set; } = "";

    [SchemaProperty("A teaser for a 16-character station board: plain ASCII letters, digits and simple punctuation, at " +
        "most 16 characters, such as 'Santa's joke!' or 'Reindeer fact'.")]
    public string Board { get; set; } = "";
}

[SchemaClass("Today's batch of Christmas jokes, facts and riddles for Santa.")]
public sealed class TriviaBatch
{
    [SchemaProperty("Ten items: four jokes, three facts and three riddles, all different.")]
    public List<TriviaItem> Items { get; set; } = [];
}

/// <summary>
/// The jokes, facts and riddles Santa tells as idle surprises. Claude writes a fresh batch of ten each day, the first
/// time one is wanted, for well under a cent; they're told one each, and with no Claude, or once the day's batch is
/// told, a built-in list stands in.
/// </summary>
public sealed class ChristmasTrivia(IOptions<HqOptions> options, IServiceProvider services, ILogger<ChristmasTrivia> log)
{
    static readonly TriviaItem[] BuiltIn =
    [
        Joke("What do you call an elf who sings?", "A wrapper!", "Elf joke!"),
        Joke("Why does Santa have three gardens?", "So he can ho, ho, ho!", "Santa's joke!"),
        Joke("What do snowmen eat for breakfast?", "Snowflakes!", "Snowman joke!"),
        Joke("What did one snowman say to the other?", "Can you smell carrots?", "Snowman joke!"),
        Joke("Why was the Christmas tree so bad at knitting?", "It kept dropping its needles!", "Tree joke!"),
        Joke("What do you get if you cross a bell with a skunk?", "Jingle smells!", "Silly joke!"),
        Joke("How does a sheep say Merry Christmas?", "Fleece Navidad!", "Sheep joke!"),
        Joke("What kind of photos do elves take?", "Elf-ies!", "Elf joke!"),
        Joke("Where do snowmen keep their money?", "In a snow bank!", "Snowman joke!"),
        Joke("What do reindeer hang on their Christmas trees?", "Horn-aments!", "Reindeer joke!"),
        Joke("What do you call a cat on the beach at Christmas?", "Sandy Claws!", "Santa's joke!"),
        Joke("Why is it so cold at Christmas?", "Because it's in Decem-brrr!", "Brrr joke!"),
        Fact("Reindeer can see ultraviolet light, which helps them spot food and lichen in the snowy Arctic.", "Reindeer fact"),
        Fact("Every snowflake has six sides, because of the way water freezes into ice crystals.", "Snow fact"),
        Fact("At the North Pole the sun stays down all winter, so it's dark for months. Lucky Rudolph has a bright nose!", "North Pole fact"),
        Fact("Both boy and girl reindeer grow antlers, and the girls keep theirs all winter long.", "Reindeer fact"),
        Fact("Reindeer hooves change with the seasons: soft and spongy in summer, and hard enough in winter to grip the ice.", "Reindeer fact"),
        Fact("The North Pole isn't on land at all. It sits on thick sea ice, floating on the Arctic Ocean.", "North Pole fact"),
        Fact("A reindeer's nose warms up the freezing air before it reaches its lungs.", "Reindeer fact"),
        Fact("Jingle Bells was one of the first songs ever played in space, on a harmonica, in 1965.", "Space fact"),
        Fact("Long ago, Christmas trees were decorated with real apples and candles, before there were fairy lights.", "Tree fact"),
        Riddle("What has lots of needles but can't sew?", "A Christmas tree!", "Riddle time!"),
        Riddle("What falls all winter but never gets hurt?", "Snow!", "Riddle time!"),
        Riddle("What can you catch in winter with your eyes closed?", "A cold!", "Riddle time!"),
        Riddle("I have a shiny red nose and four hooves, and I fly once a year. Who am I?", "Rudolph!", "Who am I?"),
        Riddle("The more of me you make, the more you leave behind in the snow. What am I?", "Footsteps!", "Riddle time!"),
        Riddle("I'm tall when I'm young and short when I'm old, and I glow on the table at Christmas. What am I?", "A candle!", "Riddle time!"),
        Riddle("What has hands but can't wrap presents?", "A clock!", "Riddle time!"),
        Riddle("What goes oh, oh, oh?", "Santa walking backwards!", "Riddle time!"),
    ];

    readonly HqOptions _o = options.Value;
    readonly SemaphoreSlim _one = new(1, 1);
    readonly HashSet<int> _toldBuiltIn = [];

    string File => Path.Combine(Path.GetFullPath(_o.DataDirectory), "trivia.json");

    /// <summary>The next one to tell: from today's batch while it lasts, then from the built-in list. Never throws.</summary>
    public async Task<TriviaItem> NextAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var today = Calendar.Today;
            var saved = Load();
            if (saved?.Day != today) saved = await WriteAsync(today, ct) ?? new Saved(today, [], 0, null, saved?.History);
            if (saved.Told < saved.Items.Count)
            {
                var item = saved.Items[saved.Told];
                Save(saved with { Told = saved.Told + 1 });
                return item;
            }
            if (_toldBuiltIn.Count == BuiltIn.Length) _toldBuiltIn.Clear();
            int pick;
            do pick = Random.Shared.Next(BuiltIn.Length); while (!_toldBuiltIn.Add(pick));
            return BuiltIn[pick];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Santa's trivia went wrong ({Message}): a built-in one instead", ex.Message);
            return BuiltIn[Random.Shared.Next(BuiltIn.Length)];
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>What Claude's batches have cost, for the workshop's Costs drawer.</summary>
    public IReadOnlyList<(DateOnly Day, TokenUsage Usage)> Usages() =>
        Load()?.History?.Select(h => (h.Day, h.Usage)).ToList() ?? [];

    async Task<Saved?> WriteAsync(DateOnly day, CancellationToken ct)
    {
        if (_o.Santa.Brain != BrainMode.Claude || services.GetService<AnthropicClient>() is not { } client) return null;
        var ages = _o.Family.Where(c => c.Age is not null).Select(c => c.Age!.Value).Order().ToList();
        var who = ages.Count == 0 ? "children" : $"children aged {string.Join(" and ", ages.Distinct())}";
        try
        {
            var response = await client.Messages.Create<TriviaBatch>(new MessageCreateParams
            {
                Model = _o.Santa.Model,
                MaxTokens = 2048,
                Messages =
                [
                    new UserMessageParam
                    {
                        Content = $"""
                            You are writing for Santa, who now and then tells a family a little something on the speakers of
                            their toy mail train, for {who} and their grown-ups. Write today's batch: four jokes (a question and
                            its punchline), three fun facts about Christmas, winter, snow, reindeer or the Arctic, and three
                            riddles (a question and its answer). Keep every one short, kind, simple and easy to say out loud.
                            Facts must be true: only facts you are certain of, with no made-up numbers. Nothing scary, mean or
                            rude, nothing about which presents anyone will get, and no naughty or nice lists. Make them
                            different from the usual ones if you can. Today is {day:d MMMM}.
                            """,
                    },
                ],
            }, ct);
            var batch = response.Content.Select(block => block.Parsed()).OfType<TriviaBatch>().FirstOrDefault();
            var items = batch?.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)).Take(10).ToList() ?? [];
            var u = response.Usage;
            var usage = new TokenUsage(_o.Santa.Model, u.InputTokens, u.OutputTokens, u.CacheReadInputTokens ?? 0,
                u.CacheCreationInputTokens ?? 0);
            log.LogInformation("Claude wrote today's {Count} jokes, facts and riddles: {In} in / {Out} out tokens, ~${Cost:0.0000}",
                items.Count, usage.InputTokens, usage.OutputTokens, usage.EstimatedCostUsd);
            var history = Load()?.History ?? [];
            var saved = new Saved(day, items, 0, usage, [.. history, new DayUsage(day, usage)]);
            Save(saved);
            return saved;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Claude couldn't write today's jokes ({Message}): the built-in ones stand in", ex.Message);
            return null;
        }
    }

    Saved? Load()
    {
        try
        {
            return System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read {File}: {Message}", File, ex.Message);
            return null;
        }
    }

    void Save(Saved saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(saved));
    }

    static TriviaItem Joke(string text, string answer, string board) => new() { Kind = "joke", Text = text, Answer = answer, Board = board };
    static TriviaItem Fact(string text, string board) => new() { Kind = "fact", Text = text, Board = board };
    static TriviaItem Riddle(string text, string answer, string board) => new() { Kind = "riddle", Text = text, Answer = answer, Board = board };

    /// <param name="History">Every day's batch cost, kept for the workshop's Costs drawer.</param>
    sealed record Saved(DateOnly Day, List<TriviaItem> Items, int Told, TokenUsage? Usage, List<DayUsage>? History = null);

    sealed record DayUsage(DateOnly Day, TokenUsage Usage);
}
