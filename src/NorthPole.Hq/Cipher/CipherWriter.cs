using System.Globalization;
using System.Text;
using Anthropic;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Anthropic.Services;
using Microsoft.Extensions.Options;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Cipher;

/// <summary>What Claude writes for one card (structured outputs, so it always parses).</summary>
[SchemaClass("One day's Elf Cipher puzzle card for two children who solve it together.")]
public sealed class CipherDraft
{
    [SchemaProperty("A short, fun title for the card, at most 5 words.")]
    public string Title { get; set; } = "";

    [SchemaProperty("One or two sentences from the elves that set the scene for today's puzzle.")]
    public string Story { get; set; } = "";

    [SchemaProperty("The puzzle as the children read it, following the instructions for this kind of card.")]
    public string Puzzle { get; set; } = "";

    [SchemaProperty("For the code kinds only: the plain secret message, which the page encodes. Otherwise an empty string.")]
    public string Message { get; set; } = "";

    [SchemaProperty("The answer the children type: one or two words, letters only, with exactly one right answer.")]
    public string Answer { get; set; } = "";

    [SchemaProperty("Other spellings or forms of the answer that should also count as right. Often empty.")]
    public List<string> Alternatives { get; set; } = [];

    [SchemaProperty("A gentle first hint that nudges without giving the answer away.")]
    public string Hint1 { get; set; } = "";

    [SchemaProperty("A stronger second hint that nearly gives it away.")]
    public string Hint2 { get; set; } = "";

    [SchemaProperty("An optional harder bonus question linked to today's card, for the older child to lead, with a short answer. Asked of both children together, never naming either.")]
    public string Bonus { get; set; } = "";

    [SchemaProperty("The bonus question's answer: one or two words or a number.")]
    public string BonusAnswer { get; set; } = "";

    [SchemaProperty("What Santa says out loud when the card is cracked: at most 25 words, warm and a little funny.")]
    public string SolvedLine { get; set; } = "";
}

/// <summary>
/// Claude drafts the Elf Cipher's cards in November, one at a time, for the grown-ups to read, change or redraft in the
/// workshop long before December, so everything the children see is ready, checked and kept here, and works with no
/// internet. HQ works out the codes itself from Claude's plain message, so a code is never wrong.
/// </summary>
public sealed class CipherWriter(IOptions<HqOptions> options, IServiceProvider services, ILogger<CipherWriter> log)
{
    readonly HqOptions _o = options.Value;

    /// <summary>Whether there's a Claude to write with: HQ has a client only when Santa's brain is Claude.</summary>
    public bool Available => _o.Santa.Brain == BrainMode.Claude && services.GetService<AnthropicClient>() is not null;

    /// <summary>Another day's card, as far as a new draft needs it: its answer and its bonus question.</summary>
    public sealed record OtherCard(string Answer, string Bonus);

