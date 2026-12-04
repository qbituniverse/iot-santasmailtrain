using System.Threading.Channels;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Santa speaking a sentence at a time, for Ask Santa while Claude is still writing and for the quiz: Piper makes the
/// next sentence while the one before plays, so there's hardly a gap between them. Both use Piper, which answers in a
/// second, rather than the cloud voice, which takes half a minute. Each sentence's file is gone once it has played.
/// One of Santa's fixed lines (<see cref="SayLine"/>) plays from its recording instead, when there is one, and the
/// recording stays. <paramref name="what"/> names it in the speakers' log.
/// </summary>
public sealed class SantaSpeech : IAsyncDisposable
{
    readonly SantaVoice _voice;
    readonly StationSpeaker _speaker;
    readonly ILogger _log;
    readonly CancellationToken _ct;
    readonly string _what;
    readonly Channel<Part> _parts = Channel.CreateUnbounded<Part>();
    readonly Channel<Clip> _clips = Channel.CreateBounded<Clip>(2);
    readonly Task _making, _playing;

    /// <summary>Something to say: words for Piper, or a recording to play as it is.</summary>
    sealed record Part(string? Words, string? Recording);

    /// <summary>A file to play; <see cref="Keep"/> for a recording, which is never deleted.</summary>
    sealed record Clip(string Path, bool Keep);

    public SantaSpeech(SantaVoice voice, StationSpeaker speaker, ILogger log, CancellationToken ct, string what)
    {
        (_voice, _speaker, _log, _ct, _what) = (voice, speaker, log, ct, what);
        _making = Task.Run(MakeAsync, CancellationToken.None);
        _playing = Task.Run(PlayAsync, CancellationToken.None);
    }

    /// <summary>A sentence in Piper's voice, whatever it says: for Claude's words, which are never a recording.</summary>
    public Task Say(string sentence)
    {
        _parts.Writer.TryWrite(new(sentence, null));
        return Task.CompletedTask;
    }

    /// <summary>
    /// One whole line of Santa's own: its recording when it's one of his <see cref="FixedLines"/> recorded from these
    /// exact words, else Piper, in one go or, with <paramref name="bySentence"/>, a sentence at a time. A line is matched
    /// whole, before any split, so no sentence of it changes voice halfway.
    /// </summary>
    public Task SayLine(string line, bool bySentence = false)
    {
        var words = line.Trim();
        if (_voice.Recording(words) is { } recording)
        {
            _parts.Writer.TryWrite(new(null, recording));
            return Task.CompletedTask;
        }
        if (!bySentence) return Say(words);
        var splitter = new SentenceSplitter();
        foreach (var sentence in splitter.Add(words + " ")) _parts.Writer.TryWrite(new(sentence, null));
        if (splitter.Flush() is { } rest) _parts.Writer.TryWrite(new(rest, null));
        return Task.CompletedTask;
    }

    /// <summary>Waits until everything said so far has played.</summary>
    public async Task FinishAsync()
    {
        _parts.Writer.TryComplete();
        await _making;
        await _playing;
    }

    async Task MakeAsync()
    {
        try
        {
            await foreach (var part in _parts.Reader.ReadAllAsync(_ct))
            {
                if (part.Recording is { } recording)
                {
                    await _clips.Writer.WriteAsync(new(recording, Keep: true), _ct);
                    continue;
                }
                var file = await _voice.SynthesizeAsync($"chat-{Guid.NewGuid():N}.wav", part.Words!, _ct, santa: false);
                if (_voice.PathOf(file) is { } path) await _clips.Writer.WriteAsync(new(path, Keep: false), _ct);
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        finally
        {
            _clips.Writer.TryComplete();
        }
    }

    async Task PlayAsync()
    {
        try
        {
            await foreach (var clip in _clips.Reader.ReadAllAsync(_ct))
            {
                try
                {
                    await _speaker.OneAtATime.WaitAsync(_ct);
                    try
                    {
                        await _speaker.PlayAsync([clip.Path], _what, _ct);
                    }
                    finally
                    {
                        _speaker.OneAtATime.Release();
                    }
                }
                finally
                {
                    Delete(clip);
                }
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _parts.Writer.TryComplete();
        try
        {
            await Task.WhenAll(_making, _playing);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Santa's speech went wrong");
        }
        catch (OperationCanceledException) { }
        while (_clips.Reader.TryRead(out var left)) Delete(left); // made, but stopped before it played
    }

    /// <summary>A spoken sentence's file goes once it has played; a recording stays.</summary>
    static void Delete(Clip clip)
    {
        if (clip.Keep) return;
        try { File.Delete(clip.Path); }
        catch (IOException) { } // still open somewhere: a leftover does no harm
    }
}
