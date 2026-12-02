using Linux.Bluetooth;
using Linux.Bluetooth.Extensions;
using Microsoft.Extensions.Options;
using SharpBrick.PoweredUp;
using SharpBrick.PoweredUp.Protocol;
using SharpBrick.PoweredUp.Protocol.Messages;
using BlueZDevice = Linux.Bluetooth.Device;

namespace NorthPole.SignalBox;

/// <summary>The locomotive. Power is -100..100 (negative = reverse), light is 0..100.</summary>
public interface ITrain
{
    bool IsConnected { get; }
    int? BatteryPercent { get; }
    double? BatteryVolts { get; }
    DateTimeOffset? ConnectedSince { get; }
    string Mode { get; }

    /// <summary>The hub dropped, or its battery reading changed: worth telling HQ straight away.</summary>
    event Action? StatusChanged;

    Task ConnectAsync(CancellationToken ct);
    Task SetPowerAsync(int power, CancellationToken ct);
    Task BrakeAsync(CancellationToken ct);
    Task SetLightAsync(int brightness, CancellationToken ct);

    /// <summary>
    /// The light on the hub itself: white (as it shows when connected) or off, which saves about 3 mA. Low power and the
    /// night switch it off; a new connection sets it again.
    /// </summary>
    Task SetStatusLightAsync(bool on, CancellationToken ct);

    Task RefreshBatteryAsync(CancellationToken ct);

    /// <summary>Lets the hub go on purpose. Its light flashes again, and it can be connected again while it does.</summary>
    Task DisconnectAsync(CancellationToken ct);

    /// <summary>
    /// Switches the hub off, as holding its green button does: its light goes out and it stops calling, so it comes back
    /// only when someone presses the button. The standby uses it, so the signal box can keep looking meanwhile.
    /// </summary>
    Task SwitchOffAsync(CancellationToken ct);

    /// <summary>Sleep mode: switches the Bluetooth radio off, or back on. Never throws.</summary>
    Task SetRadioAsync(bool on, CancellationToken ct);
}

