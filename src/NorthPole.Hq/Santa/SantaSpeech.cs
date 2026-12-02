using System.Threading.Channels;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Santa speaking a sentence at a time, for Ask Santa while Claude is still writing and for the quiz: Piper makes the
/// next sentence while the one before plays, so there's hardly a gap between them. Both use Piper, which answers in a
/// second, rather than the cloud voice, which takes half a minute. Each sentence's file is gone once it has played.
/// <paramref name="what"/> names it in the speakers' log.
/// </summary>
public sealed class SantaSpeech : IAsyncDisposable
{
    readonly SantaVoice _voice;
    readonly StationSpeaker _speaker;
    readonly ILogger _log;
    readonly CancellationToken _ct;
    readonly string _what;
    readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
    readonly Channel<string> _files = Channel.CreateBounded<string>(2);
    readonly Task _making, _playing;

    public SantaSpeech(SantaVoice voice, StationSpeaker speaker, ILogger log, CancellationToken ct, string what)
    {
        (_voice, _speaker, _log, _ct, _what) = (voice, speaker, log, ct, what);
        _making = Task.Run(MakeAsync, CancellationToken.None);
        _playing = Task.Run(PlayAsync, CancellationToken.None);
    }

    public Task Say(string sentence)
    {
        _sentences.Writer.TryWrite(sentence);
        return Task.CompletedTask;
    }

    /// <summary>Waits until everything said so far has played.</summary>
    public async Task FinishAsync()
    {
        _sentences.Writer.TryComplete();
        await _making;
        await _playing;
    }

    async Task MakeAsync()
    {
        try
        {
            await foreach (var sentence in _sentences.Reader.ReadAllAsync(_ct))
            {
                var file = await _voice.SynthesizeAsync($"chat-{Guid.NewGuid():N}.wav", sentence, _ct, santa: false);
                if (_voice.PathOf(file) is { } path) await _files.Writer.WriteAsync(path, _ct);
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        finally
        {
            _files.Writer.TryComplete();
        }
    }

    async Task PlayAsync()
    {
        try
        {
            await foreach (var path in _files.Reader.ReadAllAsync(_ct))
            {
                try
                {
                    await _speaker.OneAtATime.WaitAsync(_ct);
                    try
                    {
                        await _speaker.PlayAsync([path], _what, _ct);
                    }
                    finally
                    {
                        _speaker.OneAtATime.Release();
                    }
                }
                finally
                {
                    Delete(path);
                }
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _sentences.Writer.TryComplete();
        try
        {
            await Task.WhenAll(_making, _playing);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Santa's speech went wrong");
        }
        catch (OperationCanceledException) { }
        while (_files.Reader.TryRead(out var left)) Delete(left); // made, but stopped before it played
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { } // still open somewhere: a leftover does no harm
    }
}