    /// <summary>
    /// A new draft for one card, written into <paramref name="card"/> (its kind stays). <paramref name="others"/> are the
    /// other written cards, so no two days share an answer or the same kind of bonus; <paramref name="note"/> is a
    /// grown-up's wish for this one.
    /// </summary>
    public async Task WriteAsync(CipherCard card, DateOnly date, IReadOnlyList<OtherCard> others, string? note, CancellationToken ct)
    {
        var client = services.GetService<AnthropicClient>() ?? throw new InvalidOperationException("Claude is off: Santa's brain isn't Claude");
        var response = await client.Messages.Create<CipherDraft>(new MessageCreateParams
        {
            Model = _o.Santa.Model,
            MaxTokens = 4096,
            System = new List<TextBlockParam> { new() { Text = SystemPrompt(), CacheControl = new CacheControlEphemeral() } },
            Messages = [new UserMessageParam { Content = Request(card, date, others, note) }],
        }, ct);
        var draft = response.Content.Select(b => b.Parsed()).OfType<CipherDraft>().FirstOrDefault()
                    ?? throw new InvalidOperationException("Claude returned no card");

        var usage = new TokenUsage(_o.Santa.Model, response.Usage.InputTokens, response.Usage.OutputTokens,
            response.Usage.CacheReadInputTokens ?? 0, response.Usage.CacheCreationInputTokens ?? 0);
        var message = CipherCodes.Message(draft.Message, card.Kind);
        if (CipherCodes.Normalise(draft.Answer).Length == 0) throw new InvalidOperationException("Claude's card had no answer");
        if (IsCode(card.Kind) && CipherCodes.Letters(message).Length == 0) throw new InvalidOperationException("Claude's card had no message to encode");

        card.Title = Tidy(draft.Title);
        card.Story = Tidy(draft.Story);
        card.Puzzle = Tidy(draft.Puzzle);
        card.Message = IsCode(card.Kind) ? message : "";
        card.Shift = 2 + card.Day % 4; // 2 to 5 places: enough to puzzle over, few enough to count on fingers
        card.Answer = Tidy(draft.Answer);
        card.Alternatives = draft.Alternatives.Select(Tidy)
            .Where(a => a.Length > 0 && CipherCodes.Normalise(a) != CipherCodes.Normalise(card.Answer)).Distinct().ToList();
        card.Hints = new[] { draft.Hint1, draft.Hint2 }.Select(Tidy).Where(h => h.Length > 0).ToList();
        card.Bonus = Tidy(draft.Bonus);
        card.BonusAnswer = Tidy(draft.BonusAnswer);
        card.SolvedLine = Tidy(draft.SolvedLine);
        card.Brain = _o.Santa.Model;
        card.Usage = usage;
        card.DraftedOn = Calendar.Today;
        log.LogInformation("Claude drafted cipher card {Day} ({Kind}), ${Cost:0.0000}",
            card.Day, card.Kind, usage.EstimatedCostUsd);
    }

    public static bool IsCode(CipherKind kind) =>
        kind is CipherKind.Caesar or CipherKind.Morse or CipherKind.Pigpen or CipherKind.Numbers;

    /// <summary>
    /// Trimmed, and without a stray brace at either end: now and then a draft's text ends "…a breath.}", a leftover of
    /// the JSON it came in. A brace with its partner stays.
    /// </summary>
    public static string Tidy(string? text)
    {
        var s = (text ?? "").Trim();
        while (s.EndsWith('}') && s.Count(c => c == '}') > s.Count(c => c == '{')) s = s[..^1].TrimEnd();
        while (s.StartsWith('{') && s.Count(c => c == '{') > s.Count(c => c == '}')) s = s[1..].TrimStart();
        return s;
    }

