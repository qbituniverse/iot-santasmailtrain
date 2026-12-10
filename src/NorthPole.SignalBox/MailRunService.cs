using System.Threading.Channels;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Messaging;

namespace NorthPole.SignalBox;

/// <summary>
/// The signal box's brain. It takes mail jobs from HQ and runs them one at a time:
///   Mailbox: signal red, flag up, headlights blink (Loading)
///   → signal green, cruise (Departed) → the station sensor trips at the North Pole, brake (Arrived)
///   → wait for Santa to finish reading → back to the mailbox (Returning → Home).
/// Every stage also goes to the station board at the mailbox. A letter always starts with the train coming round to the
/// mailbox at the reset speed until the mailbox sensor sees it (Fetching, then Fetched), a whole lap if it's there
/// already; a test run or an Elf Cipher card does so only if the train isn't known to be there. If the real train can't
/// take a letter (its hub asleep, its batteries low, or an elf driving), the run is a pretend one: the flag, the signal
/// and the board play their parts and each leg takes a few seconds, while the train stays put.
///
/// Safety interlock: HQ (and the AI behind it) can only *ask*. Speeds are capped here, every leg has a
/// timeout, and the train brakes if the MQTT link to HQ drops or anything throws.
/// </summary>
public sealed class MailRunService : BackgroundService
{
    readonly SignalBoxOptions _o;
    readonly ITrain _train;
    readonly DryRunTrain _dryRun; // the same train as _train, for starting and stopping the dashboard's dry run
    readonly ITrackside _track;
    readonly MqttLink _mqtt;
    readonly StationBoard _board;
    readonly TrainPositionStore _position;
    readonly ILogger<MailRunService> _log;
    readonly Channel<MailDispatch> _queue = Channel.CreateBounded<MailDispatch>(10);
    readonly Lock _returnLock = new();
    TaskCompletionSource? _santaFinished;
    TaskCompletionSource? _greeted; // the elves have finished greeting the letter's writer at the mailbox
    TaskCompletionSource? _goAhead; // HQ's go-ahead for the wheels, once the train's sound has got going
    CancellationTokenSource? _run; // the mail run in progress, so the dashboard's Stop can end it
    CancellationTokenSource? _scan; // the search for the hub in progress, so Disconnect can end it
    readonly SemaphoreSlim _wake = new(0, 1); // Connect, or a dropped hub: look for it now, not after the pause
    volatile bool _listening = true; // look for the hub from start-up, until an elf presses Disconnect
    volatile bool _wantListen = true; // the dashboard's "Listen for the train" switch, from HQ's retained settings
    Guid? _currentWish;
    volatile bool _testRun; // the run going round is a test run, with no letter
    volatile bool _driving; // an elf has the train driver's controls: no letters, test runs or dry runs meanwhile
    volatile bool _resetting; // Reset train: on the way back to the mailbox
    volatile bool _idleTrip; // an idle surprise's spin: it gives way to a letter, and never counts as activity
    volatile bool _preempted; // the spin was stopped for a letter, not by an elf
    volatile bool _sleeping; // sleep mode: the hub let go, the radio off, the board saying so, until HQ wakes the station
    volatile bool _keepTrain; // the dashboard's "Keep the train connected": sleep mode keeps the hub, radio on, lights as low power says
    volatile bool _sleepKept; // the sleep going on now keeps the train connected (how it went to sleep, or was switched since)
    volatile int _lights = -1; // the headlights' brightness as last set, for the dashboard's switch; -1 not set yet
    CancellationTokenSource? _flagHold; // an idle surprise holding the mailbox flag up, until it's done or its time is up
    readonly SemaphoreSlim _sleepTurn = new(1, 1); // going to sleep and waking up, one at a time
    volatile int _runSpeed; // the dashboard's run speed dial: letters and test runs go at it
    volatile int _resetSpeed; // the dashboard's reset dial: Reset train and the fetch before a letter go at it
    int _speed;

    // Batteries sag hard under the motor's load (cells that rest at 88% read 0% two seconds into speed 30), so the
    // battery is read only once the train has stood still a few seconds, and that resting reading is what decides
    // whether a letter goes by train and what the dashboard shows.
    static readonly TimeSpan BatterySettles = TimeSpan.FromSeconds(5);
    long _stillSince = Environment.TickCount64; // when the motor last stopped or changed
    double? _restingVolts;

    // Standby: after IdleMinutes with nothing happening, the hub is let go so it switches itself off and saves its
    // batteries (it draws about 88 mA just waiting, 60 mA in low power). Driving, a letter, a run, any command and a new
    // connection all count as something. Connect wakes it again, with the hub's green button once it has switched off.
    volatile int _idleMinutes;
    long _lastActivity = Environment.TickCount64;
    volatile bool _asleep; // switched off by the standby, rather than let go at a Disconnect: still looked for
    long _lookAfter; // after the standby's switch-off, the search waits a moment for the hub to go quiet
    long _lastStillLooking = long.MinValue / 2; // when the search last said it's still looking

    // Low power: after LowPowerMinutes with the train standing and nothing happening, the headlights (about 25 mA) and
    // the hub's own status light (about 3 mA) go off, while the hub stays connected, so a letter still goes by train at
    // once. Unlike the standby, an idle surprise's spin counts: the count starts again once the train stands still. The
    // first thing that happens puts back what it switched off. Driving, a run and sleep mode hold it off.
    volatile int _lowPowerMinutes;
    volatile bool _lowPowerHeadlights = true;
    volatile bool _lowPowerStatusLight = true;
    volatile bool _lowPower; // in low power now
    DateTimeOffset? _lowPowerSince;
    (bool Headlights, bool StatusLight) _lowPowerOff; // what low power switched off, to put back
    readonly SemaphoreSlim _lowPowerTurn = new(1, 1); // going into low power and out of it, one at a time
    volatile int _statusLight = -1; // the hub's status light as last set: 1 white, 0 off, -1 not set yet

    public MailRunService(IOptions<SignalBoxOptions> options, ITrain train, DryRunTrain dryRun, ITrackside track,
        MqttLink mqtt, StationBoard board, TrainPositionStore position, ILogger<MailRunService> log)
    {
        _o = options.Value;
        _train = train;
        _dryRun = dryRun;
        _track = track;
        _mqtt = mqtt;
        _board = board;
        _position = position;
        _log = log;
        _idleMinutes = Math.Clamp(_o.Train.IdleMinutes, 0, MostIdleMinutes);
        _lowPowerMinutes = Math.Clamp(_o.Train.LowPowerMinutes, 0, MostIdleMinutes);
        _runSpeed = ClampRunSpeed(_o.Train.CruiseSpeed);
        _resetSpeed = ClampRunSpeed(_o.Train.ResetSpeed);

        mqtt.On<MailDispatch>(Topics.Dispatch, OnDispatchAsync);
        mqtt.On<TrainSettings>(Topics.TrainSettings, OnSettingsAsync);
        mqtt.On<ReturnHome>(Topics.ReturnHome, OnReturnHome);
        mqtt.On<Greeted>(Topics.Greeted, OnGreeted);
        mqtt.On<GoAhead>(Topics.GoAhead, OnGoAhead);
        mqtt.On<TrainCommand>(Topics.Command, OnCommandAsync);
        train.StatusChanged += () =>
        {
            _ = PublishStateQuietlyAsync(); // a dropped hub or a new battery reading: tell HQ now
            if (!train.IsConnected) Wake(); // and look for a dropped hub straight away
        };
        mqtt.ConnectionChanged += connected =>
        {
            if (connected)
            {
                _ = PublishStateAsync(); // let HQ know straight away that the train is here
                return;
            }
            if (_speed != 0)
            {
                _log.LogWarning("Lost HQ: emergency brake");
                _ = SafeBrakeAsync();
            }
        };
    }

