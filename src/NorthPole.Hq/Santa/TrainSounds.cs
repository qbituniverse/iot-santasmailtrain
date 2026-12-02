using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Mail;

namespace NorthPole.Hq.Santa;

/// <summary>
/// The train's sounds at the station, following every run (a letter's, a test run or a dry run): train-start.wav as it
/// sets off, train-rolling.wav over and over while it's on its way, and train-stop.wav when it reaches the station, or
/// when a run ends early. Santa speaks after the train has pulled in, and a trip that sets off while he's speaking goes
/// quietly, so the two never talk over each other.
/// </summary>
public sealed class TrainSounds
{
    // A train that never reports in stops rolling after this long, whatever happened to it. The longest trip is Reset
    // train's slow search for the mailbox, which the signal box gives up after 5 minutes (Run:ResetTimeoutSeconds).
    static readonly TimeSpan LongestTrip = TimeSpan.FromMinutes(5);

    readonly StationSpeaker _speaker;
    readonly MailTrainClient _train;
    readonly HqOptions _o;
    readonly ILogger<TrainSounds> _log;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<string, double> _seconds = new();
    CancellationTokenSource? _trip; // the trip under way, called off when the train reaches a station
    Task _playing = Task.CompletedTask; // the trip before, whose stopping sound the next trip waits for

    public TrainSounds(MailTrainClient train, StationSpeaker speaker, IOptions<HqOptions> options, ILogger<TrainSounds> log)
    {
        (_speaker, _train, _o, _log) = (speaker, train, options.Value, log);
        train.RunProgress += OnRunProgress;
    }

    void OnRunProgress(MailProgress p)
    {
        switch (p.Stage)
        {
            // Every leg, also a pretend run's (the train stays put, but it sounds the same) and the fetch to the mailbox.
            case MailStage.Fetching or MailStage.Departed or MailStage.Returning:
                SetOff(p.WishId);
                break;
            // The fetch to the mailbox pulls in at Fetched, and the letter loads once its stopping sound is over.
            case MailStage.Fetched or MailStage.Arrived or MailStage.Home or MailStage.Failed or MailStage.Loading:
                lock (_lock) _trip?.Cancel(); // pulls in: the rolling stops and the stopping sound plays
                break;
        }
    }

    /// <summary>
    /// The train is about to set off, and waits for the go-ahead: the train's sound starts (once the speakers are free),
    /// and the wheels turn a moment into it (TrainLeadInSeconds). With no sound to play, the go-ahead goes at once.
    /// </summary>
    void SetOff(Guid wishId)
    {
        if (!_o.Voice.PlayOnStation || string.IsNullOrWhiteSpace(_o.Voice.TrainSounds))
        {
            GoAhead(wishId, TimeSpan.Zero);
            return;
        }
        lock (_lock)
        {
            if (_trip is { IsCancellationRequested: false })
            {
                GoAhead(wishId, TimeSpan.Zero); // already rolling (it shouldn't be): don't keep the train waiting
                return;
            }
            var trip = new CancellationTokenSource(LongestTrip);
            _trip = trip;
            _playing = PlayTripAsync(_playing, trip, wishId);
        }
    }

    /// <summary>Tells the train its wheels may turn, after <paramref name="after"/>. Never throws.</summary>
    void GoAhead(Guid wishId, TimeSpan after) => _ = Task.Run(async () =>
    {
        try
        {
            if (after > TimeSpan.Zero) await Task.Delay(after);
            await _train.GoAheadAsync(wishId);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Couldn't give the train its go-ahead ({Message}); it goes by itself soon", ex.Message);
        }
    });

    async Task PlayTripAsync(Task before, CancellationTokenSource trip, Guid wishId)
    {
        var told = false; // the go-ahead goes exactly once, whatever happens below
        void Go(TimeSpan after)
        {
            if (told) return;
            told = true;
            GoAhead(wishId, after);
        }
        try
        {
            await before; // the trip before pulls in first; it never throws
            if (trip.IsCancellationRequested) return; // this trip ended before a sound could start
            // The elves' greeting at the mailbox may still be playing: wait for it, a little. Santa never speaks for
            // long while a train sets off, but if the speakers stay busy, the train goes quietly.
            try
            {
                if (!await _speaker.OneAtATime.WaitAsync(TimeSpan.FromSeconds(10), trip.Token))
                {
                    _log.LogInformation("The train set off while the speakers were busy: it goes quietly this time");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return; // it pulled in before the speakers were free
            }
            try
            {
                // An idle surprise's spin sounds at the surprises' own volume.
                await using var level = await _speaker.IdleVolumeAsync(_train.IsSpin(wishId), CancellationToken.None);
                _log.LogInformation("The train sets off: its sounds on Santa's speakers until it pulls in");
                Go(TimeSpan.FromSeconds(_o.Voice.TrainLeadInSeconds)); // the wheels turn this far into the sound
                if (await RollAsync(trip.Token) && Sound("train-stop.wav") is { } stop)
                    await _speaker.PlayAsync([stop], "the train pulling in", CancellationToken.None, santa: false);
            }
            finally
            {
                _speaker.OneAtATime.Release();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("The train's sounds stopped: {Message}", ex.Message);
        }
        finally
        {
            Go(TimeSpan.Zero); // no sound after all: the train needn't wait
            lock (_lock)
            {
                if (_trip == trip) _trip = null;
            }
            trip.Dispose();
        }
    }

    /// <summary>
    /// The start, then the rolling sound over and over, until the train pulls in. False if the speakers couldn't play,
    /// so there's no stopping sound either (their state says why).
    /// </summary>
    async Task<bool> RollAsync(CancellationToken ct)
    {
        try
        {
            if (Sound("train-start.wav") is { } start && !await PlayAsync(start, "the train setting off", ct)) return false;
            if (Sound("train-rolling.wav") is not { } rolling)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            }
            while (true)
            {
                if (!await PlayAsync(rolling, "the train on its way", ct)) return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return true; // pulled in, mid-sound or between two
        }
    }

    /// <summary>One play of a file, lasting at least as long as the file does, so a player that returns at once can't spin.</summary>
    async Task<bool> PlayAsync(string file, string what, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        if (await _speaker.PlayAsync([file], what, ct, santa: false) is null) return false;
        var left = Seconds(file) * 1000 - (Environment.TickCount64 - started) - 100;
        if (left > 0) await Task.Delay(TimeSpan.FromMilliseconds(left), ct);
        return true;
    }

    string? Sound(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, _o.Voice.TrainSounds!, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>How long a WAV file plays, from its header's byte rate; a plain 44-byte header is assumed.</summary>
    double Seconds(string file) => _seconds.GetOrAdd(file, f =>
    {
        try
        {
            using var stream = File.OpenRead(f);
            var header = new byte[44];
            if (stream.Read(header, 0, 44) < 44) return 0;
            var byteRate = BitConverter.ToInt32(header, 28);
            return byteRate > 0 ? (stream.Length - 44) / (double)byteRate : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    });
}