/// <summary>
/// Real LEGO Powered Up hub (88009, built into the 60337 locomotive) via SharpBrick.PoweredUp.
/// On Linux SharpBrick talks Bluetooth through a BlueGiga BLED112 USB dongle (the Pi's built-in radio is not supported by
/// the library; for that, use <see cref="BlueZTrain"/>).
/// We send raw LWP "StartPower" commands: on the motor port that is speed, on the light port it is brightness.
/// </summary>
public sealed class PoweredUpTrain(IOptions<SignalBoxOptions> options, ILoggerFactory loggerFactory, ILogger<PoweredUpTrain> log)
    : ITrain, IAsyncDisposable
{
    const sbyte BrakePower = 127; // LWP: 127 = brake, 0 = float

    readonly TrainOptions _o = options.Value.Train;
    ServiceProvider? _services;
    TwoPortHub? _hub;
    DateTimeOffset _since;

    public bool IsConnected => _hub?.IsConnected == true;
    public int? BatteryPercent { get; private set; }
    public double? BatteryVolts => null; // not read through SharpBrick
    public DateTimeOffset? ConnectedSince => IsConnected ? _since : null;
    public string Mode => "PoweredUp";
    public event Action? StatusChanged;

    public async Task ConnectAsync(CancellationToken ct)
    {
        _services ??= new ServiceCollection()
            .AddSingleton(loggerFactory)
            .AddLogging()
            .AddPoweredUp()
            .AddBlueGigaBLEBluetooth(o =>
            {
                o.COMPortName = _o.BlueGigaPort;
                o.TraceDebug = false;
            })
            .BuildServiceProvider();

        var host = _services.GetRequiredService<PoweredUpHost>();
        log.LogDebug("Searching for the LEGO hub for 60 s"); // the signal box says it itself, every half hour

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        _hub = await host.DiscoverAsync<TwoPortHub>(timeout.Token);
        await _hub.ConnectAsync();
        _since = DateTimeOffset.Now;
        await RefreshBatteryAsync(ct);
        log.LogInformation("Connected to hub {Name}, battery {Battery}%", _hub.AdvertisingName, BatteryPercent);
    }

    public Task SetPowerAsync(int power, CancellationToken ct)
    {
        var p = Math.Clamp(power, -100, 100);
        if (_o.ReverseDirection) p = -p;
        return SendAsync(_o.MotorPort, (sbyte)p);
    }

    public Task BrakeAsync(CancellationToken ct) => SendAsync(_o.MotorPort, BrakePower);

    public Task SetLightAsync(int brightness, CancellationToken ct) =>
        SendAsync(_o.LightPort, (sbyte)Math.Clamp(brightness, 0, 100));

    // StartPower is WriteDirectModeData in mode 0, which on the status light's port is its colour.
    public Task SetStatusLightAsync(bool on, CancellationToken ct) =>
        SendAsync(LegoWireless.StatusLightPort, (sbyte)(on ? LegoWireless.StatusLightWhite : LegoWireless.StatusLightOff));

    public async Task RefreshBatteryAsync(CancellationToken ct)
    {
        if (_hub is null) return;
        await _hub.RequestHubPropertySingleUpdate(HubProperty.BatteryVoltage);
        await Task.Delay(200, ct); // the reply arrives asynchronously and updates the property
        var before = BatteryPercent;
        BatteryPercent = _hub.BatteryVoltageInPercent;
        if (before is not null && BatteryPercent != before)
        {
            log.LogInformation("Hub battery {Battery}% (was {Before}%)", BatteryPercent, before);
            StatusChanged?.Invoke();
        }
    }

    async Task SendAsync(byte port, sbyte power)
    {
        if (_hub?.Protocol is not { } protocol)
            throw new InvalidOperationException("LEGO hub is not connected");

        try
        {
            await protocol.SendPortOutputCommandAsync(new PortOutputCommandStartPowerMessage(
                port,
                PortOutputCommandStartupInformation.ExecuteImmediately,
                PortOutputCommandCompletionInformation.CommandFeedback,
                power)
            {
                HubId = 0,
            });
        }
        catch
        {
            _hub = null; // hub switched off or out of range: the signal box will reconnect
            throw;
        }
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (_hub is not { } hub) return;
        _hub = null;
        await hub.DisconnectAsync();
        log.LogInformation("Let the hub go");
    }

    public async Task SwitchOffAsync(CancellationToken ct)
    {
        if (_hub is not { } hub) return;
        _hub = null;
        await hub.SwitchOffAsync();
        log.LogInformation("Switched the hub off");
    }

    /// <summary>The BLED112 dongle has no switch to reach from here: it stays on, idle, while nothing talks to it.</summary>
    public Task SetRadioAsync(bool on, CancellationToken ct) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_hub is not null)
            {
                await SendAsync(_o.MotorPort, BrakePower);
                await _hub.DisconnectAsync();
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Hub did not disconnect cleanly");
        }
        if (_services is not null) await _services.DisposeAsync();
    }
}

/// <summary>
/// The same hub through Linux's own Bluetooth stack (BlueZ, over D-Bus with Linux.Bluetooth), so the Pi's built-in
/// radio or any standard USB Bluetooth adapter will do: no BLED112 needed. It speaks the LEGO Wireless Protocol itself,
/// sending the same bytes SharpBrick sends in <see cref="PoweredUpTrain"/> (see <see cref="LegoWireless"/>).
/// </summary>
public sealed class BlueZTrain(IOptions<SignalBoxOptions> options, ILogger<BlueZTrain> log) : ITrain, IAsyncDisposable
{
    const sbyte BrakePower = 127; // LWP: 127 = brake, 0 = float
    static readonly TimeSpan MostWriteWait = TimeSpan.FromSeconds(5); // a confirmed write takes a few milliseconds

    readonly TrainOptions _o = options.Value.Train;
    readonly SemaphoreSlim _writing = new(1, 1);
    BlueZDevice? _device;
    GattCharacteristic? _lwp;
    volatile bool _connected;
    DateTimeOffset _since;
    double? _volts;

    public bool IsConnected => _connected;
    public int? BatteryPercent { get; private set; }
    public double? BatteryVolts => _connected ? _volts : null;
    public DateTimeOffset? ConnectedSince => _connected ? _since : null;
    public string Mode => "BlueZ";
    public event Action? StatusChanged;