    async Task OnDispatchAsync(MailDispatch job)
    {
        if (_sleeping)
        {
            // HQ turns letters away in sleep mode; anything that still comes gets a plain no, and Rudolph.
            await ReportAsync(job, MailStage.Rejected, "The North Pole is asleep (sleep mode)");
            return;
        }
        if (job.Trip != IdleTrip.None)
        {
            await OnIdleTripAsync(job);
            return;
        }
        Active();
        // A letter or an Elf Cipher card always goes: by the real train, or as a pretend run when it can't. A test run
        // is for the real train only.
        if (!job.WaitForSanta && TrainCannotGo() is { } why)
        {
            await ReportAsync(job, MailStage.Rejected, why);
            return;
        }
        if (!_queue.Writer.TryWrite(job))
        {
            await ReportAsync(job, MailStage.Rejected, "Too much post in the queue");
            return;
        }
        // An idle surprise's spin gives way to a letter at once.
        if (job.WaitForSanta && _idleTrip && _run is { } spin)
        {
            _log.LogInformation("A letter came: the spin stops, and the train comes back to the mailbox for it");
            _preempted = true;
            try { spin.Cancel(); }
            catch (ObjectDisposedException) { } // it had just finished
        }
        await ReportAsync(job, MailStage.Accepted, _currentWish is null || _idleTrip ? null : "Queued behind another letter");
    }

    /// <summary>Why the real train can't take a run now, or null when it can.</summary>
    string? TrainCannotGo() =>
        !_train.IsConnected ? "The train is asleep (LEGO hub not connected)"
        : _train.BatteryPercent is { } battery && battery < _o.Train.LowBatteryPercent ? $"Train batteries are low ({battery}%)"
        // Somewhere on the line, not at the mailbox: the train driver has to stop it first.
        : _driving || (_currentWish is null && _speed != 0) ? "An elf is driving the train"
        : null;

    /// <summary>
    /// An idle surprise's spin: only for the real train, only with nothing else going, and only when the signal box knows
    /// where the train is. HQ hears "Rejected" and simply skips it. It never counts as activity, so the standby still lets
    /// the hub sleep on time.
    /// </summary>
    async Task OnIdleTripAsync(MailDispatch job)
    {
        var why = TrainCannotGo()
            ?? (_dryRun.DryRun ? "a dry run is on"
            : _currentWish is not null ? "the train is on a run"
            : !_track.HasHomeSensor ? "there's no mailbox sensor to stop at"
            : _position.Position == TrainPosition.Unknown ? "nobody knows where the train is"
            : null);
        if (why is not null || !_queue.Writer.TryWrite(job))
        {
            await ReportAsync(job, MailStage.Rejected, $"No spin now: {why ?? "the queue is full"}");
            return;
        }
        await ReportAsync(job, MailStage.Accepted, null);
    }

    Task OnGreeted(Greeted msg)
    {
        lock (_returnLock)
        {
            if (_currentWish == msg.WishId) _greeted?.TrySetResult();
        }
        return Task.CompletedTask;
    }

    Task OnGoAhead(GoAhead msg)
    {
        lock (_returnLock)
        {
            if (_currentWish == msg.WishId) _goAhead?.TrySetResult();
        }
        return Task.CompletedTask;
    }

    Task OnReturnHome(ReturnHome msg)
    {
        lock (_returnLock)
        {
            if (_currentWish == msg.WishId) _santaFinished?.TrySetResult();
        }
        return Task.CompletedTask;
    }

    async Task OnCommandAsync(TrainCommand cmd)
    {
        var ct = CancellationToken.None;
        if (_sleeping && cmd.Kind is not (TrainCommandKind.Stop or TrainCommandKind.Disconnect))
        {
            _log.LogInformation("{Command} waits: sleep mode is on, so the station is asleep until HQ wakes it", cmd.Kind);
            return;
        }
        if (cmd.Kind is not (TrainCommandKind.Wave or TrainCommandKind.Flag))
        {
            Active(); // an idle surprise mustn't keep the hub awake
            await LeaveLowPowerAsync($"{cmd.Kind} from the dashboard");
        }
        switch (cmd.Kind)
        {
            case TrainCommandKind.Stop:
                _log.LogInformation("Stop from the dashboard");
                try { _run?.Cancel(); } // the run brakes and reports itself stopped
                catch (ObjectDisposedException) { } // it had just finished
                await SafeBrakeAsync();
                await PublishStateAsync();
                break;
            case TrainCommandKind.Drive:
                if (!_driving)
                {
                    _log.LogWarning("Train driver ignored: press Start driving first");
                    break;
                }
                if (_currentWish is not null)
                {
                    _log.LogWarning("Train driver ignored: the train is on a mail run");
                    break;
                }
                if (!_train.IsConnected)
                {
                    _log.LogWarning("Train driver ignored: the LEGO hub isn't connected");
                    break;
                }
                if (cmd.Speed is not (not 0 and int speed))
                {
                    await SafeBrakeAsync();
                }
                else
                {
                    if (_speed != 0 && Math.Sign(speed) != Math.Sign(_speed))
                    {
                        // The other way: stop first, so the motor isn't thrown into reverse at speed, and the coaches
                        // it pushes stay on the rails.
                        await SafeBrakeAsync();
                        await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
                    }
                    _log.LogInformation("Train driver: {Direction} at {Speed}", speed > 0 ? "forward" : "reverse", Math.Abs(speed));
                    _position.Position = TrainPosition.Unknown; // wherever it stops, no sensor will say
                    await SetSpeedAsync(speed, ct); // capped at MaxSpeed either way, like every other speed
                }
                await PublishStateAsync();
                break;
            case TrainCommandKind.TestRun:
                if (Busy("A test run") is { } testWhy)
                {
                    _log.LogWarning("{Why}", testWhy);
                    break;
                }
                await OnDispatchAsync(new MailDispatch(Guid.NewGuid(), "Test", DateTimeOffset.Now, WaitForSanta: false));
                break;
            case TrainCommandKind.LightsOn or TrainCommandKind.LightsOff:
                if (!_driving)
                {
                    _log.LogWarning("Lights ignored: they're the train driver's, press Start driving first");
                    break;
                }
                await SetLightsAsync(cmd.Kind == TrainCommandKind.LightsOn ? 100 : 0, ct);
                await PublishStateAsync(); // the lights switch follows at once
                break;
            case TrainCommandKind.Whistle:
                await BlinkLightsAsync(3, ct);
                break;
            case TrainCommandKind.Connect:
                await ListenAsync("Connect from the dashboard: looking for the hub, press its green button");
                break;
            case TrainCommandKind.Disconnect:
                await DisconnectAsync("Disconnect from the dashboard");
                break;
            case TrainCommandKind.DryRunOn or TrainCommandKind.DryRunOff:
                await SetDryRunAsync(cmd.Kind == TrainCommandKind.DryRunOn);
                break;
            case TrainCommandKind.DrivingOn:
                if (Busy("Driving") is { } driveWhy)
                {
                    _log.LogWarning("{Why}", driveWhy);
                    break;
                }
                if (!_train.IsConnected)
                {
                    _log.LogWarning("Driving can't start: the LEGO hub isn't connected");
                    break;
                }
                _driving = true;
                _log.LogInformation("Driving: an elf has the controls. Letters go with Rudolph until Stop driving");
                await PublishStateAsync();
                break;
            case TrainCommandKind.DrivingOff:
                await EndDrivingAsync("Stop driving: the train is back on the post");
                break;
            case TrainCommandKind.Reset:
                await ResetAsync(cmd.Force);
                break;
            case TrainCommandKind.Wave:
                await WaveAsync();
                break;
            case TrainCommandKind.Flag:
                HoldFlag(cmd.Seconds ?? 0);
                break;
        }
    }

