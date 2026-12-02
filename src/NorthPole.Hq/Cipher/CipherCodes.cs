using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NorthPole.Hq.Cipher;

/// <summary>
/// The codes on the cards, worked out here rather than by Claude, so they are always right, and the children's page gets
/// only the coded message, never the plain one. Plus how a typed answer is compared with the card's.
/// </summary>
public static class CipherCodes
{
    static readonly string[] MorseLetters =
    [
        ".-", "-...", "-.-.", "-..", ".", "..-.", "--.", "....", "..", ".---", "-.-", ".-..", "--",
        "-.", "---", ".--.", "--.-", ".-.", "...", "-", "..-", "...-", ".--", "-..-", "-.--", "--..",
    ];

    static readonly string[] MorseDigits = ["-----", ".----", "..---", "...--", "....-", ".....", "-....", "--...", "---..", "----."];

    static readonly HashSet<string> Articles = ["THE", "A", "AN"];

    static readonly string[] Units =
    [
        "ZERO", "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN", "ELEVEN", "TWELVE",
        "THIRTEEN", "FOURTEEN", "FIFTEEN", "SIXTEEN", "SEVENTEEN", "EIGHTEEN", "NINETEEN",
    ];

    static readonly string[] Tens = ["", "", "TWENTY", "THIRTY", "FORTY", "FIFTY", "SIXTY", "SEVENTY", "EIGHTY", "NINETY"];

    /// <summary>
    /// An answer as it's compared: capitals and digits only, accents off, no "the", "a" or "an" in front, and numbers
    /// in words as digits, so "nine" and "twenty-four" match 9 and 24.
    /// </summary>
    public static string Normalise(string? answer)
    {
        var words = Words(answer);
        if (words.Count > 1 && Articles.Contains(words[0])) words.RemoveAt(0);
        var joined = new StringBuilder();
        for (var i = 0; i < words.Count; i++)
        {
            var unit = Array.IndexOf(Units, words[i]);
            var tens = Array.IndexOf(Tens, words[i]);
            if (tens >= 2)
            {
                // "twenty-four" is two words here: the tens, then a unit if one follows.
                var then = i + 1 < words.Count ? Array.IndexOf(Units, words[i + 1]) : -1;
                if (then is >= 1 and <= 9) i++;
                else then = 0;
                joined.Append(tens * 10 + then);
            }
            else joined.Append(unit >= 0 ? unit.ToString(CultureInfo.InvariantCulture) : words[i]);
        }
        return joined.ToString();
    }

    /// <summary>Just the letters A to Z, in capitals.</summary>
    public static string Letters(string? text) => string.Concat(Plain(text).Where(c => c is >= 'A' and <= 'Z'));

    /// <summary>
    /// A message ready to encode: capitals, accents off, single spaces between words, and only the characters a code can
    /// carry (letters, digits for Morse, and simple punctuation for a Caesar code, which leaves it as it is).
    /// </summary>
    public static string Message(string? text, CipherKind kind)
    {
        var keep = new StringBuilder();
        foreach (var c in Plain(text))
        {
            var ok = c is >= 'A' and <= 'Z' || c == ' '
                     || (kind == CipherKind.Morse && c is >= '0' and <= '9')
                     || (kind == CipherKind.Caesar && c is '.' or ',' or '!' or '?' or '\'' or '-');
            keep.Append(ok ? c : ' ');
        }
        return string.Join(' ', keep.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Each letter moved <paramref name="shift"/> places forward along the alphabet, Z round to A.</summary>
    public static string Caesar(string message, int shift)
    {
        var s = ((shift % 26) + 26) % 26;
        return string.Concat(Message(message, CipherKind.Caesar).Select(c => c is >= 'A' and <= 'Z' ? (char)('A' + (c - 'A' + s) % 26) : c));
    }

    /// <summary>Dots and dashes, a space between letters and " / " between words.</summary>
    public static string Morse(string message) =>
        string.Join(" / ", Message(message, CipherKind.Morse).Split(' ').Select(word =>
            string.Join(' ', word.Select(c => c is >= '0' and <= '9' ? MorseDigits[c - '0'] : MorseLetters[c - 'A']))));

    /// <summary>A = 1 to Z = 26, a dash between letters and " / " between words.</summary>
    public static string Numbers(string message) =>
        string.Join(" / ", Message(message, CipherKind.Numbers).Split(' ').Select(word =>
            string.Join('-', word.Select(c => (c - 'A' + 1).ToString(CultureInfo.InvariantCulture)))));

    /// <summary>
    /// The pigpen symbols, one token a letter, which the page draws: "g0" to "g8" for the nine cells of the grid (A to I),
    /// with a "d" for the dotted grid (J to R); "x0" to "x3" for the X's top, left, right and bottom (S to V), with a "d"
    /// for the dotted X (W to Z); "/" between words. The key on the page is drawn from the same tokens.
    /// </summary>
    public static IReadOnlyList<string> Pigpen(string message) =>
        Message(message, CipherKind.Pigpen).Select(c => c == ' ' ? "/" : PigpenToken(c - 'A')).ToList();

    public static string PigpenToken(int letter) => letter < 18
        ? $"g{letter % 9}{(letter >= 9 ? "d" : "")}"
        : $"x{(letter - 18) % 4}{(letter >= 22 ? "d" : "")}";

    /// <summary>The answer's letters in a jumbled order, the same every time for a given day, and never the answer itself.</summary>
    public static string Scramble(string answer, int seed)
    {
        var letters = Letters(answer).ToCharArray();
        if (letters.Length < 2) return new string(letters);
        var original = new string(letters);
        var random = new Random(seed);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            random.Shuffle(letters);
            if (new string(letters) != original) break;
        }
        return new string(letters);
    }

    /// <summary>How many letters to add, take away or change to turn one word into another.</summary>
    public static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }

    static List<string> Words(string? text) =>
        Regex.Split(Plain(text), "[^A-Z0-9]+").Where(w => w.Length > 0).ToList();

    /// <summary>Capitals with the accents taken off (Zoë → ZOE); a few letters with no accent to strip are spelled out.</summary>
    static string Plain(string? text)
    {
        var plain = new StringBuilder();
        foreach (var c in (text ?? "").ToUpperInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            plain.Append(c switch { 'Ł' => "L", 'Đ' => "D", 'Ø' => "O", 'ß' => "SS", 'Æ' => "AE", 'Œ' => "OE", '’' or '‘' => "'", _ => c.ToString() });
        }
        return plain.ToString();
    }
}
