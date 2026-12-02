using System.Collections.Concurrent;
using NorthPole.Contracts;
using NorthPole.Messaging;

namespace NorthPole.Hq.Mail;

public sealed record TripResult(bool Arrived, string? Reason);

/// <summary>
/// HQ's side of the conversation with the signal box: send a letter, follow its progress,
/// and tell the train when Santa has finished so it can go home.
/// </summary>
public sealed class MailTrainClient
{
    static readonly TimeSpan AcceptTimeout = TimeSpan.FromSeconds(8);
    // Before a letter loads, it may wait behind another run, and the train always comes round to the mailbox for it (the
    // signal box gives that up after Run:ResetTimeoutSeconds, 5 minutes). The trip's own limit counts from the loading.
    static readonly TimeSpan ToMailboxTimeout = TimeSpan.FromMinutes(10);
    static readonly TimeSpan TripTimeout = TimeSpan.FromMinutes(4);

    readonly MqttLink _mqtt;
    readonly ILogger<MailTrainClient> _log;
    readonly ConcurrentDictionary<Guid, Trip> _trips = new();

    public MailTrainClient(MqttLink mqtt, ILogger<MailTrainClient> log)
    {
        _mqtt = mqtt;
        _log = log;
        mqtt.On<MailProgress>(Topics.Progress, OnProgress);
        mqtt.On<TrainState>(Topics.TrainState, state =>
        {
            State = state;
            return Task.CompletedTask;
        });
    }

    /// <summary>Every step of every run, a letter's, a test run or a dry run, whoever sent it.</summary>
    public event Action<MailProgress>? RunProgress;

    /// <summary>Latest state the signal box published (retained, so we get it as soon as we connect).</summary>
    public TrainState? State { get; private set; }

    /// <summary>
    /// Worth sending a letter? The signal box takes every letter, by the real train or as a pretend run when the train
    /// can't go, so only its last will saying it went offline skips it. Silence is handled by the accept timeout instead.
    /// </summary>
    public bool TrainLooksOnline => _mqtt.IsConnected && State is not { TrainMode: "Offline" };

    /// <summary>The real train could take a run now: its hub connected and its batteries above the low mark.</summary>
    public bool TrainCanGo => _mqtt.IsConnected && State is { HubConnected: true, Asleep: false } s
        && (s.BatteryPercent is not { } battery || battery >= s.LowBatteryPercent);

    /// <summary>
    /// Sends the letter on the train and waits until it reaches the North Pole (or doesn't).
    /// <paramref name="onProgress"/> fires for every stage so the child's screen can follow along. With
    /// <paramref name="cipher"/>, the run fetches that Elf Cipher card instead (its name for the station board).
    /// <paramref name="childTag"/> is how the signal box's log names the letter's writer.
    /// </summary>
    public async Task<TripResult> CarryAsync(Guid wishId, string childName, Func<MailProgress, Task> onProgress, CancellationToken ct,
        string? cipher = null, string? childTag = null)
    {
        if (!TrainLooksOnline)
            return new(false, State is null ? "The signal box isn't answering" : "The train is asleep");

        var trip = new Trip(onProgress);
        _trips[wishId] = trip;
        try
        {
            await _mqtt.PublishAsync(Topics.Dispatch, new MailDispatch(wishId, childName, DateTimeOffset.Now, Cipher: cipher, ChildTag: childTag), ct: ct);

            if (await Task.WhenAny(trip.Accepted.Task, Task.Delay(AcceptTimeout, ct)) != trip.Accepted.Task)
                return new(false, "The signal box didn't answer");

            if (await Task.WhenAny(trip.Loading.Task, Task.Delay(ToMailboxTimeout, ct)) != trip.Loading.Task)
                return new(false, "The train didn't come to the mailbox");

            if (await Task.WhenAny(trip.Finished.Task, Task.Delay(TripTimeout, ct)) != trip.Finished.Task)
                return new(false, "The train took too long");

            return await trip.Finished.Task;
        }
        finally
        {
            // Keep listening for Returning/Home updates for a while, but stop waiting.
            _ = Task.Delay(TimeSpan.FromMinutes(5), CancellationToken.None).ContinueWith(_ => _trips.TryRemove(wishId, out var _));
        }
    }

