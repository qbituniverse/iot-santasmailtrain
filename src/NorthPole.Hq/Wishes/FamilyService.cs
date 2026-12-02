using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;

namespace NorthPole.Hq.Wishes;

/// <summary>
/// Each child gets a short secret code that goes into their QR card (and LEGO mosaic), e.g. http://np.local/W/K7Q2,
/// and so does the train driver's card, e.g. http://np.local/D/M4XP. Codes live in data/family.json so printed cards
/// keep working across restarts, and a lost card's code can be swapped for a new one.
/// </summary>
public sealed class FamilyService
{
    // No 0/O or 1/I: easier to read off a card if someone has to type it.
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    const int CodeLength = 4;

    readonly HqOptions _o;
    readonly string _file;
    readonly Lock _lock = new();
    readonly FamilyState _state;

    public FamilyService(IOptions<HqOptions> options, ILogger<FamilyService> log)
    {
        _o = options.Value;
        var dir = Path.GetFullPath(_o.DataDirectory);
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "family.json");
        _state = File.Exists(_file) ? Load(_file) : new();

        // Only write when something changed: HQ starts after every power cut, and an untouched file can't be damaged.
        var changed = !File.Exists(_file);
        foreach (var child in _o.Family.Where(c => !_state.Codes.ContainsKey(c.Id)))
        {
            _state.Codes[child.Id] = NewCode();
            // The code is the key to the child's page: it shows on the dashboard's cards, never in the log.
            log.LogInformation("New card code for {Child}", child.Tag);
            changed = true;
        }
        if (_state.DriverCode is null)
        {
            _state.DriverCode = NewCode();
            log.LogInformation("New card code for the train driver's card");
            changed = true;
        }
        if (changed) Save();
    }

    /// <summary>A damaged file stops HQ rather than quietly starting afresh, which would give every card a new code.</summary>
    static FamilyState Load(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<FamilyState>(File.ReadAllText(file), NorthPoleJson.Options) ?? new();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"{file} is damaged, so the children's card codes can't be read. Restore it from a backup; deleting it " +
                "would give every child a new code, and the printed cards and LEGO mosaics would stop working.", ex);
        }
    }

    public IReadOnlyList<ChildOptions> Children => _o.Family;

    public ChildOptions? FindByCode(string code)
    {
        lock (_lock)
        {
            var id = _state.Codes.FirstOrDefault(kv => string.Equals(kv.Value, code, StringComparison.OrdinalIgnoreCase)).Key;
            return id is null ? null : _o.Family.FirstOrDefault(c => c.Id == id);
        }
    }

    public ChildOptions? FindById(string id) => _o.Family.FirstOrDefault(c => c.Id == id);

    /// <summary>The train driver's card's code: the same for everyone who drives, until a new one is made.</summary>
    public string DriverCode
    {
        get { lock (_lock) return _state.DriverCode!; }
    }

    public bool IsDriverCode(string code)
    {
        lock (_lock) return string.Equals(_state.DriverCode, code, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The driver's card is lost, or has been round too many friends: a new code, and the old card stops working.</summary>
    public string RegenerateDriverCode()
    {
        lock (_lock)
        {
            _state.DriverCode = NewCode();
            Save();
            return _state.DriverCode;
        }
    }

    public string CodeFor(string childId)
    {
        lock (_lock) return _state.Codes[childId];
    }

    /// <summary>Lost card? Make a new code (and rebuild the LEGO mosaic, sorry).</summary>
    public string RegenerateCode(string childId)
    {
        lock (_lock)
        {
            _state.Codes[childId] = NewCode();
            Save();
            return _state.Codes[childId];
        }
    }

    public int ExtraWishesToday(string childId, DateOnly today)
    {
        lock (_lock)
        {
            return _state.ExtraWishes.TryGetValue(childId, out var grant) && grant.Day == today ? grant.Count : 0;
        }
    }

    public void GrantExtraWish(string childId, DateOnly today)
    {
        lock (_lock)
        {
            var count = _state.ExtraWishes.TryGetValue(childId, out var grant) && grant.Day == today ? grant.Count + 1 : 1;
            _state.ExtraWishes[childId] = new ExtraWishGrant(today, count);
            Save();
        }
    }

    string NewCode()
    {
        string code;
        do
        {
            code = string.Create(CodeLength, 0, (span, _) =>
            {
                for (var i = 0; i < span.Length; i++) span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            });
        } while (_state.Codes.ContainsValue(code) || code == _state.DriverCode);
        return code;
    }

    /// <summary>Write a new file, then swap it in, so a power cut leaves either the old file or the new one, never half of one.</summary>
    void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state, NorthPoleJson.Options));
        File.Move(tmp, _file, overwrite: true);
    }

    sealed class FamilyState
    {
        public Dictionary<string, string> Codes { get; set; } = [];
        public Dictionary<string, ExtraWishGrant> ExtraWishes { get; set; } = [];
        public string? DriverCode { get; set; }
    }

    sealed record ExtraWishGrant(DateOnly Day, int Count);
}