    public async Task ConnectAsync(CancellationToken ct)
    {
        Release();
        (BatteryPercent, _volts) = (null, null);
        var adapter = await BlueZManager.GetAdapterAsync(_o.BluetoothAdapter);
        // Debug: the signal box searches every minute while the hub is off and says so itself, every half hour.
        log.LogDebug("Searching for the LEGO hub on {Adapter} for 60 s", _o.BluetoothAdapter);

        var device = await FindHubAsync(adapter, ct);
        var timeout = TimeSpan.FromSeconds(15);
        await ConnectWithRetryAsync(device, ct);
        await device.WaitForPropertyValueAsync("Connected", true, timeout);
        await device.WaitForPropertyValueAsync("ServicesResolved", true, timeout);

        var service = await device.GetServiceAsync(LegoWireless.HubService)
                      ?? throw new InvalidOperationException("The hub has no LEGO Wireless Protocol service");
        var lwp = await service.GetCharacteristicAsync(LegoWireless.HubCharacteristic)
                  ?? throw new InvalidOperationException("The hub has no LEGO Wireless Protocol characteristic");

        lwp.Value += OnHubMessageAsync; // subscribing turns notifications on
        device.Disconnected += OnDisconnectedAsync;
        (_device, _lwp, _since, _connected) = (device, lwp, DateTimeOffset.Now, true);

        await RefreshBatteryAsync(ct);
        for (var i = 0; i < 10 && (BatteryPercent is null || _volts is null); i++) await Task.Delay(100, ct); // first answers
        log.LogInformation("Connected to hub {Name}, battery {Battery} ({Volts})", await device.GetAliasAsync(),
            BatteryPercent is { } b ? $"{b}%" : "not reported yet", _volts is { } v ? $"{v:0.00} V" : "voltage not reported yet");
    }

