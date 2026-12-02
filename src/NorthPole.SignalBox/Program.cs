using NorthPole.Contracts;
using NorthPole.Messaging;
using NorthPole.SignalBox;

// "bench ..." tests one trackside part at a time instead of starting the signal box (see Bench.cs).
if (args.Length > 0 && args[0] == "bench")
{
    Environment.ExitCode = await Bench.RunAsync(args[1..]);
    return;
}

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<SignalBoxOptions>(builder.Configuration.GetSection("SignalBox"));
var options = builder.Configuration.GetSection("SignalBox").Get<SignalBoxOptions>() ?? new();

builder.Services.AddNorthPoleMessaging(link =>
{
    link.Host = options.Mqtt.Host;
    link.Port = options.Mqtt.Port;
    link.ClientId = options.Mqtt.ClientId;
    link.Username = options.Mqtt.Username;
    link.Password = options.Mqtt.Password;
    // If the signal box stops or loses power, the broker tells everyone the train is offline.
    link.WillTopic = Topics.TrainState;
    link.WillPayload = NorthPoleJson.Serialize(new TrainState(false, null, 0, false, "Offline", "Offline", DateTimeOffset.Now));
});

// The real train from the settings, and a pretend one for the dashboard's dry run; DryRunTrain drives whichever is in use.
if (options.Train.Mode == TrainMode.BlueZ)
    builder.Services.AddKeyedSingleton<ITrain, BlueZTrain>("real");
else if (options.Train.Mode == TrainMode.PoweredUp)
    builder.Services.AddKeyedSingleton<ITrain, PoweredUpTrain>("real");
else
    builder.Services.AddKeyedSingleton<ITrain, SimulatedTrain>("real");
builder.Services.AddKeyedSingleton<ITrain, SimulatedTrain>("pretend");
builder.Services.AddSingleton(sp => new DryRunTrain(
    sp.GetRequiredKeyedService<ITrain>("real"), sp.GetRequiredKeyedService<ITrain>("pretend"),
    sp.GetRequiredService<ILogger<DryRunTrain>>()));
builder.Services.AddSingleton<ITrain>(sp => sp.GetRequiredService<DryRunTrain>());

if (options.Trackside.Mode == TracksideMode.Gpio)
    builder.Services.AddSingleton<ITrackside, GpioTrackside>();
else
    builder.Services.AddSingleton<ITrackside, SimulatedTrackside>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TrainPositionStore>();
builder.Services.AddSingleton<StationBoard>();
if (options.Trackside.Board.Enabled)
{
    if (options.Trackside.Mode == TracksideMode.Gpio)
        builder.Services.AddSingleton<IBoardDisplay, LcdBoardDisplay>();
    else
        builder.Services.AddSingleton<IBoardDisplay, SimulatedBoardDisplay>();
    builder.Services.AddHostedService<StationBoardService>();
}

builder.Services.AddHostedService<MailRunService>();

var host = builder.Build();
host.Services.GetRequiredService<ILogger<Program>>().LogInformation(
    "Signal box starting: train={Train}, trackside={Track}, broker={Host}:{Port}",
    options.Train.Mode, options.Trackside.Mode, options.Mqtt.Host, options.Mqtt.Port);
await host.RunAsync();
