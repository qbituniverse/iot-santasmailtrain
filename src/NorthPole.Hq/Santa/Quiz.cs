using System.Text.RegularExpressions;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Santa;

/// <summary>One quiz question, as Santa asks it.</summary>
/// <param name="Text">What Santa asks. In the sound round, what he asks once the music box has played.</param>
/// <param name="Answer">The answer, as Santa says it: "A robin", "Silent Night".</param>
/// <param name="Also">Other ways of saying it that count as right.</param>
/// <param name="Hint">A nudge for a second go, that doesn't give the answer away.</param>
/// <param name="Fact">A short fun fact Santa adds once the answer is out.</param>
/// <param name="Song">The sound round's carol, by its title; null for a spoken question.</param>
/// <param name="Bonus">The round's last, harder question: two snowflakes.</param>
public sealed record QuizQuestion(string Text, string Answer, List<string> Also, string Hint, string Fact,
    string? Song = null, bool Bonus = false);

/// <param name="Kind">christmas, sound or who: see <see cref="QuizKinds"/>.</param>
/// <param name="Intro">What Santa says as the round begins, after its title.</param>
public sealed record QuizRound(string Kind, string Title, string Intro, List<QuizQuestion> Questions);

/// <summary>A whole quiz, ready to play.</summary>
/// <param name="By">"claude", or "built-in" when Claude wasn't there to write one.</param>
/// <param name="Edited">An elf changed or swapped a question on the dashboard.</param>
/// <param name="Usage">What Claude's writing cost, swaps included.</param>
public sealed record QuizSet(Guid Id, DateTimeOffset Written, string By, List<QuizRound> Rounds, TokenUsage? Usage = null,
    bool Edited = false);

/// <summary>How one question went, for the dashboard.</summary>
/// <param name="Heard">What the ears heard, each go.</param>
/// <param name="Outcome">right, right after a hint, right (an elf said so), answer given, skipped.</param>
public sealed record QuizTurn(int Round, int Number, bool Bonus, string Question, string Answer, List<string> Heard,
    string Outcome, int Snowflakes);

/// <summary>A quiz that was played, or begun.</summary>
/// <param name="EndedBecause">Why it stopped early; null when it ran to the end.</param>
/// <param name="Most">The snowflakes it had to give.</param>
/// <param name="Usages">What Claude's judging cost.</param>
public sealed record PlayedQuiz(Guid Id, Guid QuizId, DateTimeOffset Started, bool ByVoice, DateTimeOffset? Ended,
    string? EndedBecause, int Snowflakes, int Most, List<QuizTurn> Turns, List<TokenUsage> Usages);

/// <summary>The round kinds, which take turns: Christmas and winter, the sound round, then "Who am I?".</summary>
public static class QuizKinds
{
    public const string Christmas = "christmas";
    public const string Sound = "sound";
    public const string Who = "who";

    static readonly string[] Order = [Christmas, Sound, Who];

    public static string For(int round) => Order[round % Order.Length];

    /// <summary>What Santa asks in the sound round, once the music box has played.</summary>
    public const string SongQuestion = "Which carol was the music box playing?";

    public static string Title(string kind, int round) => (kind, round >= Order.Length) switch
    {
        (Christmas, false) => "Christmas and winter",
        (Christmas, true) => "More Christmas and winter",
        (Sound, false) => "The sound round",
        (Sound, true) => "Another sound round",
        (Who, false) => "Who am I?",
        _ => "Who am I? Again!",
    };
}

/// <summary>
/// The quiz HQ plays when Claude can't write one: always the same questions, and carols from the station's own music.
/// Every fact here is one Santa can be sure of.
/// </summary>
public static class BuiltInQuiz
{
    static QuizQuestion Q(string text, string answer, string hint, string fact, params string[] also) =>
        new(text, answer, [.. also], hint, fact);

    static readonly QuizQuestion[] Christmas =
    [
        Q("What do children hang up on Christmas Eve, for Santa to fill with little presents?", "A stocking",
            "You wear one on your foot.",
            "Long ago, children put out their shoes instead, and on Saint Nicholas' Day many still do.",
            "stocking", "stockings", "sock", "socks"),
        Q("How many legs does a reindeer have?", "Four", "The same as a dog or a horse.",
            "A baby reindeer is called a calf, and it can stand up on its wobbly legs soon after it's born.", "4"),
        Q("What do we call water when it freezes hard?", "Ice", "Skaters glide on it.",
            "Ice floats because it's lighter than the water it froze from.", "ice"),
        Q("Which season comes after autumn: summer, winter or spring?", "Winter", "It's the coldest season of all.",
            "In the far north, the winter sun doesn't rise at all for weeks.", "winter"),
        Q("Which ocean is the North Pole in the middle of?", "The Arctic Ocean",
            "Its name sounds like the word for the cold, far north.",
            "There's no land at the North Pole: just sea ice a few metres thick, floating on the ocean.", "arctic"),
    ];