    /// <summary>
    /// BlueZ often drops the first LE connection to a hub it has only just seen (le-connection-abort-by-local), while an
    /// attempt a moment later goes through. So try three times, a second apart, before giving the hub up.
    /// </summary>
    async Task ConnectWithRetryAsync(BlueZDevice device, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await device.ConnectAsync();
                return;
            }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested)
            {
                log.LogInformation("Bluetooth connection attempt {Attempt} failed ({Problem}), trying again", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    /// <summary>Scans for an advertising LEGO two-port hub; 60 s, then the signal box tries again.</summary>
    async Task<BlueZDevice> FindHubAsync(Adapter adapter, CancellationToken ct)
    {
        var found = new TaskCompletionSource<BlueZDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task OnDeviceFoundAsync(Adapter sender, DeviceFoundEventArgs e)
        {
            try
            {
                if (LegoWireless.IsTrainHub(await e.Device.GetManufacturerDataAsync())) found.TrySetResult(e.Device);
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "Skipped a Bluetooth device"); // no manufacturer data, or it vanished mid-scan
            }
        }

        adapter.DeviceFound += OnDeviceFoundAsync;
        try
        {
            await adapter.SetDiscoveryFilterAsync(new Dictionary<string, object>
            {
                ["UUIDs"] = new[] { LegoWireless.HubService },
                ["Transport"] = "le",
            });
            await adapter.StartDiscoveryAsync();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                return await found.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("no hub seen in 60 s");
            }
        }
        finally
        {
            adapter.DeviceFound -= OnDeviceFoundAsync;
            try { await adapter.StopDiscoveryAsync(); }
            catch (Exception ex) { log.LogDebug(ex, "Bluetooth discovery was already stopped"); }
        }
    }

    public Task SetPowerAsync(int power, CancellationToken ct)
    {
        var p = Math.Clamp(power, -100, 100);
        if (_o.ReverseDirection) p = -p;
        return WriteAsync(LegoWireless.StartPower(_o.MotorPort, (sbyte)p));
    }

    public Task BrakeAsync(CancellationToken ct) => WriteAsync(LegoWireless.StartPower(_o.MotorPort, BrakePower));

    public Task SetLightAsync(int brightness, CancellationToken ct) =>
        WriteAsync(LegoWireless.StartPower(_o.LightPort, (sbyte)Math.Clamp(brightness, 0, 100)));

    public Task SetStatusLightAsync(bool on, CancellationToken ct) =>
        WriteAsync(LegoWireless.StatusLight(on));

    public async Task RefreshBatteryAsync(CancellationToken ct)
    {
        if (!_connected) return;
        // The voltage comes by itself once subscribed; ask again until the first reading arrives.
        if (_volts is null) await WriteAsync(LegoWireless.SubscribeVoltage);
        await WriteAsync(LegoWireless.RequestBattery);
        await Task.Delay(200, ct); // the replies arrive as notifications and update BatteryPercent and the voltage
    }

    Task OnHubMessageAsync(GattCharacteristic sender, GattCharacteristicValueEventArgs e)
    {
        if (LegoWireless.TryReadVolts(e.Value, out var volts))
        {
            _volts = volts;
        }
        else if (LegoWireless.TryReadBattery(e.Value, out var percent) && percent != BatteryPercent)
        {
            var before = BatteryPercent;
            BatteryPercent = percent;
            if (before is not null)
            {
                log.LogInformation("Hub battery {Battery}% (was {Before}%), {Volts}", percent, before,
                    _volts is { } v ? $"{v:0.00} V" : "voltage unknown");
                StatusChanged?.Invoke();
            }
        }
        return Task.CompletedTask;
    }

    Task OnDisconnectedAsync(BlueZDevice sender, BlueZEventArgs e)
    {
        _connected = false; // switched off or out of range: the signal box will reconnect
        log.LogWarning("The LEGO hub disconnected after {Connected}", (DateTimeOffset.Now - _since).ToString(@"h\:mm\:ss"));
        StatusChanged?.Invoke();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends one message to the hub, after any message still on its way. BlueZ takes one confirmed write at a time and
    /// refuses a second with org.bluez.Error.InProgress, while the battery check, the brake from a Stop (or several, or
    /// a run braking as it ends) and the driver's commands can all come at once. So they queue here instead.
    /// </summary>
    async Task WriteAsync(byte[] message)
    {
        if (!_connected || _lwp is null)
            throw new InvalidOperationException("LEGO hub is not connected");
        if (!await _writing.WaitAsync(MostWriteWait))
            throw new TimeoutException("The hub is still busy with an earlier message");

        try
        {
            var lwp = _lwp ?? throw new InvalidOperationException("LEGO hub is not connected"); // let go while waiting
            await lwp.WriteValueAsync(message, new Dictionary<string, object>());
        }
        catch (Exception ex) when (!IsBusy(ex)) // a busy hub is still there
        {
            var was = _connected;
            _connected = false; // hub switched off or out of range: the signal box will reconnect
            if (was) StatusChanged?.Invoke();
            throw;
        }
        finally
        {
            _writing.Release();
        }
    }

    static bool IsBusy(Exception ex) => ex is Tmds.DBus.DBusException { ErrorName: "org.bluez.Error.InProgress" };

    /// <summary>Sleep mode: the adapter's power, through BlueZ, as bluetoothctl's "power off" and "power on" do.</summary>
    public async Task SetRadioAsync(bool on, CancellationToken ct)
    {
        try
        {
            var adapter = await BlueZManager.GetAdapterAsync(_o.BluetoothAdapter);
            await adapter.SetPoweredAsync(on);
            log.LogInformation("Bluetooth radio {Adapter} {State}", _o.BluetoothAdapter, on ? "on" : "off for the night");
        }
        catch (Exception ex)
        {
            log.LogWarning("Couldn't switch the Bluetooth radio {Adapter} {State} ({Message})", _o.BluetoothAdapter,
                on ? "on" : "off", ex.Message);
        }
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (_device is not { } device) return;
        var connectedFor = DateTimeOffset.Now - _since;
        _connected = false;
        device.Disconnected -= OnDisconnectedAsync; // on purpose, not a drop
        try
        {
            await device.DisconnectAsync();
        }
        finally
        {
            Release();
        }
        log.LogInformation("Let the hub go after {Connected}", connectedFor.ToString(@"h\:mm\:ss"));
    }

    public async Task SwitchOffAsync(CancellationToken ct)
    {
        if (_device is not { } device) return;
        var connectedFor = DateTimeOffset.Now - _since;
        device.Disconnected -= OnDisconnectedAsync; // on purpose, not a drop
        try
        {
            await WriteAsync(LegoWireless.SwitchOffHub); // the hub says goodbye and drops the link itself
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("The hub didn't take the switch-off ({Message}): letting it go instead", ex.Message);
        }
        _connected = false;
        try
        {
            await device.DisconnectAsync(); // already gone, as a rule
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "The hub had already gone");
        }
        finally
        {
            Release();
        }
        log.LogInformation("Switched the hub off after {Connected}", connectedFor.ToString(@"h\:mm\:ss"));
    }

    void Release()
    {
        _connected = false;
        if (_lwp is not null)
        {
            _lwp.Value -= OnHubMessageAsync;
            _lwp.Dispose();
            _lwp = null;
        }
        if (_device is not null)
        {
            _device.Disconnected -= OnDisconnectedAsync;
            _device.Dispose();
            _device = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_connected && _device is not null)
            {
                await WriteAsync(LegoWireless.StartPower(_o.MotorPort, BrakePower));
                await _device.DisconnectAsync();
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Hub did not disconnect cleanly");
        }
        Release();
    }
}