    /// <summary>The same for every card, so it's cached after the first.</summary>
    string SystemPrompt()
    {
        var sb = new StringBuilder($"""
            You are the head elf in Santa's code-breaking workshop. You write the Elf Cipher: one puzzle card a day from
            {Span()} for one family's children, who always solve each card together, as a team. The card
            arrives on a LEGO mail train that runs from a mailbox in the family's home to a North Pole station, and the
            children read it on a phone. Solving it wins one letter of a secret password for Christmas Eve.

            How the cards work:
            - The main puzzle is one the younger child can crack with a little help. The bonus is a harder extra layer
              for the older one to lead. Nothing is ever a race: no scores, no timers, no "who got it first", and never
              set the children against each other.
            - Speak to the children together ("you two", "team"). Never name one of them, and never single one out with
              a challenge or a job of their own.
            - The answer is simply today's answer. Never call it the password or a password word: cracking the card
              wins one letter of the password, which the page hands out.
            - Vary the bonus from day to day: a sum, a fact from science or nature, a word puzzle, a pattern, a bit of
              history. Never repeat the kind of bonus another day already has; the request lists them.
            - Christmas and winter themes: Santa, the reindeer, the elves, snow, the workshop, the mail train. Now and then
              use this family's own Christmas world, below.
            - The answer has exactly one right reading, is one or two ordinary words, and is spelled the usual way.
            - Hints help, in two steps: the first a gentle nudge, the second nearly gives it away.
            - No chores, no tasks round the house, nothing that needs anything but the card, a pencil and their heads.
            - Never ask for personal information. Never mention being an AI.
            - Write in {_o.Santa.Language}.

            The kinds of card, and what goes where:
            - Riddle: Puzzle is a riddle of two to four lines, rhyming if it can. Message is empty.
            - Logic: Puzzle is a short logic puzzle (who is who, what goes where) with a one-word answer. Message is empty.
            - Anagram: the page shows the answer's letters jumbled. Puzzle is a clue to the word. The answer is one
              Christmas word or two short ones, 5 to 12 letters. Message is empty.
            - Caesar: Message is the secret, at most 50 letters, which the page shows with every letter moved a few
              places along the alphabet and tells them how many. Puzzle says to decode it and then answer it. The
              decoded message is a question or riddle whose answer is the answer, or it says the answer outright.
            - Morse: as Caesar, but Message is at most 25 letters, since Morse is long. The page shows a Morse key.
            - Pigpen: as Caesar, but Message is at most 30 letters. The page shows the pigpen key.
            - Numbers: as Caesar, with A = 1 to Z = 26, Message at most 30 letters. The page shows the key.
            For the codes, never put the code itself in Puzzle (the page draws it from Message), and never say how many
            places the letters moved (the page says so). Write Message as ordinary words with one space between them,
            like WHAT DOES SANTA RIDE, never run together: the spaces are what let a young child find each word.
            """);

        var children = _o.Family.Where(c => !c.UnlimitedWishes && !c.GrownUp).ToList();
        if (children.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("The children:");
            foreach (var child in children)
                sb.AppendLine($"- {child.Name}{(child.Age is { } age ? $", age {age}" : "")}{(string.IsNullOrWhiteSpace(child.AboutMe) ? "" : $": {child.AboutMe}")}");
        }
        if (!string.IsNullOrWhiteSpace(_o.Santa.FamilyLore))
        {
            sb.AppendLine();
            sb.AppendLine("This family's Christmas world:");
            sb.AppendLine(_o.Santa.FamilyLore.Trim());
        }
        return sb.ToString();
    }

    /// <summary>"1 to 24 December": the cipher's days, from its first day and its number of cards.</summary>
    string Span()
    {
        var year = Calendar.Today.Year;
        var first = DateOnly.TryParseExact($"{year}-{_o.Cipher.FirstDay?.Trim()}", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) ? day : new DateOnly(year, 12, 1);
        var last = first.AddDays(Math.Clamp(_o.Cipher.Days, 1, 31) - 1);
        var month = (DateOnly d) => d.ToString("MMMM", CultureInfo.InvariantCulture);
        return first.Month == last.Month
            ? $"{first.Day} to {last.Day} {month(last)}"
            : $"{first.Day} {month(first)} to {last.Day} {month(last)}";
    }

    static string Request(CipherCard card, DateOnly date, IReadOnlyList<OtherCard> others, string? note)
    {
        var sb = new StringBuilder($"Write card {card.Day} of the Elf Cipher, for {date.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}. Kind: {card.Kind}.");
        if (others.Count > 0)
            sb.Append($"\nOther days' answers, which this one must not repeat: {string.Join(", ", others.Select(o => o.Answer))}.");
        var bonuses = others.Select(o => o.Bonus.Trim()).Where(b => b.Length > 0).ToList();
        if (bonuses.Count > 0)
            sb.Append("\nOther days' bonus questions, whose kind this one's bonus must not repeat:\n- " + string.Join("\n- ", bonuses));
        if (!string.IsNullOrWhiteSpace(card.Answer))
            sb.Append($"\nThe last draft's answer was {card.Answer}: make a new card, with a different answer unless the grown-up's wish below says otherwise.");
        if (!string.IsNullOrWhiteSpace(note))
            sb.Append($"\nA grown-up's wish for this card: {note.Trim()}");
        return sb.ToString();
    }
}
