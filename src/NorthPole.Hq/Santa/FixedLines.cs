namespace NorthPole.Hq.Santa;

/// <summary>One of Santa's fixed lines: an id for its recording, and its exact words.</summary>
public sealed record FixedLine(string Id, string Text);

/// <summary>
/// The lines Santa says word for word the same every time, kept here and nowhere else, so the code that speaks them and
/// the list of recordings can't drift apart. Each can be recorded once in Santa's own voice (<see cref="SantaLines"/>):
/// where its recording is there and was made from these exact words, it plays; otherwise Piper says it, as before.
/// <para>A line that holds a name, a number from a long list, a hint, an answer or Claude's words isn't here: it stays one
/// Piper sentence, so no sentence ever changes voice halfway. Rewording a line here means recording it again: until
/// then Piper says it, and HQ logs its id once.</para>
/// <para>The mailbox greetings, the arrival lines, the goodbye when the train is home and the speaker test are recorded
/// too, but go by their file names (<see cref="SantaLines.Find"/>).</para>
/// </summary>
public static class FixedLines
{
    // ---- Letters ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// What Santa says at the station when the child chose not to have the reply read out loud: kind, and about no letter
    /// in particular. The reply itself is on the child's phone.
    /// </summary>
    public static readonly FixedLine[] Quiet =
    [
        new("quiet-1", "Ho ho ho! I've read every word of your letter, and it made me smile. My answer is waiting for you on your screen."),
        new("quiet-2", "What a lovely letter! Thank you for writing to me. I've sent my answer back to your screen, just for you."),
        new("quiet-3", "Ho ho ho! Your letter is safe with me at the North Pole. Have a look at your screen: my answer is there."),
        new("quiet-4", "Thank you for your letter! The elves and I loved reading it. My reply is on your screen, ready for you."),
    ];

    // ---- Ask Santa -------------------------------------------------------------------------------------------------

    /// <summary>Santa's goodbye when someone says goodbye.</summary>
    public static readonly FixedLine[] Goodbyes =
    [
        new("chat-goodbye-1", "Ho ho ho! Goodbye for now, and Merry Christmas!"),
        new("chat-goodbye-2", "Bye bye! The reindeer send their love. Ho ho ho!"),
        new("chat-goodbye-3", "Goodbye! It was lovely to talk. The elves and I will be right here."),
    ];

    /// <summary>The day's questions are used up.</summary>
    public static readonly FixedLine TooMany = new("chat-too-many",
        "Ho ho ho! The elves need me in the workshop now. Let's talk again tomorrow!");

    /// <summary>Santa has no Claude to chat with.</summary>
    public static readonly FixedLine NoClaude = new("chat-no-claude",
        "Ho ho ho! I'd love to chat, but my magic radio needs the elves to look at it. Ask a grown-up to check!");

    /// <summary>Claude couldn't answer.</summary>
    public static readonly FixedLine Crackling = new("chat-crackling",
        "Oh dear, my magic radio is crackling. Let's try again in a little while!");

    /// <summary>Claude declined to answer: never the case for a Christmas chat, but it must still sound like Santa.</summary>
    public static readonly FixedLine Steer = new("chat-steer",
        "Ho ho ho! Let's talk about something Christmassy instead. What would you like to know about the North Pole?");

    // ---- The quiz --------------------------------------------------------------------------------------------------

    public static readonly FixedLine QuizWelcome = new("quiz-welcome",
        "Ho ho ho! Welcome to Santa's quiz! You all play together, as one team. I'll ask a question, then the music box " +
        "plays while you talk it over. When the music stops, wait for the bells, and say your answer out loud. Every right " +
        "answer wins a snowflake, and each round ends with a bonus question for two. Let's begin!");

    /// <summary>When the thinking music stops, one of these asks for the answer.</summary>
    public static readonly FixedLine[] TimesUp =
    [
        new("quiz-times-up-1", "Time's up! What's your answer?"),
        new("quiz-times-up-2", "The music's stopped! What's your answer?"),
        new("quiz-times-up-3", "What do you think, team? What's your answer?"),
    ];

    /// <summary>Asking for the second go.</summary>
    public static readonly FixedLine AnotherGo = new("quiz-another-go", "Have another go! What's your answer?");

    /// <summary>They asked to hear the question again.</summary>
    public static readonly FixedLine Again = new("quiz-again", "Of course! Here it is again.");

    /// <summary>How the bonus question is introduced, before its words or the music box.</summary>
    public const string BonusLead = "And now the bonus question, for two snowflakes!";

    /// <summary>How question <paramref name="number"/> is introduced: "Question one."</summary>
    public static string QuestionLead(int number) => $"Question {Words(number)}.";

    /// <summary>A sound-round question: its lead, then the music box plays the carol.</summary>
    public static string MusicBox(string lead) => $"{lead} Listen to the music box.";

    /// <summary>Asked after the music box, in place of a question's words.</summary>
    public static readonly FixedLine WhichCarol = new("quiz-which-carol", "Which carol was the music box playing?");