    static readonly QuizQuestion[] Who =
    [
        Q("I'm made of snow, with a carrot for a nose and buttons down my front. Who am I?", "A snowman",
            "Children build me in the garden.",
            "The tallest snowman ever built was taller than a ten-storey building.", "snowman", "snow man", "snowmen"),
        Q("I have a shiny red nose, and I lead Santa's sleigh on foggy nights. Who am I?", "Rudolph",
            "I'm a reindeer with my very own song.",
            "Rudolph first appeared in a little storybook in 1939, written by a man called Robert May.", "rudolf",
            "rudolph the red nosed reindeer"),
        Q("I'm big, white and furry, I live in the Arctic, and I love to swim. Who am I?", "A polar bear",
            "I'm a kind of bear.",
            "A polar bear's fur looks white, but the skin underneath is black, to soak up the sun's warmth.",
            "polar bear", "polar bears"),
        Q("I'm a little bird with a red front, and you'll see me on lots of Christmas cards. Who am I?", "A robin",
            "My name rhymes with bobbin.", "Robins keep singing all through the winter, even on the coldest days.",
            "robin", "robin redbreast", "robins"),
        Q("Long ago I was a kind bishop who gave secret presents to the poor, and Santa is named after me. Who am I?",
            "Saint Nicholas", "My special day is the sixth of December.",
            "Saint Nicholas lived about seventeen hundred years ago, in a town that is now in Turkey.",
            "nicholas", "st nicholas", "saint nick", "st nick", "mikolaj"),
    ];

    /// <summary>The carols most children know: the sound round's questions for everyone.</summary>
    public static readonly string[] Familiar =
    [
        "Jingle Bells", "We Wish You a Merry Christmas", "Deck the Halls", "O Christmas Tree", "Silent Night",
        "Joy to the World", "Away in a Manger", "Hark! The Herald Angels Sing", "O Come, All Ye Faithful",
        "Ding Dong Merrily on High", "Good King Wenceslas", "We Three Kings", "The Holly and the Ivy",
        "I Saw Three Ships", "Carol of the Bells", "Wśród nocnej ciszy", "Dzisiaj w Betlejem", "Lulajże, Jezuniu",
    ];

    /// <summary>A few true facts about the carols, for the built-in quiz.</summary>
    static readonly Dictionary<string, string> CarolFacts = new()
    {
        ["Silent Night"] = "Silent Night was first sung in Austria in 1818, to a guitar.",
        ["Jingle Bells"] = "Jingle Bells was one of the first songs ever played in space, on a harmonica, in 1965.",
        ["Good King Wenceslas"] = "Wenceslas was a real duke, who lived in Bohemia more than a thousand years ago.",
        ["Carol of the Bells"] = "Carol of the Bells comes from a Ukrainian folk song about a swallow.",
        ["Deck the Halls"] = "The tune of Deck the Halls comes from Wales.",
    };

    /// <summary>
    /// The built-in quiz: <paramref name="rounds"/> rounds of <paramref name="perRound"/> questions and a bonus, the
    /// sound rounds made from <paramref name="songs"/> (the station's carols, by title), freshest first.
    /// </summary>
    public static QuizSet Make(int rounds, int perRound, IReadOnlyList<string> songs)
    {
        var list = new List<QuizRound>();
        var usedSongs = new HashSet<string>();
        for (var r = 0; r < rounds; r++)
        {
            var kind = QuizKinds.For(r);
            var questions = kind switch
            {
                QuizKinds.Sound => SongQuestions(songs, perRound, usedSongs),
                QuizKinds.Who => Pick(Who, perRound),
                _ => Pick(Christmas, perRound),
            };
            list.Add(new QuizRound(kind, QuizKinds.Title(kind, r), Intro(kind), questions));
        }
        return new QuizSet(Guid.NewGuid(), DateTimeOffset.Now, "built-in", list);
    }

    public static string Intro(string kind) => kind switch
    {
        QuizKinds.Sound => "The music box plays a little of a carol, and you tell me which one it is.",
        QuizKinds.Who => "I'll describe someone, or something, and you tell me who I am.",
        _ => "Questions about Christmas, snow and the frozen north.",
    };

    /// <summary>The first <paramref name="perRound"/> as the questions for everyone, the last as the bonus.</summary>
    static List<QuizQuestion> Pick(QuizQuestion[] all, int perRound)
    {
        var main = all[..^1].Take(perRound).ToList();
        while (main.Count < perRound) main.Add(all[main.Count % (all.Length - 1)]);
        return [.. main, all[^1] with { Bonus = true }];
    }