/// <summary>
/// The few LEGO Wireless Protocol 3.0 messages the train needs, byte for byte as SharpBrick.PoweredUp encodes them.
/// Every message starts with a common header: [length, hub id 0x00, message type].
/// </summary>
public static class LegoWireless
{
    public const string HubService = "00001623-1212-efde-1623-785feabcd123";
    public const string HubCharacteristic = "00001624-1212-efde-1623-785feabcd123";

    /// <summary>Bluetooth company id of LEGO System A/S, the key of the hub's manufacturer data.</summary>
    public const ushort LegoCompanyId = 0x0397;

    /// <summary>System type of the two-port hub (88009) in set 60337, second byte of the manufacturer data.</summary>
    public const byte TwoPortHub = 0x41;

    /// <summary>Hub action 0x02, Switch Off Hub (0x01): the hub powers down, as a long press of its button does.</summary>
    public static readonly byte[] SwitchOffHub = [0x04, 0x00, 0x02, 0x01];

    /// <summary>Hub property 0x06 (battery voltage, in percent), operation 0x05 (request update).</summary>
    public static readonly byte[] RequestBattery = [0x05, 0x00, 0x01, 0x06, 0x05];

    /// <summary>
    /// Port output command 0x81: execute immediately with feedback (0x11), WriteDirectModeData (0x51) in mode 0, which is
    /// StartPower: -100..100 on a motor port, 0..100 on a light port, 127 to brake.
    /// </summary>
    public static byte[] StartPower(byte port, sbyte power) => [0x08, 0x00, 0x81, port, 0x11, 0x51, 0x00, (byte)power];

    /// <summary>
    /// The light on the hub itself, port 0x32 on the 88009. Mode 0 ("COL O") takes a colour, 0..10: 0 is off and 10 is
    /// the white it shows when connected. Measured on the 88009 (28.11.2026): white draws 3.3 mA, the other colours 1.2
    /// to 2.3 mA. It can't be read back (asking returns 0), so the signal box remembers what it set.
    /// </summary>
    public const byte StatusLightPort = 0x32;
    public const byte StatusLightOff = 0;
    public const byte StatusLightWhite = 10;

    /// <summary>WriteDirectModeData in mode 0 on the status light's port: white or off.</summary>
    public static byte[] StatusLight(bool on) => StartPower(StatusLightPort, (sbyte)(on ? StatusLightWhite : StatusLightOff));

    /// <summary>
    /// The hub's own voltage sensor, port 0x3C on the 88009. Mode 0 ("VLT L") reads 0..3893 for 0..9600 mV, as the hub
    /// itself describes the mode when asked (port mode information 0x22).
    /// </summary>
    public const byte VoltagePort = 0x3C;

    /// <summary>
    /// Port input format setup 0x41 for the voltage sensor: mode 0, report a change of 40 or more (about 0.1 V), notify on.
    /// The hub then sends port values (0x45) by itself.
    /// </summary>
    public static readonly byte[] SubscribeVoltage = [0x0A, 0x00, 0x41, VoltagePort, 0x00, 40, 0x00, 0x00, 0x00, 0x01];