    /// <summary>The train brings round <paramref name="round"/> (2 and up).</summary>
    public static string NextRound(int round) => $"Here comes round {Words(round)}, on the mail train! All aboard!";

    public static readonly FixedLine VictoryLap = new("quiz-victory-lap", "Time for a victory lap on the mail train!");

    /// <summary>An elf said the last answer was right after all.</summary>
    public static string RightAfterAll(bool bonus) =>
        $"Wait a moment! The elves say your answer was right after all! " +
        $"{(bonus ? "That's two more snowflakes" : "That's one more snowflake")}. Ho ho ho!";

    /// <summary>Nobody has answered for a while.</summary>
    public static readonly FixedLine AnybodyThere = new("quiz-anybody-there",
        "Hello? Is anybody there? Let's stop the quiz here. Come back and play again soon! Ho ho ho!");

    public static readonly FixedLine CarolToEnd = new("quiz-carol-to-end",
        "Merry Christmas, quiz team! Here's a carol to end with. Ho ho ho!");

    /// <summary>An elf ended the quiz from the dashboard.</summary>
    public static readonly FixedLine Stopped = new("quiz-stopped",
        "Let's stop the quiz there. Thank you for playing, team! Ho ho ho!");

    // ---- Idle surprises --------------------------------------------------------------------------------------------

    public static readonly FixedLine Rudolph = new("surprise-rudolph", "Did you hear that? Rudolph is out for a practice flight!");
    public static readonly FixedLine Workshop = new("surprise-workshop", "Listen! The elves are hard at work in the workshop.");
    public static readonly FixedLine Wave = new("surprise-wave", "Ho ho ho! The mailbox is waving hello!");

    public static readonly FixedLine WishNudge = new("surprise-wish",
        "Ho ho ho! Has everyone sent me today's wish? Scan your card at the mailbox, and the mail train will bring your letter to me!");

    public static readonly FixedLine Spin = new("surprise-spin", "All aboard! The mail train is off for a little spin.");

    /// <summary>The countdown on the big day itself.</summary>
    public static readonly FixedLine BigDay = new("surprise-big-day",
        "Ho ho ho! Merry Christmas, everyone! I hope you're having a wonderful day.");

    /// <summary>The countdown the day before the big day, named as <see cref="NorthPole.Contracts.BigDay.Name"/> does.</summary>
    public static string OneMoreSleep(string day) =>
        $"Ho ho ho! Only one more sleep until {day}! The reindeer are getting ready for the big night.";

    public static readonly FixedLine CipherWaiting = new("surprise-cipher-waiting",
        "Ho ho ho! An Elf Cipher card is waiting for you at the North Pole. Ask the mail train to fetch it!");

    public static readonly FixedLine CipherSolving = new("surprise-cipher-solving",
        "Has anyone cracked today's Elf Cipher card yet? The elves can't wait to hear the answer!");

    // ---- The list --------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every fixed line there is a recording for, in order. The ones the code builds (a question's number, a round, the
    /// eve's countdown) are listed for the values the quiz and the countdown use with their usual settings: four
    /// questions and a bonus a round, three rounds, presents on Christmas Eve. Any other value is spoken by Piper.
    /// </summary>
    public static readonly IReadOnlyList<FixedLine> All =
    [
        .. Quiet,
        .. Goodbyes, TooMany, NoClaude, Crackling, Steer,
        QuizWelcome, .. TimesUp, AnotherGo, Again,
        .. Enumerable.Range(1, 4).Select(n => new FixedLine($"quiz-music-box-{n}", MusicBox(QuestionLead(n)))),
        new("quiz-music-box-bonus", MusicBox(BonusLead)),
        WhichCarol,
        new("quiz-round-2", NextRound(2)), new("quiz-round-3", NextRound(3)),
        VictoryLap,
        new("quiz-right-after-all-1", RightAfterAll(bonus: false)), new("quiz-right-after-all-2", RightAfterAll(bonus: true)),
        AnybodyThere, CarolToEnd, Stopped,
        Rudolph, Workshop, Wave, WishNudge, Spin, BigDay,
        new("surprise-one-more-sleep", OneMoreSleep(NorthPole.Contracts.BigDay.Name(NorthPole.Contracts.PresentsOn.ChristmasEve))),
        CipherWaiting, CipherSolving,
    ];

    static readonly Dictionary<string, FixedLine> ByText = All.ToDictionary(l => l.Text, StringComparer.Ordinal);

    /// <summary>The fixed line with exactly these words, or null when they aren't one.</summary>
    public static FixedLine? Of(string? text) =>
        text is not null && ByText.TryGetValue(text.Trim(), out var line) ? line : null;

    /// <summary>"one" to "nine", then digits.</summary>
    public static string Words(int n) => n switch
    {
        1 => "one", 2 => "two", 3 => "three", 4 => "four", 5 => "five", 6 => "six", 7 => "seven", 8 => "eight",
        9 => "nine", _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
