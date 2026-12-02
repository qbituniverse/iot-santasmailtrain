namespace NorthPole.SignalBox;

/// <summary>
/// The train the signal box drives: the real one from the settings, or, during a dry run, a pretend one. The station
/// at the mailbox stays real either way, so a dry run moves the real flag, signal and station board, and waits for the
/// real sensors, which a grown-up plays by hand: a hand in front of the North Pole sensor, then the magnet at the
/// mailbox contact for home. Every start begins with the real train.
/// </summary>
public sealed class DryRunTrain : ITrain
{
    readonly ITrain _real;
    readonly ITrain _pretend;
    readonly ILogger<DryRunTrain> _log;
    volatile ITrain _active;

    public DryRunTrain(ITrain real, ITrain pretend, ILogger<DryRunTrain> log)
    {
        (_real, _pretend, _log, _active) = (real, pretend, log, real);
        // Only the train in use speaks for the train: the one put aside going quiet is no news.
        real.StatusChanged += () => { if (_active == real) StatusChanged?.Invoke(); };
        pretend.StatusChanged += () => { if (_active == pretend) StatusChanged?.Invoke(); };
    }

    public bool DryRun => _active == _pretend;

    public bool IsConnected => _active.IsConnected;
    public int? BatteryPercent => _active.BatteryPercent;
    public double? BatteryVolts => _active.BatteryVolts;
    public DateTimeOffset? ConnectedSince => _active.ConnectedSince;
    public string Mode => _active.Mode;
    public event Action? StatusChanged;

    public async Task ConnectAsync(CancellationToken ct)
    {
        var train = _active;
        await train.ConnectAsync(ct);
        if (train == _active) return;

        // The dry run started or stopped while this one was connecting: let it go, and look for the other one.
        await train.DisconnectAsync(CancellationToken.None);
        throw new OperationCanceledException("The dry run changed while the train was connecting");
    }

    public Task SetPowerAsync(int power, CancellationToken ct) => _active.SetPowerAsync(power, ct);
    public Task BrakeAsync(CancellationToken ct) => _active.BrakeAsync(ct);
    public Task SetLightAsync(int brightness, CancellationToken ct) => _active.SetLightAsync(brightness, ct);
    public Task SetStatusLightAsync(bool on, CancellationToken ct) => _active.SetStatusLightAsync(on, ct);
    public Task RefreshBatteryAsync(CancellationToken ct) => _active.RefreshBatteryAsync(ct);
    public Task DisconnectAsync(CancellationToken ct) => _active.DisconnectAsync(ct);
    public Task SwitchOffAsync(CancellationToken ct) => _active.SwitchOffAsync(ct);

    /// <summary>The real train's radio, whichever train is in use: the pretend one has none.</summary>
    public Task SetRadioAsync(bool on, CancellationToken ct) => _real.SetRadioAsync(on, ct);

    /// <summary>
    /// Starts or stops the dry run: the train in use is let go, and the other one is used from now on. The caller
    /// brakes first and makes sure no mail run is going, then looks for the new train.
    /// </summary>
    public async Task SwitchAsync(bool dryRun, CancellationToken ct)
    {
        var from = _active;
        var to = dryRun ? _pretend : _real;
        if (from == to) return;
        _active = to;
        if (!from.IsConnected) return;
        try
        {
            await from.DisconnectAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("The {Mode} train didn't let go cleanly ({Message})", from.Mode, ex.Message);
        }
    }
}