    const int MostFlagSeconds = 300;

    /// <summary>
    /// An idle surprise holds the mailbox flag up while it plays, so it shows from across the room too: up for at most
    /// <paramref name="seconds"/>, so it comes down even if HQ never says so, and 0 lowers it now. Only with nothing else
    /// going on: a run owns the flag, and takes it over the moment it starts (<see cref="EndFlagHold"/>).
    /// </summary>
    void HoldFlag(int seconds)
    {
        var held = EndFlagHold();
        if (seconds <= 0)
        {
            if (held && _currentWish is null) _track.SetFlag(false);
            return;
        }
        if (_currentWish is not null || _driving)
        {
            _log.LogInformation("No flag for the surprise: the train is busy");
            return;
        }
        var hold = new CancellationTokenSource();
        _flagHold = hold;
        _track.SetFlag(true);
        _ = LowerLaterAsync(hold, TimeSpan.FromSeconds(Math.Min(seconds, MostFlagSeconds)));

        async Task LowerLaterAsync(CancellationTokenSource mine, TimeSpan after)
        {
            try
            {
                await Task.Delay(after, mine.Token);
            }
            catch (OperationCanceledException)
            {
                return; // lowered already, or a run has the flag now
            }
            if (Interlocked.CompareExchange(ref _flagHold, null, mine) == mine && _currentWish is null) _track.SetFlag(false);
        }
    }

    /// <summary>Ends a surprise's hold on the flag, leaving the flag where it is. True if there was one.</summary>
    bool EndFlagHold()
    {
        var hold = Interlocked.Exchange(ref _flagHold, null);
        hold?.Cancel();
        return hold is not null;
    }

    /// <summary>
    /// An idle surprise at the mailbox: the flag waves twice while the signal flashes, then all back as it was. Only when
    /// nothing else is going on; the train is left alone.
    /// </summary>
    async Task WaveAsync()
    {
        if (_currentWish is not null || _driving)
        {
            _log.LogInformation("No wave now: the train is busy");
            return;
        }
        _log.LogInformation("Idle surprise: the mailbox flag waves and the signal flashes");
        try
        {
            for (var i = 0; i < 2 && _currentWish is null; i++)
            {
                _track.SetFlag(true);
                _track.SetSignal(SignalAspect.Green);
                await Task.Delay(600);
                _track.SetSignal(SignalAspect.Red);
                await Task.Delay(600);
                _track.SetFlag(false);
                _track.SetSignal(SignalAspect.Green);
                await Task.Delay(600);
                _track.SetSignal(SignalAspect.Red);
                await Task.Delay(600);
            }
        }
        finally
        {
            if (_currentWish is null)
            {
                _track.SetFlag(false);
                _track.SetSignal(SignalAspect.Red);
            }
        }
    }

    /// <summary>
    /// The dashboard's Reset train: whatever is going stops (a run, a test run, the train driver), and the train goes
    /// forward at the reset speed, round the loop if it must, until the mailbox sensor sees it. If the signal box knows
    /// the train is at the mailbox already, it stays put, unless <paramref name="force"/>. A dry run stays on: then it's
    /// the pretend train, and the mailbox sensor played by hand that brings it home.
    /// </summary>
    async Task ResetAsync(bool force)
    {
        _log.LogInformation("Reset train from the dashboard: stop everything, then back to the mailbox at {Speed}{Unless}",
            _resetSpeed, force ? ", a lap even if it's there already" : " unless it's there already");
        _driving = false;
        try { _run?.Cancel(); } // the run brakes and reports itself stopped
        catch (ObjectDisposedException) { } // it had just finished
        await SafeBrakeAsync();
        for (var i = 0; i < 30 && _currentWish is not null; i++) await Task.Delay(100); // let a stopped run finish
        if (!force && _position.Position == TrainPosition.Home)
        {
            _log.LogInformation("Reset: the train is at the mailbox already, so it stays put (Reset anyway sends it round)");
            await PublishStateAsync();
            return;
        }
        if (!_train.IsConnected)
        {
            _log.LogWarning("Reset: the train isn't connected, so it stays where it is");
            await PublishStateAsync();
            return;
        }
        if (!_track.HasHomeSensor)
        {
            _log.LogWarning("Reset: there's no mailbox sensor to stop at, so the train stays where it is");
            await PublishStateAsync();
            return;
        }
        if (!_queue.Writer.TryWrite(new MailDispatch(Guid.NewGuid(), "Reset", DateTimeOffset.Now, WaitForSanta: false, Reset: true)))
            _log.LogWarning("Reset: too much post in the queue");
    }

    /// <summary>Reset train's trip: forward at the reset speed until the mailbox sensor sees the train, then brake there.</summary>
    async Task RunResetAsync(MailDispatch job, CancellationToken ct)
    {
        _track.SetFlag(false);
        _track.SetSignal(SignalAspect.Green);
        await SetLightsAsync(100, ct);
        await DriveToAsync(Station.Home, job, MailStage.Returning, ct, _resetSpeed, _o.Run.ResetTimeoutSeconds);
        _track.SetSignal(SignalAspect.Red);
        await SetLightsAsync(30, ct);
        await ReportAsync(job, MailStage.Home, "Back at the mailbox");
    }