    /// <summary>Port value (0x45) from the voltage sensor: [6, hub, 0x45, 0x3C, low, high].</summary>
    public static bool TryReadVolts(byte[] message, out double volts)
    {
        if (message is [_, _, 0x45, VoltagePort, var low, var high, ..])
        {
            volts = Math.Round((low | high << 8) * 9.6 / 3893, 2);
            return true;
        }
        volts = 0;
        return false;
    }

    /// <summary>Hub property update (0x01, operation 0x06) for the battery: [6, hub, 0x01, 0x06, 0x06, percent].</summary>
    public static bool TryReadBattery(byte[] message, out byte percent)
    {
        if (message is [_, _, 0x01, 0x06, 0x06, var value, ..])
        {
            percent = value;
            return true;
        }
        percent = 0;
        return false;
    }

    /// <summary>BlueZ hands over manufacturer data keyed by company id, without the id: [button, system type, ...].</summary>
    public static bool IsTrainHub(IDictionary<ushort, object> manufacturerData) =>
        manufacturerData.TryGetValue(LegoCompanyId, out var value) && value is byte[] { Length: > 1 } data && data[1] == TwoPortHub;
}

/// <summary>A pretend train for working on the laptop: logs commands and drains a pretend battery.</summary>
public sealed class SimulatedTrain(ILogger<SimulatedTrain> log) : ITrain
{
    double _battery = 100;
    DateTimeOffset _since;
    DateTimeOffset _offUntil; // switched off by the standby: as if its green button were pressed this long after

    public bool IsConnected { get; private set; }
    public int? BatteryPercent => (int)_battery;
    public double? BatteryVolts => Math.Round(6 + 3 * _battery / 100, 2); // six cells, roughly 9 V full and 6 V flat
    public DateTimeOffset? ConnectedSince => IsConnected ? _since : null;
    public string Mode => "Simulated";
    public int Power { get; private set; }
    public event Action? StatusChanged;

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (DateTimeOffset.Now < _offUntil)
        {
            // Switched off: nothing answers until "someone presses its green button", a little later.
            await Task.Delay(_offUntil - DateTimeOffset.Now, ct);
            log.LogInformation("(sim) Someone pressed the hub's green button");
        }
        log.LogInformation("(sim) Looking for the hub: it answers in 3 s, as if its green button were pressed");
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        (IsConnected, _since) = (true, DateTimeOffset.Now);
        log.LogInformation("Simulated train ready (no Bluetooth needed)");
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        IsConnected = false;
        log.LogInformation("(sim) Let the hub go");
        return Task.CompletedTask;
    }

    public Task SetRadioAsync(bool on, CancellationToken ct)
    {
        log.LogInformation("(sim) Bluetooth radio {State}", on ? "on" : "off");
        return Task.CompletedTask;
    }

    public Task SwitchOffAsync(CancellationToken ct)
    {
        IsConnected = false;
        _offUntil = DateTimeOffset.Now.AddSeconds(30);
        log.LogInformation("(sim) Switched the hub off; pretend its green button is pressed in 30 s");
        return Task.CompletedTask;
    }

    public Task SetPowerAsync(int power, CancellationToken ct)
    {
        Power = power;
        var before = BatteryPercent;
        _battery = Math.Max(0, _battery - Math.Abs(power) / 200.0);
        log.LogInformation("Train power {Power}", power);
        if (BatteryPercent != before) StatusChanged?.Invoke();
        return Task.CompletedTask;
    }

    public Task BrakeAsync(CancellationToken ct)
    {
        Power = 0;
        log.LogInformation("Train brakes");
        return Task.CompletedTask;
    }

    public Task SetLightAsync(int brightness, CancellationToken ct)
    {
        log.LogDebug("Headlights {Brightness}%", brightness);
        return Task.CompletedTask;
    }

    public Task SetStatusLightAsync(bool on, CancellationToken ct)
    {
        log.LogDebug("Status light {State}", on ? "white" : "off");
        return Task.CompletedTask;
    }

    public Task RefreshBatteryAsync(CancellationToken ct) => Task.CompletedTask;
}
