using System.Threading.Channels;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq.Santa;
using NorthPole.Hq.Wishes;

namespace NorthPole.Hq.Mail;

/// <summary>
/// The journey of one letter:
///   mailbox → elves read it (Claude, in parallel with the train ride) → mail train to the North Pole
///   → Santa "reads" it → his reply is spoken at the station and appears on the child's phone → train goes home.
/// If the train is off or stuck, Rudolph delivers the letter instead: the magic never breaks.
/// </summary>
public sealed class WishPipeline(
    WishStore store,
    FamilyService family,
    ISantaBrain brain,
    OfflineSantaBrain offlineBrain,
    SantaVoice voice,
    MailTrainClient train,
    MailboxGreeting greeting,
    IdleSurprises surprises,
    AskSanta askSanta,
    IOptions<HqOptions> options,
    ILogger<WishPipeline> log) : BackgroundService
{
    readonly Channel<Guid> _incoming = Channel.CreateUnbounded<Guid>();
    readonly SemaphoreSlim _parallel = new(3);

    public void Enqueue(Guid wishId)
    {
        surprises.Interrupt(); // a carol or a joke on the speakers stops for the letter at once
        askSanta.Interrupt("a letter is coming"); // and so does a chat with Santa
        _incoming.Writer.TryWrite(wishId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Letters that were mid-journey when the power went out get another go.
        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var id in store.Query(ws => ws
                     .Where(w => w.Day == today && w.Status is not (WishStatus.Answered or WishStatus.Failed))
                     .Select(w => w.Id)))
        {
            log.LogInformation("Resuming unfinished wish {Wish}", id);
            Enqueue(id);
        }

        await foreach (var id in _incoming.Reader.ReadAllAsync(stoppingToken))
        {
            await _parallel.WaitAsync(stoppingToken);
            _ = Task.Run(async () =>
            {
                try { await ProcessAsync(id, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    log.LogError(ex, "Wish {Wish} failed", id);
                    store.Update(id, w =>
                    {
                        w.Status = WishStatus.Failed;
                        w.AddEvent("oops", "Oh no, a snowstorm at the North Pole! Ask a grown-up to check the elves' dashboard.");
                    });
                }
                finally { _parallel.Release(); }
            }, CancellationToken.None);
        }
    }

    async Task ProcessAsync(Guid id, CancellationToken ct)
    {
        var o = options.Value;
        var letterInfo = store.Read(id, w => new { w.ChildId, w.ChildName, w.Day, w.Text, w.PhotoFile, w.Announce })
                         ?? throw new InvalidOperationException($"Wish {id} vanished");
        var child = family.FindById(letterInfo.ChildId) ?? new ChildOptions { Id = letterInfo.ChildId, Name = letterInfo.ChildName };

        var earlier = store.Query(ws => ws
            .Where(w => w.ChildId == child.Id && w.Id != id && w.Status == WishStatus.Answered)
            .OrderByDescending(w => w.CreatedAt)
            .Take(o.Santa.RememberWishes)
            .OrderBy(w => w.CreatedAt)
            .Select(w => new PastWish(w.Day, w.Text, w.Reading?.SantaReply)));

        byte[]? photo = null;
        string? photoType = null;
        if (letterInfo.PhotoFile is { } photoFile)
        {
            var path = Path.Combine(Path.GetFullPath(o.DataDirectory), "photos", photoFile);
            if (File.Exists(path))
            {
                photo = await File.ReadAllBytesAsync(path, ct);
                photoType = photoFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            }
        }

        var letter = new WishLetter(child, letterInfo.Day, letterInfo.Text, photo, photoType, earlier);

        store.Update(id, w =>
        {
            w.Status = WishStatus.Reading;
            w.AddEvent("elves", "The elves are opening your letter...");
        });

        // Claude reads the letter while the train is travelling, so Santa is ready the moment it arrives. The elves'
        // greeting for the mailbox is nearly always made already (when the wish page opened); if not, the train waits
        // a few seconds for it.
        var readingTask = ReadWithFallbackAsync(letter, ct);
        await greeting.ReadyAsync(child, TimeSpan.FromSeconds(6), ct);
        var tripTask = train.CarryAsync(id, child.Name, p => OnTrainProgress(id, child, p), ct, childTag: child.Tag);

        var answer = await readingTask;
        store.Update(id, w =>
        {
            w.Reading = answer.Reading;
            w.Brain = answer.Brain;
            w.Usage = answer.Usage;
            w.Bought = answer.Reading.GiftIdeas.Select(_ => false).ToList();
        });
        var voiceTask = voice.SynthesizeAsync(id, answer.Reading.SantaReply, ct);

        var trip = await tripTask;
        if (!trip.Arrived)
        {
            log.LogInformation("Train unavailable for {Wish} ({Reason}): Rudolph takes it", id, trip.Reason);
            store.Update(id, w =>
            {
                w.DeliveredByReindeer = true;
                w.AddEvent("reindeer", "The mail train is snowed in, so Rudolph flew your letter to the North Pole instead!");
            });
        }

        store.Update(id, w =>
        {
            w.Status = WishStatus.AtTheNorthPole;
            w.AddEvent("santa", "Santa is reading your letter...");
        });

        var voiceFile = await voiceTask;
        await Task.Delay(TimeSpan.FromSeconds(2), ct); // a moment of suspense

        store.Update(id, w =>
        {
            w.VoiceFile = voiceFile;
            w.Status = WishStatus.Answered;
            w.AddEvent("answered", "Santa wrote back!");
        });

        // The child chose whether the reply is read out loud at the station. If not, a kind, general line plays there,
        // and the reply stays on the phone, where its Hear Santa button still plays it.
        var stationFile = letterInfo.Announce ? voiceFile : await voice.QuietLineAsync(ct);
        if (!letterInfo.Announce) log.LogInformation("{Child} chose not to have the reply read out: a quiet line plays instead", child.Tag);
        await voice.PlayOnStationAsync(stationFile, letterInfo.Announce ? $"{child.Tag}'s letter" : $"a quiet line for {child.Tag}",
            ct, byReindeer: !trip.Arrived);
        if (trip.Arrived) await train.SendHomeAsync(id);
    }

    /// <summary>
    /// The elves greet the letter's writer while the train loads, and only then may it set off: nothing moves while
    /// anyone is speaking, as at the North Pole, where the train waits for Santa.
    /// </summary>
    async Task GreetThenDepartAsync(Guid id, ChildOptions child)
    {
        try
        {
            await greeting.PlayAsync(child);
        }
        finally
        {
            try { await train.GreetedAsync(id); }
            catch (Exception ex) { log.LogWarning("Couldn't tell the train to set off ({Message}); it goes by itself soon", ex.Message); }
        }
    }

    async Task<SantaAnswer> ReadWithFallbackAsync(WishLetter letter, CancellationToken ct)
    {
        try
        {
            return await brain.ReadAsync(letter, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Claude couldn't read the letter, using the offline Santa");
            return await offlineBrain.ReadAsync(letter, ct);
        }
    }

    Task OnTrainProgress(Guid id, ChildOptions child, MailProgress p)
    {
        if (p.Stage == MailStage.Loading) _ = GreetThenDepartAsync(id, child); // the train has stopped for the letter
        store.Update(id, w =>
        {
            switch (p.Stage)
            {
                case MailStage.Accepted when p.Detail is not null:
                    w.AddEvent("queued", "The mail train is out with another letter. Yours is next!");
                    break;
                case MailStage.Fetching:
                    w.AddEvent("fetching", "The mail train is coming to the mailbox for your letter");
                    break;
                case MailStage.Loading:
                    w.AddEvent("loading", "Loading your letter onto the mail train");
                    break;
                case MailStage.Departed:
                    w.Status = WishStatus.OnTheTrain;
                    w.AddEvent("departed", "Choo choo! The mail train is on its way to the North Pole");
                    break;
                case MailStage.Arrived:
                    w.AddEvent("arrived", "The mail train arrived at the North Pole!");
                    break;
            }
        });
        return Task.CompletedTask;
    }
}
