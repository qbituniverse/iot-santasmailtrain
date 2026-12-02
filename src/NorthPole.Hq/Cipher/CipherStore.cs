using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;

namespace NorthPole.Hq.Cipher;

/// <summary>
/// The Elf Cipher in one JSON file, data/cipher.json: the password and every card with how its day went. Like the
/// wishes, small enough that a file beats a database, and it goes into the nightly backups with the rest of data/.
/// All access goes through a lock.
/// </summary>
public sealed class CipherStore
{
    // A different kind of puzzle each day, round and round: the cards start with these, and the grown-ups can change any.
    static readonly CipherKind[] Mix =
        [CipherKind.Riddle, CipherKind.Caesar, CipherKind.Morse, CipherKind.Pigpen, CipherKind.Numbers, CipherKind.Anagram, CipherKind.Logic];

    readonly string _file;
    readonly Lock _lock = new();
    readonly CipherState _state;

    public CipherStore(IOptions<HqOptions> options, ILogger<CipherStore> log)
    {
        var dir = Path.GetFullPath(options.Value.DataDirectory);
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "cipher.json");
        try
        {
            _state = File.Exists(_file)
                ? JsonSerializer.Deserialize<CipherState>(File.ReadAllText(_file), NorthPoleJson.Options) ?? new()
                : new();
        }
        catch (JsonException ex)
        {
            // Keep the broken file for a grown-up to look at, rather than writing over it.
            var aside = _file + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(_file, aside);
            log.LogError("Couldn't read {File} ({Message}); it's kept as {Aside}, and the cipher starts afresh", _file, ex.Message, aside);
            _state = new();
        }

        // One card a day: new days get an empty card of the next kind in the mix; extra cards stay, unused, in case the
        // number of days goes back up.
        var days = Math.Clamp(options.Value.Cipher.Days, 1, 31);
        for (var day = 1; day <= days; day++)
            if (_state.Cards.All(c => c.Day != day))
                _state.Cards.Add(new CipherCard { Day = day, Kind = Mix[(day - 1) % Mix.Length] });
        _state.Cards.Sort((a, b) => a.Day.CompareTo(b.Day));
        Days = days;
    }

    /// <summary>How many daily cards there are this season.</summary>
    public int Days { get; }

    public T Read<T>(Func<CipherState, T> read)
    {
        lock (_lock) return read(_state);
    }

    /// <summary>Changes the cipher and saves it; whatever <paramref name="change"/> returns comes back.</summary>
    public T Update<T>(Func<CipherState, T> change)
    {
        lock (_lock)
        {
            var result = change(_state);
            Save();
            return result;
        }
    }

    public void Update(Action<CipherState> change) => Update(s => { change(s); return true; });

    /// <summary>The card for <paramref name="day"/> within this season's days, or null.</summary>
    public static CipherCard? Card(CipherState state, int day, int days) =>
        day >= 1 && day <= days ? state.Cards.Find(c => c.Day == day) : null;

    void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state, NorthPoleJson.Options));
        File.Move(tmp, _file, overwrite: true);
    }
}
