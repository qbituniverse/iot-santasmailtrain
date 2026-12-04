using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Santa's fixed lines: the ones he says the same way every time, recorded once and kept as WAV files in the lines folder
/// of the data directory (<c>Voice:Lines</c>), so they can be in a voice the Pi can't make itself. Where a recording is
/// there, it plays; where it isn't, HQ carries on as it would without it.
/// <list type="bullet">
/// <item><c>greeting*.wav</c>: at the mailbox as the train takes a letter, one a day in turn, for everyone alike.</item>
/// <item><c>arrival.wav</c>, <c>arrival-rudolph.wav</c>: at the North Pole just before Santa's reply, as the train or
/// Rudolph brings the letter.</item>
/// <item><c>home.wav</c>: when a letter's train is back at the mailbox and its stopping sound is over.</item>
/// <item><c>speaker-test.wav</c>: the dashboard's speaker test, when no words are typed for it.</item>
/// <item><c>&lt;id&gt;.wav</c>, listed in <c>lines.json</c>: every other line Santa says word for word the same each time
/// (<see cref="FixedLines"/>), wherever he says it. <c>lines.json</c> maps each id to the exact words its recording was
/// made from; a recording plays only while those words are still the line's words in <see cref="FixedLines"/>.</item>
/// </list>
/// Recordings are never deleted after playing.
/// </summary>
public sealed class SantaLines
{
    /// <summary>The index of the fixed lines' recordings, in the lines folder: <c>{ "id": "the words it was recorded from" }</c>.</summary>
    public const string IndexFile = "lines.json";

    readonly HqOptions _o;
    readonly StationSpeaker _speaker;
    readonly WishStore _store;
    readonly ChildTags _tags;
    readonly ILogger<SantaLines> _log;
    readonly Lock _lock = new();
    readonly HashSet<string> _told = []; // ids whose missing or reworded recording is logged already this run
    (DateTime Written, Dictionary<string, string> Words) _index = (DateTime.MinValue, []);

    public SantaLines(IOptions<HqOptions> options, StationSpeaker speaker, MailTrainClient train, WishStore store,
        ChildTags tags, ILogger<SantaLines> log)
    {
        (_o, _speaker, _store, _tags, _log) = (options.Value, speaker, store, tags, log);
        train.RunProgress += p =>
        {
            if (p.Stage == MailStage.Home) _ = HomeAsync(p.WishId);
        };
        TellHowMany();
    }

    string? Folder => string.IsNullOrWhiteSpace(_o.Voice.Lines)
        ? null
        : Path.Combine(Path.GetFullPath(_o.DataDirectory), _o.Voice.Lines);

    /// <summary>The recording of the line called <paramref name="name"/> (without .wav), or null when there isn't one.</summary>
    public string? Find(string name) =>
        Folder is { } folder && Path.Combine(folder, name + ".wav") is var path && File.Exists(path) ? path : null;

    /// <summary>
    /// The recording of Santa's line <paramref name="text"/>, when it's one of his <see cref="FixedLines"/>, its recording
    /// is there, and it was made from these exact words; otherwise null, and Piper says it. Anything else (a template, a
    /// name, Claude's words) is never a recording. A fixed line with no matching recording is logged once a run, by its
    /// id; with no recordings at all, nothing is.
    /// </summary>
    public string? Recorded(string? text)
    {
        if (FixedLines.Of(text) is not { } line) return null;
        var (why, path) = Check(line, Index());
        if (path is not null)
        {
            _log.LogDebug("Santa's line {Id} plays from its recording", line.Id);
            return path;
        }
        if (why is not null && Tell(line.Id))
            _log.LogWarning("Santa's line {Id} {Why}, so Piper says it", line.Id, why);
        return null;
    }

    /// <summary>Whether <paramref name="path"/> is one of the recordings in the lines folder.</summary>
    public bool IsRecording(string? path) =>
        path is not null && Folder is { } folder && Path.IsPathRooted(path) && File.Exists(path)
        && string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(folder), StringComparison.Ordinal);

    /// <summary>
    /// Why <paramref name="line"/> has no recording to play (null when there are no recordings at all), or its path.
    /// </summary>
    (string? Why, string? Path) Check(FixedLine line, Dictionary<string, string> index)
    {
        if (index.Count == 0 || Folder is not { } folder) return (null, null);
        if (!index.TryGetValue(line.Id, out var words)) return ("has no recording", null);
        if (!string.Equals(words.Trim(), line.Text, StringComparison.Ordinal))
            return ("was recorded with other words than it has now", null);
        var path = Path.Combine(folder, line.Id + ".wav");
        return File.Exists(path) ? (null, path) : ($"has no {line.Id}.wav", null);
    }

    bool Tell(string id)
    {
        lock (_lock) return _told.Add(id);
    }

    /// <summary>The words each recording was made from, read again whenever the index changes. Empty when there's none.</summary>
    Dictionary<string, string> Index()
    {
        if (Folder is not { } folder) return [];
        var file = Path.Combine(folder, IndexFile);
        var written = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        lock (_lock)
        {
            if (written == _index.Written) return _index.Words;
            Dictionary<string, string> words = [];
            if (written != DateTime.MinValue)
            {
                try
                {
                    words = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [];
                }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
                {
                    _log.LogWarning("Couldn't read Santa's recorded lines from {File}: {Message}", file, ex.Message);
                }
            }
            _index = (written, words);
            return words;
        }
    }

    /// <summary>At start-up: how many of Santa's fixed lines will play from their recordings.</summary>
    void TellHowMany()
    {
        var index = Index();
        if (index.Count == 0)
        {
            _log.LogInformation("Santa's fixed lines: none recorded, so Piper says all {Count}", FixedLines.All.Count);
            return;
        }
        var not = FixedLines.All.Select(l => (l.Id, Check(l, index).Why)).Where(c => c.Why is not null).ToList();
        foreach (var (id, _) in not) Tell(id); // named here, so not again when it's first said
        if (not.Count == 0)
            _log.LogInformation("Santa's fixed lines: all {Count} recorded and matching their words", FixedLines.All.Count);
        else
            _log.LogWarning("Santa's fixed lines: {Recorded} of {Count} recorded and matching their words; Piper says {Rest}",
                FixedLines.All.Count - not.Count, FixedLines.All.Count, string.Join(", ", not.Select(c => c.Id)));
    }

    /// <summary>The greeting for <paramref name="day"/>: the greeting*.wav recordings take turns, one a day.</summary>
    public string? Greeting(DateOnly day)
    {
        if (Folder is not { } folder || !Directory.Exists(folder)) return null;
        var all = Directory.GetFiles(folder, "greeting*.wav").Order(StringComparer.Ordinal).ToArray();
        return all.Length == 0 ? null : all[day.DayNumber % all.Length];
    }

    /// <summary>A letter's train is home: Santa's thank-you, once the train's stopping sound has finished. Never throws.</summary>
    async Task HomeAsync(Guid wishId)
    {
        try
        {
            if (!_o.Voice.PlayOnStation || Find("home") is not { } home) return;
            // Only after a letter: a test run or Reset train brings none home.
            if (_store.Read(wishId, w => w.ChildId) is not { } childId) return;
            // The train's sounds hold the speakers until the stopping sound is over; Santa speaks after it.
            if (!await _speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(20))) return;
            try
            {
                await _speaker.PlayAsync([home], $"Santa's goodbye after {_tags.Of(childId)}'s letter", CancellationToken.None);
            }
            finally
            {
                _speaker.OneAtATime.Release();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Santa's goodbye at the mailbox didn't play: {Message}", ex.Message);
        }
    }
}
