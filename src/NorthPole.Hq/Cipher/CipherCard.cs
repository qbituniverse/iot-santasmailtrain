using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Cipher;

/// <summary>
/// The kinds of puzzle a card can be. For the codes (Caesar, Morse, Pigpen, Numbers) the card holds a plain message and
/// HQ encodes it, so the code is always right; for an anagram HQ scrambles the answer. The others are words only.
/// </summary>
public enum CipherKind { Riddle, Caesar, Morse, Pigpen, Numbers, Anagram, Logic, Custom }

/// <summary>
/// One day's Elf Cipher card: what the children see, and how it went. The children always solve together, so there's
/// one card a day for the whole family, and nothing records who solved it.
/// </summary>
public sealed class CipherCard
{
    /// <summary>1 for the first day, up to the number of days.</summary>
    public int Day { get; init; }

    public CipherKind Kind { get; set; } = CipherKind.Riddle;
    public string Title { get; set; } = "";

    /// <summary>A line or two from the elves that sets the scene.</summary>
    public string Story { get; set; } = "";

    /// <summary>The puzzle itself (a riddle, a logic puzzle, an anagram's clue), or what to do with the code.</summary>
    public string Puzzle { get; set; } = "";

    /// <summary>For the codes: the plain message that HQ encodes. The children decode it, then answer.</summary>
    public string Message { get; set; } = "";

    /// <summary>For a Caesar code: how many places each letter moved forward.</summary>
    public int Shift { get; set; } = 3;

    public string Answer { get; set; } = "";

    /// <summary>Other answers that count as right, such as another spelling.</summary>
    public List<string> Alternatives { get; set; } = [];

    /// <summary>A gentle hint first, then a stronger one.</summary>
    public List<string> Hints { get; set; } = [];

    /// <summary>The optional harder layer, solved together, with its own answer. No letter rides on it.</summary>
    public string Bonus { get; set; } = "";
    public string BonusAnswer { get; set; } = "";

    /// <summary>What Santa says when the card is cracked.</summary>
    public string SolvedLine { get; set; } = "";

    /// <summary>Who wrote it: the model's name, "elves" for a grown-up's own words, or null for not written yet.</summary>
    public string? Brain { get; set; }
    public TokenUsage? Usage { get; set; }
    public DateOnly? DraftedOn { get; set; }

    // ---- How the day went ----------------------------------------------------------------------------------------

    /// <summary>The grown-ups held this day back (a day away): the card waits at the North Pole until they let it go.</summary>
    public bool Held { get; set; }

    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>The train couldn't fetch it, so Rudolph flew it home.</summary>
    public bool ByReindeer { get; set; }

    public DateTimeOffset? SolvedAt { get; set; }

    /// <summary>Unsolved at bedtime, so the elves cracked it and gave its letter anyway.</summary>
    public DateTimeOffset? CrackedAt { get; set; }

    public int HintsShown { get; set; }

    /// <summary>Wrong answers so far, for the grown-ups only.</summary>
    public int Tries { get; set; }

    public DateTimeOffset? BonusSolvedAt { get; set; }

    /// <summary>Written and ready to send: it has an answer and something to solve.</summary>
    public bool Ready => CipherCodes.Normalise(Answer).Length > 0 && Kind switch
    {
        CipherKind.Caesar or CipherKind.Morse or CipherKind.Pigpen or CipherKind.Numbers => CipherCodes.Letters(Message).Length > 0,
        CipherKind.Anagram => CipherCodes.Letters(Answer).Length >= 3,
        _ => Puzzle.Trim().Length > 0,
    };

    public bool Delivered => DeliveredAt is not null;
    public bool Done => SolvedAt is not null || CrackedAt is not null;

    public void ClearProgress()
    {
        DeliveredAt = SolvedAt = CrackedAt = BonusSolvedAt = null;
        ByReindeer = false;
        HintsShown = Tries = 0;
    }
}

/// <summary>Everything in data/cipher.json: the password and the cards.</summary>
public sealed class CipherState
{
    /// <summary>The password for the Christmas Eve run, as the grown-ups typed it; its letters are handed out one a day.</summary>
    public string Password { get; set; } = "";

    public List<CipherCard> Cards { get; set; } = [];

    /// <summary>Every draft Claude wrote, redrafts too, for the workshop's Costs drawer.</summary>
    public List<CipherSpend> Spend { get; set; } = [];
}

public sealed record CipherSpend(DateOnly Day, TokenUsage Usage);