    /// <summary>
    /// Before a run, the train comes to the mailbox at the reset speed until the mailbox sensor sees it, so the letter
    /// loads where the elves are: from wherever it is, and the whole loop if it's there already (its magnet is past the
    /// contact). Once it has pulled in (Fetched), it stands while its stopping sound plays out, and only then does the
    /// run go on, so the greeting at the mailbox has Santa's speakers to itself.
    /// </summary>
    async Task FetchAsync(MailDispatch job, CancellationToken ct)
    {
        if (_position.Position == TrainPosition.Home)
            _log.LogInformation("A letter: the train goes round the loop to the mailbox first, at {Speed}", _resetSpeed);
        else
            _log.LogInformation("The train is {Where}, so it comes to the mailbox first, at {Speed}",
                TrainPositionStore.Describe(_position.Position), _resetSpeed);
        _track.SetFlag(false);
        _track.SetSignal(SignalAspect.Green);
        await SetLightsAsync(100, ct);
        await DriveToAsync(Station.Home, job, MailStage.Fetching, ct, _resetSpeed, _o.Run.ResetTimeoutSeconds);
        _track.SetSignal(SignalAspect.Red);
        await SetLightsAsync(30, ct);
        await ReportAsync(job, MailStage.Fetched, "At the mailbox, ready for the letter");
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_o.Run.AfterFetchSeconds, 0, 30)), ct);
    }

    /// <summary>
    /// An idle surprise's spin, with no letter: a whole lap from the mailbox, to the North Pole and stop there, or home
    /// from the North Pole. Every leg at the run speed; a letter stops it at once.
    /// </summary>
    async Task RunIdleTripAsync(MailDispatch job, CancellationToken ct)
    {
        var from = _position.Position;
        var toNorthPole = from == TrainPosition.Home && job.Trip == IdleTrip.HalfLoop;
        _log.LogInformation("Idle surprise: the train, {Where}, goes for a spin {To}", TrainPositionStore.Describe(from),
            toNorthPole ? "to the North Pole" : from == TrainPosition.Home ? "all the way round" : "back to the mailbox");
        _track.SetSignal(SignalAspect.Green);
        await SetLightsAsync(100, ct);
        if (toNorthPole)
        {
            await DriveToAsync(Station.NorthPole, job, MailStage.Departed, ct);
            _track.SetSignal(SignalAspect.Red);
            await SetLightsAsync(30, ct);
            await ReportAsync(job, MailStage.Arrived, "The spin ends at the North Pole");
        }
        else
        {
            // A lap from the mailbox passes the North Pole without stopping, so it gets the reset's longer time limit.
            await DriveToAsync(Station.Home, job, MailStage.Returning, ct, timeoutSeconds: _o.Run.ResetTimeoutSeconds);
            _track.SetSignal(SignalAspect.Red);
            await SetLightsAsync(30, ct);
            await ReportAsync(job, MailStage.Home, "The spin ends at the mailbox");
        }
    }

    /// <summary>
    /// Why <paramref name="what"/> can't start now, or null when it can: a test run, a dry run and driving each wait for
    /// the others to end, and none of them starts in the middle of a run.
    /// </summary>
    string? Busy(string what) =>
        _driving ? $"{what} can't start: an elf is driving the train. Stop driving first"
        : _dryRun.DryRun ? $"{what} can't start: a dry run is on. Stop the dry run first"
        : _currentWish is not null ? $"{what} can't start: the train is on a run"
        : null;

    /// <summary>The train driver lets go: the train brakes where it is, and letters go by train again.</summary>
    async Task EndDrivingAsync(string why)
    {
        if (!_driving) return;
        _driving = false;
        _log.LogInformation("{Why}", why);
        await SafeBrakeAsync();
        await PublishStateAsync();
    }

    /// <summary>How a grown-up plays a station's sensor by hand in a dry run.</summary>
    static string Cue(StationSensorOptions sensor) =>
        sensor.Kind == SensorKind.Magnet ? "the magnet at the contact" : "a hand at the sensor";

    /// <summary>
    /// The dashboard's dry run: a pretend train stands in for the real one, so letters and test runs go round with the
    /// real station while a grown-up plays the sensors by hand. Only between mail runs; the real hub is let go first.
    /// </summary>
    async Task SetDryRunAsync(bool on)
    {
        if (_dryRun.DryRun == on)
        {
            await PublishStateAsync();
            return;
        }
        if (_currentWish is not null)
        {
            _log.LogWarning("Dry run unchanged: the train is on a run. Stop it first");
            return;
        }
        if (on && _driving)
        {
            _log.LogWarning("A dry run can't start: an elf is driving the train. Stop driving first");
            return;
        }
        if (on && _track.HasHomeSensor)
            _log.LogInformation("Dry run: a pretend train stands in for the real one. Play the sensors by hand: {Home} for the mailbox " +
                "(a letter always comes round to the mailbox first), then {NorthPole} for the North Pole, then {HomeAgain} again for home",
                Cue(_o.Trackside.HomeSensor), Cue(_o.Trackside.NorthPoleSensor), Cue(_o.Trackside.HomeSensor));
        else if (on)
            _log.LogInformation("Dry run: a pretend train stands in for the real one. Play the sensor by hand: {NorthPole} for the North Pole",
                Cue(_o.Trackside.NorthPoleSensor));
        else
            _log.LogInformation("Dry run over: back to the real train, press its green button if its light isn't flashing");
        try { _scan?.Cancel(); } // a search for the other train gives up
        catch (ObjectDisposedException) { } // it had just finished
        await SafeBrakeAsync();
        await _dryRun.SwitchAsync(on, CancellationToken.None);
        SetSpeedField(0);
        _restingVolts = null; // the last reading was the other train's
        _listening = on || _wantListen; // a dry run always looks for its pretend train; after it, the switch decides
        _asleep = false;
        if (_listening) Wake(); // look for the new train now
        await PublishStateAsync();
    }

    /// <summary>Look for the hub now, and from then on: pressing its green button connects it.</summary>
    async Task ListenAsync(string why)
    {
        _log.LogInformation("{Why}", why);
        _lastStillLooking = Environment.TickCount64; // just said, so the search doesn't say it again
        _listening = true;
        _asleep = false;
        Wake();
        await PublishStateAsync();
    }

    /// <summary>
    /// The dashboard's Disconnect, or the standby: stop looking for the hub, end any run like Stop, then let the hub go.
    /// </summary>
    async Task DisconnectAsync(string why, bool asleep = false)
    {
        _log.LogInformation("{Why}", why);
        _listening = false;
        _asleep = asleep;
        _driving = false; // the train driver lets go with the hub
        try { _scan?.Cancel(); } // a search in progress gives up
        catch (ObjectDisposedException) { } // it had just finished
        try { _run?.Cancel(); }
        catch (ObjectDisposedException) { }
        await SafeBrakeAsync();

        // A stopped run brakes and reports itself first, while the hub is still there to hear it.
        for (var i = 0; i < 30 && _currentWish is not null; i++) await Task.Delay(100);
        try
        {
            await _train.DisconnectAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning("The hub didn't disconnect cleanly ({Message})", ex.Message);
        }
        await PublishStateAsync();
    }

    const int MostIdleMinutes = 240;

    /// <summary>Something happened: the standby counts from now. An idle surprise's spin doesn't count.</summary>
    void Active()
    {
        if (!_idleTrip) Volatile.Write(ref _lastActivity, Environment.TickCount64);
    }

    int ClampRunSpeed(int speed) => Math.Clamp(speed, 5, Math.Max(5, Math.Clamp(_o.Train.MaxSpeed, 0, 100)));

    /// <summary>
    /// HQ's saved standby time and run speed, and the day the presents are opened for the board's countdown (retained, so
    /// they arrive at every start too).
    /// </summary>
    Task OnSettingsAsync(TrainSettings settings)
    {
        if (settings.PresentsOn != _board.PresentsOn)
            _log.LogInformation("The board counts down to {Day}", BigDay.Name(settings.PresentsOn));
        _board.PresentsOn = settings.PresentsOn;
        var minutes = Math.Clamp(settings.IdleMinutes, 0, MostIdleMinutes);
        if (minutes != _idleMinutes)
            _log.LogInformation("Standby: {Standby}", minutes == 0 ? "never" : $"after {minutes} min with nothing happening");
        _idleMinutes = minutes;
        // Low power's dial and switches: a change puts back what it had switched off, and it counts again from now.
        var lowPower = (Minutes: Math.Clamp(settings.LowPowerMinutes ?? _lowPowerMinutes, 0, MostIdleMinutes),
            settings.LowPowerHeadlights, settings.LowPowerStatusLight);
        if (lowPower != (_lowPowerMinutes, _lowPowerHeadlights, _lowPowerStatusLight))
        {
            _log.LogInformation("Low power: {LowPower}", lowPower.Minutes == 0 || !(lowPower.LowPowerHeadlights || lowPower.LowPowerStatusLight)
                ? "never" : $"after {lowPower.Minutes} min standing idle, {What(lowPower.LowPowerHeadlights, lowPower.LowPowerStatusLight)} off");
            (_lowPowerMinutes, _lowPowerHeadlights, _lowPowerStatusLight) = lowPower;
            _ = LeaveLowPowerAsync("its settings changed");
            if (_sleeping && _sleepKept && _train.IsConnected) _ = NightLightsNowAsync(); // a kept night follows the switches too
        }
        if (settings.RunSpeed is { } wanted && ClampRunSpeed(wanted) != _runSpeed)
        {
            _runSpeed = ClampRunSpeed(wanted);
            _log.LogInformation("Run speed: letters and test runs go at {Speed}", _runSpeed);
        }
        if (settings.ResetSpeed is { } reset && ClampRunSpeed(reset) != _resetSpeed)
        {
            _resetSpeed = ClampRunSpeed(reset);
            _log.LogInformation("Reset speed: Reset train and the fetch before a letter go at {Speed}", _resetSpeed);
        }
        Active(); // counted from now, so a shorter time doesn't put the hub to sleep at once
        // The board's wake time, or 24h, also when only the hours or the 24h switch change.
        if (_sleeping && (settings.SleepAllDay != _board.SleepAllDay || settings.SleepUntil != _board.SleepUntil) && settings.Sleep)
            _log.LogInformation("Sleep mode: now asleep {Until}", SleepText(settings.SleepAllDay, settings.SleepUntil));
        _board.SleepUntil = settings.SleepUntil;
        _board.SleepAllDay = settings.SleepAllDay;
        // The "Listen for the train" switch: kept for sleep mode's morning and the end of a dry run, and matched now
        // unless the station is asleep (it lets the hub go anyway) or about to be.
        _wantListen = settings.Listen;
        if (!settings.Sleep && !_sleeping)
        {
            if (!settings.Listen && _listening)
                _ = DisconnectAsync("Listen for the train is switched off: the hub is let go, and not looked for");
            else if (settings.Listen && !_listening)
                _ = ListenAsync("Listen for the train is switched on: looking for the hub, press its green button");
        }
        if (settings.KeepTrain != _keepTrain)
            _log.LogInformation(settings.KeepTrain ? "Sleep mode keeps the train connected through the night"
                : "Sleep mode lets the train go for the night");
        _keepTrain = settings.KeepTrain;
        // Asleep or awake, or the keep-connected switch flicked in the night: sleep mode follows.
        if (settings.Sleep != _sleeping || (_sleeping && settings.KeepTrain != _sleepKept)) _ = SleepModeAsync(settings.Sleep);
        return PublishStateQuietlyAsync();
    }

    /// <summary>How long the station sleeps, for the log: "all day" (24h), "until 07:00", or until HQ wakes it.</summary>
    static string SleepText(bool allDay, string? until) => allDay ? "all day" : $"until {until ?? "HQ wakes it"}";

    /// <summary>
    /// Sleep mode, from the workshop's Power and night through HQ. Asleep: a run going round finishes first (a spin is
    /// stopped), then the hub is let go and not looked for, the Bluetooth radio goes off, the board says "Sleep mode" and
    /// when the station wakes, the signal goes out and the flag's servo rests. Awake: all of it back on, and the signal box looks for the hub again.
    /// With "Keep the train connected" on, the hub stays instead: stopped, with the lights low power's switches name
    /// switched off, the radio on, the standby held off, and a dropped hub looked for all night; in the morning its lights
    /// come back and it's ready.
    /// </summary>
    async Task SleepModeAsync(bool asleep)
    {
        await _sleepTurn.WaitAsync();
        try
        {
            var keep = _keepTrain;
            if (asleep == _sleeping && (!asleep || keep == _sleepKept)) return;
            if (asleep && _sleeping)
            {
                // The keep-connected switch was flicked in the night: the rest of it follows the switch.
                _sleepKept = keep;
                if (keep)
                {
                    await _train.SetRadioAsync(true, CancellationToken.None);
                    _listening = _wantListen;
                    _asleep = false;
                    if (_listening)
                    {
                        Wake();
                        _log.LogInformation("Sleep mode keeps the train from now on: looking for the hub, press its green button once");
                    }
                    else _log.LogInformation("Sleep mode keeps the train from now on, but Listen for the train is switched off");
                }
                else
                {
                    await DisconnectAsync("Sleep mode lets the train go for the rest of the night");
                    await _train.SetRadioAsync(false, CancellationToken.None);
                }
            }
            else if (asleep)
            {
                _log.LogInformation("Sleep mode: the station goes to sleep");
                if (_idleTrip)
                {
                    try { _run?.Cancel(); } // a spin needn't finish
                    catch (ObjectDisposedException) { }
                }
                for (var i = 0; i < 6000 && _currentWish is not null; i++) await Task.Delay(100); // a letter or test, up to 10 min
                _sleeping = true; // from here commands wait, and (unless the train is kept) nothing looks for the hub
                _sleepKept = keep;
                if (_dryRun.DryRun) await SetDryRunAsync(false);
                if (keep) await RestTrainAsync();
                else
                {
                    await DisconnectAsync("Sleep mode: the hub is let go for the night");
                    await _train.SetRadioAsync(false, CancellationToken.None);
                }
                _board.Sleeping = true;
                try { _track.Rest(true); }
                catch (Exception ex) { _log.LogWarning("The signal and flag couldn't rest ({Message})", ex.Message); }
                _log.LogInformation(keep
                        ? "Sleep mode: asleep {Until}. The train stays connected, its lights as low power's switches say, the signal is out, and the board says so"
                        : "Sleep mode: asleep {Until}. The radio is off, the signal out, and the board says so",
                    SleepText(_board.SleepAllDay, _board.SleepUntil));
            }
            else
            {
                _log.LogInformation("Sleep mode over: the station wakes up");
                try { _track.Rest(false); }
                catch (Exception ex) { _log.LogWarning("The signal and flag couldn't wake ({Message})", ex.Message); }
                _board.Sleeping = false;
                if (!_sleepKept) await _train.SetRadioAsync(true, CancellationToken.None);
                _sleeping = false;
                _sleepKept = false;
                _listening = _wantListen; // unless Listen for the train was switched off
                _asleep = false;
                Active();
                if (_train.IsConnected && !_listening)
                    await DisconnectAsync("Awake: Listen for the train is switched off, so the hub is let go");
                else if (_train.IsConnected)
                {
                    await SetLightsAsync(ConnectedLights, CancellationToken.None);
                    await SetStatusLightAsync(true, CancellationToken.None);
                    _log.LogInformation("Awake: the train stayed connected through the night, and it's ready");
                }
                else if (_listening)
                {
                    Wake(); // look for the hub now: press its green button
                    _log.LogInformation("Awake: looking for the hub, press its green button");
                }
                else _log.LogInformation("Awake: not looking for the hub, as Listen for the train is switched off");
            }
            await PublishStateQuietlyAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Sleep mode went wrong");
        }
        finally
        {
            _sleepTurn.Release();
        }
    }

    /// <summary>
    /// Sleep mode with the train kept connected: anything going round stops, the driver lets go, the train brakes and its
    /// headlights go off, while the hub stays connected and the search for a dropped one carries on.
    /// </summary>
    async Task RestTrainAsync()
    {
        _driving = false;
        try { _run?.Cancel(); }
        catch (ObjectDisposedException) { } // it had just finished
        await SafeBrakeAsync();
        ForgetLowPower(); // the night has the lights now, and puts them back in the morning
        if (!_train.IsConnected) return; // the search brings it back, with the night's lights
        try
        {
            // The night switches off what low power's switches say, so a power bank that switches itself off below a
            // small draw stays awake: with both off the hub draws about 38 mA, and an Anker bank cut out 31 s later.
            await SetLightsAsync(NightLights, CancellationToken.None);
            await SetStatusLightAsync(NightStatusLight, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning("The headlights couldn't go off for the night ({Message})", ex.Message);
        }
    }

    /// <summary>
    /// Since when the train has stood with nothing happening, for low power: the later of the last activity and the
    /// motor's last stop, so an idle surprise's spin counts too, though it doesn't for the standby.
    /// </summary>
    long LowPowerFrom => Math.Max(Volatile.Read(ref _lastActivity), Volatile.Read(ref _stillSince));

    /// <summary>Low power could start now: it's set, has something to switch off, and the train is connected and idle.</summary>
    bool LowPowerCan => _lowPowerMinutes > 0 && (_lowPowerHeadlights || _lowPowerStatusLight) && !_sleeping
        && _train.IsConnected && _speed == 0 && _currentWish is null && !_driving;

    /// <summary>When low power starts if nothing happens first; null when it can't, or already has.</summary>
    DateTimeOffset? LowPowerAt()
    {
        if (_lowPower || !LowPowerCan) return null;
        var left = _lowPowerMinutes * 60_000L - (Environment.TickCount64 - LowPowerFrom);
        return DateTimeOffset.Now.AddMilliseconds(Math.Max(0, left));
    }

    static string What(bool headlights, bool statusLight) => (headlights, statusLight) switch
    {
        (true, true) => "the headlights and the hub's status light",
        (true, false) => "the headlights",
        _ => "the hub's status light",
    };

    /// <summary>Low power, once the train has stood long enough with nothing happening: its lights go off, the hub stays.</summary>
    async Task LowPowerIfIdleAsync()
    {
        if (_lowPower || !LowPowerCan || Environment.TickCount64 - LowPowerFrom < _lowPowerMinutes * 60_000L) return;
        await _lowPowerTurn.WaitAsync();
        try
        {
            if (_lowPower || !LowPowerCan) return;
            var off = (Headlights: _lowPowerHeadlights, StatusLight: _lowPowerStatusLight);
            (_lowPower, _lowPowerSince, _lowPowerOff) = (true, DateTimeOffset.Now, off);
            if (off.Headlights) await SetLightsAsync(0, CancellationToken.None);
            if (off.StatusLight) await SetStatusLightAsync(false, CancellationToken.None);
            _log.LogInformation("Low power: nothing for {Minutes} min, so it switches off {What}. The train stays connected, ready for a letter",
                _lowPowerMinutes, What(off.Headlights, off.StatusLight));
        }
        catch (Exception ex)
        {
            _log.LogWarning("Low power couldn't switch the lights off ({Message})", ex.Message);
        }
        finally
        {
            _lowPowerTurn.Release();
        }
        await PublishStateQuietlyAsync();
    }

    /// <summary>
    /// Something happened (<paramref name="why"/>): low power ends, and what it switched off comes back on, the headlights
    /// to their parked brightness (a run then sets its own) and the status light white. Never throws.
    /// </summary>
    async Task LeaveLowPowerAsync(string why)
    {
        if (!_lowPower) return;
        await _lowPowerTurn.WaitAsync();
        try
        {
            if (!_lowPower) return;
            var off = _lowPowerOff;
            ForgetLowPower();
            if (!_train.IsConnected || _sleeping) return; // a new connection, or the morning, sets the lights anyway
            if (off.Headlights) await SetLightsAsync(ConnectedLights, CancellationToken.None);
            if (off.StatusLight) await SetStatusLightAsync(true, CancellationToken.None);
            _log.LogInformation("Low power over ({Why}): {What} back on", why, What(off.Headlights, off.StatusLight));
        }
        catch (Exception ex)
        {
            _log.LogWarning("The lights couldn't come back after low power ({Message})", ex.Message);
        }
        finally
        {
            _lowPowerTurn.Release();
        }
        await PublishStateQuietlyAsync();
    }

    /// <summary>The headlights through a kept night: off if low power switches them off, otherwise as by day.</summary>
    int NightLights => _lowPowerHeadlights ? 0 : ConnectedLights;

    /// <summary>The hub's status light through a kept night: off if low power switches it off, otherwise white.</summary>
    bool NightStatusLight => !_lowPowerStatusLight;

    /// <summary>Low power's switches flicked in a kept night: the train's lights follow at once. Never throws.</summary>
    async Task NightLightsNowAsync()
    {
        try
        {
            await SetLightsAsync(NightLights, CancellationToken.None);
            await SetStatusLightAsync(NightStatusLight, CancellationToken.None);
            _log.LogInformation("The night's lights follow low power's switches: headlights {Headlights}, status light {StatusLight}",
                NightLights == 0 ? "off" : "on", NightStatusLight ? "on" : "off");
        }
        catch (Exception ex)
        {
            _log.LogWarning("The night's lights couldn't change ({Message})", ex.Message);
        }
        await PublishStateQuietlyAsync();
    }

    /// <summary>Out of low power without touching the lights: a new connection or the night sets them itself.</summary>
    void ForgetLowPower() => (_lowPower, _lowPowerSince, _lowPowerOff) = (false, null, (false, false));

    /// <summary>Lets the hub go once the standby time has passed with the train standing, no run and nothing asked.
    /// Never in sleep mode: kept connected, the train stays so all night.</summary>
    async Task SleepIfIdleAsync()
    {
        var minutes = _idleMinutes;
        if (minutes == 0 || _sleeping || !_train.IsConnected || !_listening || _speed != 0 || _currentWish is not null) return;
        if (Environment.TickCount64 - Volatile.Read(ref _lastActivity) < minutes * 60_000L) return;
        await StandbyAsync(minutes);
    }

    /// <summary>
    /// The standby: the hub is switched off, so it stops calling and saves its batteries, and the signal box keeps
    /// looking for it. Its green button switches it back on, and it's connected again within seconds, with no Connect.
    /// </summary>
    async Task StandbyAsync(int minutes)
    {
        _log.LogInformation("Standby: nothing for {Minutes} min, so the train is switched off to save its batteries. " +
            "Its green button wakes it, and it connects by itself", minutes);
        _asleep = true;
        _driving = false;
        await SafeBrakeAsync();
        Volatile.Write(ref _lookAfter, Environment.TickCount64 + 10_000);
        try
        {
            await _train.SwitchOffAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning("The hub didn't switch off cleanly ({Message})", ex.Message);
        }
        await PublishStateAsync();
    }

    /// <summary>When the standby will let the hub go if nothing happens first; null when it can't.</summary>
    DateTimeOffset? SleepAt()
    {
        var minutes = _idleMinutes;
        if (minutes == 0 || _sleeping || !_train.IsConnected || !_listening || _speed != 0 || _currentWish is not null) return null;
        var left = minutes * 60_000L - (Environment.TickCount64 - Volatile.Read(ref _lastActivity));
        return DateTimeOffset.Now.AddMilliseconds(Math.Max(0, left));
    }

    void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // already woken
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _track.SetSignal(SignalAspect.Red);
        _track.SetFlag(false);
        _ = KeepTrainConnectedAsync(stoppingToken);
        _ = PublishStateLoopAsync(stoppingToken);

        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            _currentWish = job.WishId;
            EndFlagHold(); // the run owns the flag now: a surprise's hold mustn't lower it mid-run
            _idleTrip = job.Trip != IdleTrip.None;
            _testRun = !job.WaitForSanta && !job.Reset && !_idleTrip; // only the dashboard's test runs don't wait for Santa
            _resetting = job.Reset;
            using var run = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _run = run;
            try
            {
                await LeaveLowPowerAsync(job.Reset ? "Reset train" : _idleTrip ? "a spin" : _testRun ? "a test run" : "a letter");
                await PublishStateAsync(); // busy now, so the dashboard's train driver steps aside at once
                if (job.Reset) await RunResetAsync(job, run.Token);
                else if (_idleTrip) await RunIdleTripAsync(job, run.Token);
                // Decided now, not when it was queued: the hub may have woken or gone to sleep meanwhile.
                else await RunMailAsync(job, TrainCannotGo(), run.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                await SafeBrakeAsync();
                await ReportAsync(job, MailStage.Failed, _preempted ? "The spin stopped for a letter" : "Stopped from the dashboard");
                _board.Show(job, MailStage.Home); // a grown-up (or a letter) stopped it: no "Grown-up needed" on the board
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Mail run for {Wish} failed", job.WishId);
                await SafeBrakeAsync();
                await ReportAsync(job, MailStage.Failed, ex is TimeoutException ? ex.Message : "Something went wrong on the line");
            }
            finally
            {
                _run = null;
                _currentWish = null;
                _testRun = false;
                _resetting = false;
                Active(); // not after a spin: _idleTrip still says so
                _idleTrip = false;
                _preempted = false;
                _track.SetFlag(false);
                _track.SetSignal(SignalAspect.Red);
                await PublishStateAsync();
            }
        }

        await SafeBrakeAsync();
    }

    /// <param name="cannotGo">Why the real train can't go, or null when it can: then the run is a pretend one.</param>
    async Task RunMailAsync(MailDispatch job, string? cannotGo, CancellationToken ct)
    {
        var pretend = cannotGo is not null;
        if (pretend)
            _log.LogInformation("Pretend mail run for {Child} ({Wish}): {Why}, so the station plays its part and the train stays put",
                Who(job), job.WishId, cannotGo);
        else
            _log.LogInformation("Mail run for {Child} ({Wish})", Who(job), job.WishId);

        // 0. The train comes to the mailbox first. A letter always does, wherever the train is, so every letter starts
        //    the same way: the reset to the mailbox, then the whole routine. A test run or an Elf Cipher card does only
        //    if the train isn't known to be there.
        var letter = job.WaitForSanta && job.Cipher is null;
        if (!pretend && _track.HasHomeSensor && (letter || _position.Position != TrainPosition.Home)) await FetchAsync(job, ct);

        // 1. Loading at the mailbox, while the elves greet the letter's writer (HQ says when they're done; a test run has
        //    no letter and no greeting). Ready before the report, as HQ may answer at once.
        TaskCompletionSource? greeted = null;
        if (job.WaitForSanta)
        {
            lock (_returnLock)
            {
                greeted = _greeted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        await ReportAsync(job, MailStage.Loading, $"Loading {job.ChildName}'s letter", pretend);
        _track.SetSignal(SignalAspect.Red);
        _track.SetFlag(true);
        if (!pretend) await BlinkLightsAsync(3, ct);
        await Task.Delay(TimeSpan.FromSeconds(_o.Run.LoadingSeconds), ct);
        if (greeted is not null)
        {
            await Task.WhenAny(greeted.Task, Task.Delay(TimeSpan.FromSeconds(_o.Run.MaxWaitAtMailboxSeconds), ct));
            ct.ThrowIfCancellationRequested(); // WhenAny doesn't throw: a Stop during the greeting ends the run here
        }

        // 2. Depart and run to the North Pole.
        _track.SetSignal(SignalAspect.Green);
        if (pretend)
        {
            await PretendLegAsync(job, MailStage.Departed, ct);
        }
        else
        {
            await SetLightsAsync(100, ct);
            await DriveToAsync(Station.NorthPole, job, MailStage.Departed, ct);
        }
        _track.SetFlag(false);
        _track.SetSignal(SignalAspect.Red);
        await ReportAsync(job, MailStage.Arrived, "Arrived at the North Pole", pretend);

        // 3. Wait while Santa reads the letter out loud (HQ tells us when he's done).
        if (!pretend && !_track.HasHomeSensor)
        {
            await ReportAsync(job, MailStage.Home, "Parked at the North Pole");
            return;
        }

        if (job.WaitForSanta)
        {
            TaskCompletionSource santaDone;
            lock (_returnLock)
            {
                santaDone = _santaFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            await Task.WhenAny(santaDone.Task, Task.Delay(TimeSpan.FromSeconds(_o.Run.MaxWaitAtNorthPoleSeconds), ct));
            ct.ThrowIfCancellationRequested(); // WhenAny doesn't throw: a Stop while Santa reads ends the run here
        }
        else
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        // 4. Home to the mailbox, ready for the next letter.
        _track.SetSignal(SignalAspect.Green);
        if (pretend)
        {
            await PretendLegAsync(job, MailStage.Returning, ct);
            _track.SetSignal(SignalAspect.Red);
            await ReportAsync(job, MailStage.Home, "Back at the mailbox", pretend);
            return;
        }
        await DriveToAsync(Station.Home, job, MailStage.Returning, ct);
        _track.SetSignal(SignalAspect.Red);
        await SetLightsAsync(30, ct);
        await ReportAsync(job, MailStage.Home, "Back at the mailbox");
    }

    /// <summary>
    /// A pretend run's leg: the same report and the same wait for HQ's go-ahead (a second into the train's sound) as a
    /// real one, then a few seconds with the sound playing, while the train stays where it is.
    /// </summary>
    async Task PretendLegAsync(MailDispatch job, MailStage stage, CancellationToken ct)
    {
        TaskCompletionSource goAhead;
        lock (_returnLock)
        {
            goAhead = _goAhead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await ReportAsync(job, stage, stage == MailStage.Departed ? "Choo choo! Heading north" : "Heading home", pretend: true);
        await Task.WhenAny(goAhead.Task, Task.Delay(TimeSpan.FromSeconds(_o.Run.MaxWaitForGoAheadSeconds), ct));
        ct.ThrowIfCancellationRequested(); // WhenAny doesn't throw: a Stop before the "wheels turn" ends the run here
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_o.Run.PretendLegSeconds, 1, 60)), ct);
    }

    /// <summary>
    /// One leg: off at the run speed (or <paramref name="speed"/>), until the station's sensor sees the train within the
    /// arrival timeout (or <paramref name="timeoutSeconds"/>), then ease in and brake.
    /// </summary>
    async Task DriveToAsync(Station station, MailDispatch job, MailStage stage, CancellationToken ct,
        int? speed = null, double? timeoutSeconds = null)
    {
        var cruise = speed ?? _runSpeed;
        var timeoutAfter = timeoutSeconds ?? _o.Run.ArrivalTimeoutSeconds;
        // HQ starts the train's sound as this report arrives, once the speakers are free, and says go a moment
        // into it: the engine getting up steam. Only then do the wheels turn. Ready before the report, as HQ may answer
        // at once.
        TaskCompletionSource goAhead;
        lock (_returnLock)
        {
            goAhead = _goAhead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await ReportAsync(job, stage, stage == MailStage.Fetching ? "Coming to the mailbox for the letter"
            : station == Station.NorthPole ? "Choo choo! Heading north" : "Heading home");
        await Task.WhenAny(goAhead.Task, Task.Delay(TimeSpan.FromSeconds(_o.Run.MaxWaitForGoAheadSeconds), ct));
        ct.ThrowIfCancellationRequested(); // WhenAny doesn't throw: a Stop before the wheels turn ends the run here
        _position.Position = TrainPosition.Unknown; // between stations until the sensor says otherwise
        await SetSpeedAsync(cruise, ct);
        _track.NotifyTrainMoving(station);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutAfter));
        try
        {
            await _track.WaitForTrainAsync(station, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The train didn't reach {station} in {timeoutAfter:0}s (derailed? sensor blocked?)");
        }

        // Sensor sits a little before the platform: ease in, then brake.
        await SetSpeedAsync(Math.Min(_o.Train.ApproachSpeed, cruise), ct);
        await Task.Delay(350, ct);
        await _train.BrakeAsync(ct);
        SetSpeedField(0);
        _position.Position = station == Station.NorthPole ? TrainPosition.NorthPole : TrainPosition.Home;
    }

    /// <summary>The only way the motor gets power. Caps the speed whatever was asked.</summary>
    async Task SetSpeedAsync(int requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // a stopped run never starts the motor again
        var max = Math.Clamp(_o.Train.MaxSpeed, 0, 100);
        var speed = Math.Clamp(requested, -max, max);
        if (speed != requested) _log.LogWarning("Speed {Requested} capped to {Speed}", requested, speed);
        await _train.SetPowerAsync(speed, ct);
        SetSpeedField(speed);
    }

    /// <summary>Every change of speed goes through here, so the battery knows how long the train has stood still.</summary>
    void SetSpeedField(int speed)
    {
        if (speed != 0 || _speed != 0) Volatile.Write(ref _stillSince, Environment.TickCount64);
        _speed = speed;
        Active();
    }

    /// <summary>Standing still long enough for the batteries to recover from the motor's load.</summary>
    bool Resting => _speed == 0 && Environment.TickCount64 - Volatile.Read(ref _stillSince) >= BatterySettles.TotalMilliseconds;

    /// <summary>The voltage now if the train is resting, otherwise the last resting one (the hub reports it live).</summary>
    double? RestingVolts()
    {
        if (Resting) _restingVolts = _train.BatteryVolts ?? _restingVolts;
        return _restingVolts ?? _train.BatteryVolts;
    }

    async Task SafeBrakeAsync()
    {
        if (!_train.IsConnected)
        {
            SetSpeedField(0); // no hub to send the brake to (after Disconnect, Stop is a no-op)
            return;
        }
        try
        {
            await _train.BrakeAsync(CancellationToken.None);
            SetSpeedField(0);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not brake: is the hub still connected?");
        }
    }

    async Task BlinkLightsAsync(int times, CancellationToken ct)
    {
        for (var i = 0; i < times; i++)
        {
            await SetLightsAsync(100, ct);
            await Task.Delay(250, ct);
            await SetLightsAsync(0, ct);
            await Task.Delay(250, ct);
        }
    }

    /// <summary>
    /// How the log names a run: a letter's writer by the tag HQ sent (never by name), else what the run is. The station
    /// board still shows the first name.
    /// </summary>
    static string Who(MailDispatch job) =>
        job.Cipher ?? (job.Reset ? "Reset train" : job.Trip != IdleTrip.None ? "a spin" : !job.WaitForSanta ? "a test run"
            : job.ChildTag ?? "a letter");

    Task ReportAsync(MailDispatch job, MailStage stage, string? detail, bool pretend = false)
    {
        // A stage's words may name the letter's writer ("Loading ...'s letter"): HQ gets them, the log the tag.
        var logged = detail is not null && job.ChildName is { Length: > 0 } name
            ? detail.Replace(name, Who(job), StringComparison.Ordinal) : detail;
        _log.LogInformation(pretend ? "{Stage}: {Detail} (pretend)" : "{Stage}: {Detail}", stage, logged);
        _board.Show(job, stage);
        return _mqtt.PublishAsync(Topics.Progress, new MailProgress(job.WishId, stage, detail, DateTimeOffset.Now, pretend));
    }

    /// <summary>
    /// While listening, looks for the hub whenever it isn't connected: 60 s searches with 5 s pauses, cut short by
    /// Connect or a dropped hub. That's all day, the standby included, so the hub's green button connects it within
    /// seconds. After Disconnect, and in sleep mode, it only waits for Connect or the morning, unless sleep mode keeps the
    /// train connected: then it brings a dropped hub back in the night too, with the night's lights.
    /// </summary>
    async Task KeepTrainConnectedAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = Volatile.Read(ref _lookAfter) - Environment.TickCount64;
            if (wait > 0)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(wait), ct); } // the switched-off hub goes quiet first
                catch (OperationCanceledException) { return; }
            }
            if (_listening && !_train.IsConnected)
            {
                // Searching is normal all day while the hub is off, so it's said once, then every half hour.
                var now = Environment.TickCount64;
                if (now - _lastStillLooking >= 30 * 60_000L)
                {
                    _log.LogInformation("Looking for the hub: press its green button and it connects. " +
                        "(This line comes every 30 min while it's away.)");
                    _lastStillLooking = now;
                }
                using var scan = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _scan = scan;
                try
                {
                    await _train.ConnectAsync(scan.Token);
                    if (!_listening)
                    {
                        // Disconnect came while the hub was connecting: let it go again.
                        await _train.DisconnectAsync(ct);
                    }
                    else
                    {
                        _asleep = false;
                        Active();
                        ForgetLowPower(); // a fresh connection: low power counts from now
                        // Back in the night: the night's lights, as low power's switches say.
                        await SetLightsAsync(_sleeping ? NightLights : ConnectedLights, ct);
                        await SetStatusLightAsync(!_sleeping || NightStatusLight, ct);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Disconnect while searching.
                }
                catch (TimeoutException) when (!ct.IsCancellationRequested)
                {
                    // Nobody has pressed its green button yet: search again after the pause.
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogWarning("Train not reachable yet ({Message}). Still looking", ex.Message);
                }
                finally
                {
                    _scan = null;
                }
                if (_train.IsConnected) _lastStillLooking = long.MinValue / 2; // say it again next time it's away
                await PublishStateQuietlyAsync();
            }
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    async Task PublishStateLoopAsync(CancellationToken ct)
    {
        var period = TimeSpan.FromSeconds(_o.Run.StatePublishSeconds);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SleepIfIdleAsync();
                await LowPowerIfIdleAsync();
                if (_train.IsConnected && _currentWish is null && Resting) await _train.RefreshBatteryAsync(ct);
                await PublishStateAsync();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogDebug(ex, "State publish failed");
            }
            try { await Task.Delay(period, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The headlights' brightness once the hub connects, and when a kept train wakes in the morning.</summary>
    const int ConnectedLights = 30;

    /// <summary>The headlights to <paramref name="brightness"/> (0 to 100), remembered for the dashboard's lights switch.</summary>
    Task SetLightsAsync(int brightness, CancellationToken ct)
    {
        _lights = brightness;
        return _train.SetLightAsync(brightness, ct);
    }

    /// <summary>The light on the hub itself, white or off, remembered for the dashboard (the hub can't say).</summary>
    Task SetStatusLightAsync(bool on, CancellationToken ct)
    {
        _statusLight = on ? 1 : 0;
        return _train.SetStatusLightAsync(on, ct);
    }

    Task PublishStateAsync() => _mqtt.PublishAsync(Topics.TrainState, new TrainState(
        _train.IsConnected, _train.BatteryPercent, _speed, _currentWish is not null, _train.Mode, _track.Mode, DateTimeOffset.Now,
        Math.Clamp(_o.Train.MaxSpeed, 0, 100), RestingVolts(), _train.ConnectedSince, _o.Train.LowBatteryPercent,
        _listening, _idleMinutes, SleepAt(), _asleep, _dryRun.DryRun, _currentWish is not null && _testRun, _driving,
        _currentWish is not null && _resetting, _runSpeed, _position.Position, _resetSpeed, _currentWish is not null && _idleTrip,
        _sleeping, _train.IsConnected && _lights >= 0 ? _lights : null, _lowPowerMinutes, LowPowerAt(),
        _train.IsConnected && _lowPower ? _lowPowerSince : null, _train.IsConnected && _statusLight >= 0 ? _statusLight == 1 : null),
        retain: true);

    async Task PublishStateQuietlyAsync()
    {
        try { await PublishStateAsync(); }
        catch (Exception ex) { _log.LogDebug(ex, "State publish failed"); } // the next regular publish catches up
    }
}
