using System.Text.Json;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Messaging;

namespace NorthPole.Hq.Mail;

/// <summary>
/// The train's settings from the dashboard's dials, kept in the data directory: how long it waits with nothing happening
/// before it sleeps (0 never), the run speed letters and test runs go at, and the reset speed Reset train and the fetch
/// before a letter go back to the mailbox at. They go to the signal box as a retained message, so the signal box has them
/// from every start.
/// </summary>
public sealed class StandbySettings(IOptions<HqOptions> options, MqttLink mqtt, SleepMode sleep, ILogger<StandbySettings> log)
    : BackgroundService
{
    public const int MostMinutes = 30;
    const int DefaultMinutes = 5;

    /// <summary>The run speed until the dial says otherwise, and what Reset train puts it back to.</summary>
    public const int DefaultRunSpeed = 50;
    public const int SlowestRunSpeed = 5;
    public const int FastestRunSpeed = 100; // the signal box caps it again at its MaxSpeed

    /// <summary>The reset speed until its dial says otherwise, and what Reset train puts it back to.</summary>
    public const int DefaultResetSpeed = 50;

    readonly string _file = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "standby.json");
    readonly PresentsOn _presentsOn = options.Value.PresentsOn;
    readonly Lock _lock = new();
    Saved? _saved;

    Saved Current
    {
        get
        {
            lock (_lock) return _saved ??= Load();
        }
    }

    public int TrainIdleMinutes => Current.TrainIdleMinutes;

    public int RunSpeed => Current.RunSpeed ?? DefaultRunSpeed;

    public Task SetRunSpeedAsync(int speed)
    {
        Save(Current with { RunSpeed = Math.Clamp(speed, SlowestRunSpeed, FastestRunSpeed) });
        log.LogInformation("Run speed set from the dashboard: {Speed}", RunSpeed);
        return PublishTrainAsync();
    }

    public int ResetSpeed => Current.ResetSpeed ?? DefaultResetSpeed;

    public Task SetResetSpeedAsync(int speed)
    {
        Save(Current with { ResetSpeed = Math.Clamp(speed, SlowestRunSpeed, FastestRunSpeed) });
        log.LogInformation("Reset speed set from the dashboard: {Speed}", ResetSpeed);
        return PublishTrainAsync();
    }

    /// <summary>
    /// Reset train: the run speed and the reset speed both go back to their defaults, before the command goes, so the
    /// trip back to the mailbox already goes at the default reset speed.
    /// </summary>
    public Task ResetSpeedsAsync()
    {
        Save(Current with { RunSpeed = DefaultRunSpeed, ResetSpeed = DefaultResetSpeed });
        log.LogInformation("Reset train: run speed back to {Run}, reset speed back to {Reset}", RunSpeed, ResetSpeed);
        return PublishTrainAsync();
    }

    /// <summary>The "Listen for the train" switch: on unless an elf or the train driver switched it off.</summary>
    public bool Listen => Current.Listen ?? true;

    /// <summary>
    /// The switch, from the dashboard or the train driver's page (their Connect and Disconnect): kept here, so it holds
    /// through restarts and sleep mode, and handed to the signal box with the rest of the train's settings.
    /// </summary>
    public Task SetListenAsync(bool on)
    {
        Save(Current with { Listen = on });
        log.LogInformation(on ? "Listen for the train switched on: the signal box looks for the hub"
            : "Listen for the train switched off: the signal box lets the hub go and stops looking");
        return PublishTrainAsync();
    }

    public Task SetTrainAsync(int minutes)
    {
        Save(Current with { TrainIdleMinutes = Math.Clamp(minutes, 0, MostMinutes) });
        log.LogInformation("Train standby set from the dashboard: {Minutes} min (0 never)", TrainIdleMinutes);
        return PublishTrainAsync();
    }

    /// <summary>The low power dial until it's moved: 3 minutes with the train standing and nothing happening.</summary>
    public const int DefaultLowPowerMinutes = 3;

    /// <summary>Low power: how long the train stands with nothing happening before its lights go off (0 never).</summary>
    public int LowPowerMinutes => Current.LowPowerMinutes ?? DefaultLowPowerMinutes;

    /// <summary>Low power switches the headlights off: on until an elf switches it off.</summary>
    public bool LowPowerHeadlights => Current.LowPowerHeadlights ?? true;

    /// <summary>Low power switches the light on the hub itself off: on until an elf switches it off.</summary>
    public bool LowPowerStatusLight => Current.LowPowerStatusLight ?? true;

    /// <summary>The low power dial and its two switches, from the dashboard: each one only when it's given.</summary>
    public Task SetLowPowerAsync(int? minutes, bool? headlights, bool? statusLight)
    {
        Save(Current with
        {
            LowPowerMinutes = minutes is { } m ? Math.Clamp(m, 0, MostMinutes) : Current.LowPowerMinutes,
            LowPowerHeadlights = headlights ?? Current.LowPowerHeadlights,
            LowPowerStatusLight = statusLight ?? Current.LowPowerStatusLight,
        });
        log.LogInformation("Low power set from the dashboard: after {Minutes} min (0 never), headlights {Headlights}, status light {StatusLight}",
            LowPowerMinutes, LowPowerHeadlights ? "off" : "left on", LowPowerStatusLight ? "off" : "left on");
        return PublishTrainAsync();
    }

    /// <summary>Hands the signal box the train's standby time whenever HQ connects to the broker.</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        mqtt.ConnectionChanged += connected => { if (connected) _ = PublishTrainAsync(); };
        sleep.Updated += () => { _ = PublishTrainAsync(); }; // sleep mode and its wake time (or 24h) go to the signal box with the rest
        return mqtt.IsConnected ? PublishTrainAsync() : Task.CompletedTask;
    }

    // With the day the presents are opened, so the station board counts down to it, and sleep mode with its wake time. A
    // 24h sleep has no wake time: it sends SleepAllDay instead, so a signal box that doesn't know it yet says "Back tomorrow".
    Task PublishTrainAsync() => mqtt.PublishAsync(Topics.TrainSettings,
        new TrainSettings(TrainIdleMinutes, RunSpeed, _presentsOn, ResetSpeed, sleep.Asleep, sleep.Asleep ? sleep.WakesAt : null, Listen,
            sleep.KeepTrain, LowPowerMinutes, LowPowerHeadlights, LowPowerStatusLight, SleepAllDay: sleep.Asleep && sleep.AllDay),
        retain: true);

    Saved Load()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read the standby times from {File} ({Message}); using {Minutes} min", _file, ex.Message, DefaultMinutes);
        }
        return new Saved(DefaultMinutes);
    }

    void Save(Saved saved)
    {
        lock (_lock)
        {
            _saved = saved;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(saved));
        }
    }

    sealed record Saved(int TrainIdleMinutes, int? RunSpeed = null, int? ResetSpeed = null, bool? Listen = null,
        int? LowPowerMinutes = null, bool? LowPowerHeadlights = null, bool? LowPowerStatusLight = null);
}
