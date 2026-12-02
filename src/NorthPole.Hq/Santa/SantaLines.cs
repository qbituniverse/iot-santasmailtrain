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
/// </list>
/// </summary>
public sealed class SantaLines
{
    readonly HqOptions _o;
    readonly StationSpeaker _speaker;
    readonly WishStore _store;
    readonly ChildTags _tags;
    readonly ILogger<SantaLines> _log;

    public SantaLines(IOptions<HqOptions> options, StationSpeaker speaker, MailTrainClient train, WishStore store,
        ChildTags tags, ILogger<SantaLines> log)
    {
        (_o, _speaker, _store, _tags, _log) = (options.Value, speaker, store, tags, log);
        train.RunProgress += p =>
        {
            if (p.Stage == MailStage.Home) _ = HomeAsync(p.WishId);
        };
    }

    string? Folder => string.IsNullOrWhiteSpace(_o.Voice.Lines)
        ? null
        : Path.Combine(Path.GetFullPath(_o.DataDirectory), _o.Voice.Lines);

    /// <summary>The recording of the line called <paramref name="name"/> (without .wav), or null when there isn't one.</summary>
    public string? Find(string name) =>
        Folder is { } folder && Path.Combine(folder, name + ".wav") is var path && File.Exists(path) ? path : null;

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