    public Task SendHomeAsync(Guid wishId) => _mqtt.PublishAsync(Topics.ReturnHome, new ReturnHome(wishId));

    /// <summary>The elves' greeting at the mailbox is over: the train may set off with the letter.</summary>
    public Task GreetedAsync(Guid wishId) => _mqtt.PublishAsync(Topics.Greeted, new Greeted(wishId));

    /// <summary>The train's sound has had its first seconds: its wheels may turn.</summary>
    public Task GoAheadAsync(Guid wishId) => _mqtt.PublishAsync(Topics.GoAhead, new GoAhead(wishId));

    public Task<bool> SendCommandAsync(TrainCommandKind kind, int? speed = null, bool force = false, int? seconds = null) =>
        _mqtt.PublishAsync(Topics.Command, new TrainCommand(kind, speed, force, seconds));

    /// <summary>
    /// An idle surprise's spin for the real train; the signal box refuses it unless the train can go. The quiz's laps go
    /// the same way, but aren't <paramref name="idle"/>: their train sounds play at the main volume.
    /// </summary>
    public Task<bool> SpinAsync(Guid id, IdleTrip trip, bool idle = true)
    {
        lock (_spins)
        {
            Remember(_laps, id);
            if (idle) Remember(_spins, id);
        }
        return _mqtt.PublishAsync(Topics.Dispatch, new MailDispatch(id, "Spin", DateTimeOffset.Now, WaitForSanta: false, Trip: trip));

        static void Remember(Queue<Guid> latest, Guid id)
        {
            if (latest.Count >= 20) latest.Dequeue();
            latest.Enqueue(id);
        }
    }

    readonly Queue<Guid> _spins = new(); // the idle surprises' latest spins, so their train sounds play at the surprises' volume
    readonly Queue<Guid> _laps = new(); // every latest spin, the quiz's laps included

    /// <summary>Whether this run is an idle surprise's spin.</summary>
    public bool IsSpin(Guid id)
    {
        lock (_spins) return _spins.Contains(id);
    }

    /// <summary>Whether this run is a spin with no letter: an idle surprise's, or one of the quiz's laps.</summary>
    public bool IsLap(Guid id)
    {
        lock (_spins) return _laps.Contains(id);
    }

    /// <summary>
    /// An announcement on the station board, over the idle screen for a few seconds. <paramref name="theirWords"/>: the
    /// bottom line is what someone said, which the board shows but never writes to a log.
    /// </summary>
    public Task<bool> AnnounceAsync(string top, string? bottom, double seconds = 12, bool theirWords = false) =>
        _mqtt.PublishAsync(Topics.BoardMessage, new BoardMessage(top, bottom, seconds, theirWords));

    async Task OnProgress(MailProgress p)
    {
        RunProgress?.Invoke(p);
        if (!_trips.TryGetValue(p.WishId, out var trip)) return;

        switch (p.Stage)
        {
            case MailStage.Accepted:
                trip.Accepted.TrySetResult();
                break;
            case MailStage.Loading:
                trip.Accepted.TrySetResult();
                trip.Loading.TrySetResult();
                break;
            case MailStage.Arrived:
                trip.Accepted.TrySetResult();
                trip.Loading.TrySetResult();
                trip.Finished.TrySetResult(new(true, null));
                break;
            case MailStage.Rejected or MailStage.Failed:
                trip.Accepted.TrySetResult();
                trip.Loading.TrySetResult();
                trip.Finished.TrySetResult(new(false, p.Detail));
                break;
        }

        try { await trip.OnProgress(p); }
        catch (Exception ex) { _log.LogWarning(ex, "Progress handler failed"); }
    }

    sealed class Trip(Func<MailProgress, Task> onProgress)
    {
        public Func<MailProgress, Task> OnProgress { get; } = onProgress;
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Loading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TripResult> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