    static List<QuizQuestion> SongQuestions(IReadOnlyList<string> songs, int perRound, HashSet<string> used)
    {
        var fresh = songs.Where(s => !used.Contains(s)).ToList();
        if (fresh.Count == 0) fresh = [.. songs];
        var familiar = fresh.Where(s => Familiar.Contains(s)).ToList();
        var others = fresh.Where(s => !Familiar.Contains(s)).ToList();
        var main = familiar.Concat(others).Take(perRound).ToList();
        var bonus = others.Concat(familiar).FirstOrDefault(s => !main.Contains(s));
        var list = main.Select(s => SongQuestion(s, false)).ToList();
        if (bonus is not null) list.Add(SongQuestion(bonus, true));
        foreach (var s in list) used.Add(s.Song!);
        return list;
    }

    /// <summary>A sound round's question about <paramref name="title"/>, with a hint from its first word.</summary>
    public static QuizQuestion SongQuestion(string title, bool bonus, string? hint = null, string? fact = null) =>
        new(QuizKinds.SongQuestion, title, QuizText.OtherNames(title), hint ?? QuizText.FirstWordHint(title),
            fact ?? CarolFacts.GetValueOrDefault(title, ""), title, bonus);
}

/// <summary>Small text helpers: matching what the ears heard against an answer.</summary>
public static partial class QuizText
{
    /// <summary>Lower case, no accents or punctuation, and no "a", "an" or "the": "Hark! The Herald" → "hark herald".</summary>
    public static string Plain(string text)
    {
        var folded = new string(text.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .ToArray()).Replace('ł', 'l').Replace('Ł', 'L');
        var words = NotWord().Replace(folded.ToLowerInvariant(), " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("a" or "an" or "the"));
        return string.Join(' ', words);
    }

    /// <summary>
    /// The answer, or one of its other names, is in what was heard, as whole words: "is it a robin" → "A robin". Any
    /// number of words around it.
    /// </summary>
    public static bool Heard(string heard, QuizQuestion q)
    {
        var said = $" {Plain(heard)} ";
        return new[] { q.Answer }.Concat(q.Also).Select(Plain).Where(a => a.Length > 0)
            .Any(a => said.Contains($" {a} ", StringComparison.Ordinal));
    }

    /// <summary>Other names for a carol: its title without "O" or the punctuation, and its best-known words.</summary>
    public static List<string> OtherNames(string title)
    {
        var names = new List<string> { title };
        var plain = Plain(title);
        if (plain.StartsWith("o ", StringComparison.Ordinal)) names.Add(plain[2..]);
        var known = Plain(title) switch
        {
            "we wish you merry christmas" => "merry christmas",
            "hark herald angels sing" => "herald angels",
            "o come all ye faithful" => "come all ye faithful",
            "ding dong merrily on high" => "ding dong",
            "god rest ye merry gentlemen" => "god rest ye",
            "angels we have heard on high" => "angels we have heard",
            "holly and ivy" => "holly ivy",
            "coventry carol" => "lully lulla",
            "once in royal davids city" => "royal davids city",
            _ => null,
        };
        if (known is not null) names.Add(known);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).Where(n => n != title).ToList();
    }

    /// <summary>"Its name starts with the word Silent."</summary>
    public static string FirstWordHint(string title)
    {
        var first = title.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim(',', '!', '.') ?? title;
        return $"Its name starts with the word \"{first}\".";
    }

    /// <summary>
    /// The question without a label of its own in front, such as "Bonus question!" or "Bonus riddle:": Santa announces the
    /// bonus himself, so he'd say it twice. The text as it was if nothing else would be left.
    /// </summary>
    public static string WithoutLabel(string text)
    {
        var rest = Label().Replace(text, "", 1).Trim();
        return rest.Length == 0 ? text.Trim() : char.ToUpperInvariant(rest[0]) + rest[1..];
    }

    [GeneratedRegex(@"^\s*(and\s+now\s+)?((the|a|your|our)\s+)?(super\s+|extra\s+|tricky\s+)?bonus(\s+(question|riddle|round|time|one))?\s*(time)?\s*[!:.,–—-]+\s*",
        RegexOptions.IgnoreCase)]
    private static partial Regex Label();

    /// <summary>"say it again", "repeat", "pardon": they want the question once more.</summary>
    [GeneratedRegex(@"\b(again|repeat|pardon|didn'?t hear|one more time)\b", RegexOptions.IgnoreCase)]
    public static partial Regex Again();

    /// <summary>"a hint please", "clue".</summary>
    [GeneratedRegex(@"\b(hint|clue|help us)\b", RegexOptions.IgnoreCase)]
    public static partial Regex Hint();

    /// <summary>"skip", "pass", "we don't know", "give up", "tell us".</summary>
    [GeneratedRegex(@"\b(skip|pass|next question|don'?t know|no idea|give up|tell us)\b", RegexOptions.IgnoreCase)]
    public static partial Regex GiveUp();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotWord();
}
