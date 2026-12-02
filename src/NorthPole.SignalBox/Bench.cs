using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;

namespace NorthPole.SignalBox;

/// <summary>
/// The bench test mode: drives one trackside part at a time through the same classes the mail run uses, so a part that
/// passes here behaves the same on the day. Run on the Pi with the signal box's own binary, with the service stopped:
///   NorthPole.SignalBox bench signal                 red, green, four swaps, off
///   NorthPole.SignalBox bench signal red|green|off [seconds]
///   NorthPole.SignalBox bench wait [seconds]         count magnet passes at the mailbox contact, signal green on each
///   NorthPole.SignalBox bench distance [seconds]     live readings from the North Pole HC-SR04
///   NorthPole.SignalBox bench flag                   the mailbox flag: down, up, down, up, down
///   NorthPole.SignalBox bench flag up|down [seconds]
///   NorthPole.SignalBox bench flag duty 0.06 [seconds]   any position, to tune FlagUpDuty and FlagDownDuty
///   NorthPole.SignalBox bench board                  a pretend mail run on the 16x2 station board, screen by screen
///   NorthPole.SignalBox bench board text "top" ["bottom"] [seconds]
///   NorthPole.SignalBox bench train                  the locomotive over Bluetooth: battery, headlights, a slow nudge
///   NorthPole.SignalBox bench train power 30 [seconds]   one motor power held (up to MaxSpeed, 60 s at most), then brake
/// It always uses the real hardware, whatever the Mode settings say: the GPIO, or for the train the Pi's own Bluetooth
/// through BlueZ. It opens only what its command needs. Wait and distance find their sensor by its Kind, at whichever
/// station the settings put it.
/// </summary>
public static class Bench
{
    public static async Task<int> RunAsync(string[] args)
    {
        var environment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var options = config.GetSection("SignalBox").Get<SignalBoxOptions>() ?? new();

        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        using var loggers = LoggerFactory.Create(b =>
        {
            b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; })
             .SetMinimumLevel(LogLevel.Information);
            // The trackside logs every detection; while a magnet is held that would repeat. The bench reports passes itself.
            if (command == "wait") b.AddFilter(typeof(GpioTrackside).FullName, LogLevel.Warning);
        });
        var log = loggers.CreateLogger("Bench");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        try
        {
            return command switch
            {
                "signal" => await SignalAsync(args[1..], options, loggers, log, stop.Token),
                "wait" => await WaitAsync(args[1..], options, loggers, log, stop.Token),
                "distance" => await DistanceAsync(args[1..], options, loggers, log, stop.Token),
                "flag" => await FlagAsync(args[1..], options, loggers, log, stop.Token),
                "board" => await BoardAsync(args[1..], options, log, stop.Token),
                "train" => await TrainAsync(args[1..], options, loggers, log, stop.Token),
                _ => Usage(log),
            };
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            log.LogInformation("Stopped");
            return 130;
        }
        catch (ArgumentException ex)
        {
            log.LogError("{Problem}", ex.Message);
            Usage(log);
            return 2;
        }
        catch (Exception ex)
        {
            log.LogError("The bench test failed: {Problem} ({Kind}). It needs the Pi's hardware: run it on the Pi, with the signal box service stopped",
                ex.Message, ex.GetType().Name);
            return 1;
        }
    }

    static int Usage(ILogger log)
    {
        log.LogInformation("Usage: NorthPole.SignalBox bench signal [red|green|off] [seconds] | bench wait [seconds] | bench distance [seconds] | bench flag [up|down [seconds] | duty 0.06 [seconds]] | bench board [text \"top\" [\"bottom\"] [seconds]] | bench train [power 30 [seconds]]");
        return 2;
    }

    /// <summary>The signal LEDs: a fixed show, or one aspect held for a while. Both end with the signal off.</summary>
    static async Task<int> SignalAsync(string[] args, SignalBoxOptions options, ILoggerFactory loggers, ILogger log, CancellationToken ct)
    {
        var o = options.Trackside;
        SignalAspect? hold = args.Length == 0 ? null : args[0].ToLowerInvariant() switch
        {
            "red" => SignalAspect.Red,
            "green" => SignalAspect.Green,
            "off" => SignalAspect.Off,
            _ => throw new ArgumentException($"Unknown signal aspect '{args[0]}': use red, green or off"),
        };
        var seconds = args.Length > 1 ? Seconds(args[1]) : 5;
        using var track = Open(options, loggers);
        if (hold is { } aspect)
        {
            log.LogInformation("Signal {Aspect} for {Seconds} s (red GPIO{Red}, green GPIO{Green})", aspect, seconds, o.RedLedPin, o.GreenLedPin);
            track.SetSignal(aspect);
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        }
        else
        {
            log.LogInformation("Signal test on red GPIO{Red} and green GPIO{Green}: red 3 s, green 3 s, four swaps, then off", o.RedLedPin, o.GreenLedPin);
            log.LogInformation("Signal red");
            track.SetSignal(SignalAspect.Red);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            log.LogInformation("Signal green");
            track.SetSignal(SignalAspect.Green);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            log.LogInformation("Four swaps");
            for (var i = 0; i < 4; i++)
            {
                track.SetSignal(SignalAspect.Red);
                await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
                track.SetSignal(SignalAspect.Green);
                await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
            }
        }
        track.SetSignal(SignalAspect.Off);
        log.LogInformation("Signal off");
        return 0;
    }

    /// <summary>
    /// Watches the station sensor that switches a pin (the magnetic contact, or an IR module) the way a mail run does,
    /// but over and over: each pass turns the signal green for two seconds, then back to red. A magnet held at the
    /// contact counts once.
    /// </summary>
    static async Task<int> WaitAsync(string[] args, SignalBoxOptions options, ILoggerFactory loggers, ILogger log, CancellationToken ct)
    {
        var seconds = args.Length > 0 ? Seconds(args[0]) : 60;
        var (station, sensor) = Find(options.Trackside, k => k is SensorKind.Magnet or SensorKind.Infrared, "a magnetic contact or an IR module");
        var magnet = sensor.Kind == SensorKind.Magnet;
        using var track = Open(options, loggers, sensor: station);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromSeconds(seconds));

        log.LogInformation("Watching the {Station} sensor ({Kind} on GPIO{Pin}) for {Seconds} s: {Cue}",
            Name(station), sensor.Kind, sensor.Pin, seconds, magnet ? "bring the magnet to the contact" : "pass your hand in front of it");
        track.SetSignal(SignalAspect.Red);
        var clock = Stopwatch.StartNew();
        var passes = 0;
        try
        {
            while (true)
            {
                var asked = clock.Elapsed;
                await track.WaitForTrainAsync(station, window.Token);
                if (passes > 0 && clock.Elapsed - asked < TimeSpan.FromMilliseconds(30))
                {
                    // It answered at once: the magnet or hand from the last pass is still there.
                    await Task.Delay(TimeSpan.FromMilliseconds(100), window.Token);
                    continue;
                }
                passes++;
                log.LogInformation("Pass {Pass} at {At:0.0} s: signal green", passes, clock.Elapsed.TotalSeconds);
                track.SetSignal(SignalAspect.Green);
                await Task.Delay(TimeSpan.FromSeconds(2), window.Token);
                track.SetSignal(SignalAspect.Red);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The watch window ended.
        }
        track.SetSignal(SignalAspect.Off);
        if (passes == 0 && magnet)
            log.LogWarning("No magnet seen in {Seconds} s. Bring it within about 1.5 cm, along the contact; touching its two wires together counts too", seconds);
        else if (passes == 0)
            log.LogWarning("Nothing seen in {Seconds} s. Pass your hand a few centimetres in front of the module, and check its power", seconds);
        else
            log.LogInformation("Done: {Passes} pass(es) in {Seconds} s", passes, seconds);
        return passes > 0 ? 0 : 1;
    }

    /// <summary>
    /// The HC-SR04 on its own, through the same UltrasonicSensor the mail run uses: four readings a second, each marked
    /// when it's close enough to count as the train (its DetectWithinCm), then a summary. The signal shows it as it
    /// happens: red while nothing is near, so bring a hand closer; green while something is.
    /// </summary>
    static async Task<int> DistanceAsync(string[] args, SignalBoxOptions options, ILoggerFactory loggers, ILogger log, CancellationToken ct)
    {
        var seconds = args.Length > 0 ? Seconds(args[0]) : 60;
        var (station, o) = Find(options.Trackside, k => k == SensorKind.Ultrasonic, "an HC-SR04 (Ultrasonic)");
        using var gpio = PiGpio.Open();
        var sensor = new UltrasonicSensor(gpio, o);
        using var track = Open(options, loggers); // the signal, as the cue; Open leaves the station sensors to us
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromSeconds(seconds));

        log.LogInformation("{Station} HC-SR04, Trig on GPIO{Trig} and Echo on GPIO{Echo}: readings for {Seconds} s. Closer than {Near} cm counts as the train",
            Name(station, capital: true), o.TriggerPin, o.Pin, seconds, o.DetectWithinCm);
        log.LogInformation("Signal red: bring your hand closer. It turns green while something is within {Near} cm", o.DetectWithinCm);
        track.SetSignal(SignalAspect.Red);
        int readings = 0, near = 0, silent = 0;
        double min = double.MaxValue, max = 0;
        try
        {
            while (true)
            {
                if (sensor.MeasureCm() is { } cm)
                {
                    readings++;
                    min = Math.Min(min, cm);
                    max = Math.Max(max, cm);
                    if (cm < o.DetectWithinCm) near++;
                    log.LogInformation(cm < o.DetectWithinCm ? "{Cm,6:0.0} cm   train" : "{Cm,6:0.0} cm", cm);
                    track.SetSignal(cm < o.DetectWithinCm ? SignalAspect.Green : SignalAspect.Red);
                }
                else
                {
                    silent++;
                    log.LogInformation("    no echo");
                    track.SetSignal(SignalAspect.Red);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250), window.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The window ended.
        }
        if (readings == 0)
        {
            log.LogWarning("No echo at all in {Seconds} s. Check the Trig wire, the Echo divider, and the sensor's 5 V and ground", seconds);
            return 1;
        }
        log.LogInformation("Done: {Readings} readings from {Min:0.0} to {Max:0.0} cm, {Near} close enough to count as the train, {Silent} with no echo",
            readings, min, max, near, silent);
        return 0;
    }

    /// <summary>
    /// The mailbox flag's SG90 on GPIO18's hardware PWM, moved by GpioTrackside.SetFlag as on a mail run: a short show of
    /// down and up, one position held, or any duty cycle held, to find the right FlagUpDuty and FlagDownDuty.
    /// Each ends with the flag down. The green light shows each move, for as long as the servo takes to travel.
    /// </summary>
    static async Task<int> FlagAsync(string[] args, SignalBoxOptions options, ILoggerFactory loggers, ILogger log, CancellationToken ct)
    {
        var o = options.Trackside;
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "show";
        double? duty = null;
        var seconds = 3.0;
        switch (mode)
        {
            case "show":
                break;
            case "up" or "down":
                seconds = args.Length > 1 ? Seconds(args[1]) : seconds;
                break;
            case "duty":
                duty = args.Length > 1 ? Duty(args[1]) : throw new ArgumentException("Give a duty cycle to hold, for example: bench flag duty 0.06");
                seconds = args.Length > 2 ? Seconds(args[2]) : seconds;
                break;
            default:
                throw new ArgumentException($"Unknown flag command '{args[0]}': use up, down or duty");
        }

        using var track = Open(options, loggers, servo: true);
        if (!track.HasFlag)
        {
            log.LogError("No PWM for the flag servo. Add 'dtoverlay=pwm,pin=18,func=2' to /boot/firmware/config.txt and reboot");
            return 1;
        }
        log.LogInformation("Flag servo on GPIO18: down is duty {Down:0.000} ({DownMs:0.00} ms), up is {Up:0.000} ({UpMs:0.00} ms)",
            o.FlagDownDuty, o.FlagDownDuty * 20, o.FlagUpDuty, o.FlagUpDuty * 20);

        // Opening the trackside lights red; the flag test uses green alone, lit while the arm is on its way.
        track.SetSignal(SignalAspect.Off);
        async Task Move(bool up, double hold, string what)
        {
            log.LogInformation("{What}", what);
            var travel = Math.Min(hold, ServoTravelSeconds);
            track.SetSignal(SignalAspect.Green);
            track.SetFlag(up);
            await Task.Delay(TimeSpan.FromSeconds(travel), ct);
            track.SetSignal(SignalAspect.Off);
            await Task.Delay(TimeSpan.FromSeconds(hold - travel), ct);
        }

        var upDuty = o.FlagUpDuty;
        if (mode == "show")
        {
            await Move(false, 1.5, "Flag down");
            await Move(true, 2, "Flag up");
            await Move(false, 2, "Flag down");
            await Move(true, 2, "Flag up");
        }
        else if (duty is { } d)
        {
            // SetFlag(true) moves to FlagUpDuty, so borrow it for the duty being tried.
            o.FlagUpDuty = d;
            await Move(true, seconds, $"Holding duty {d:0.000} ({d * 20:0.00} ms) for {seconds} s");
            o.FlagUpDuty = upDuty;
        }
        else
        {
            await Move(mode == "up", seconds, $"Flag {mode} for {seconds} s");
        }
        await Move(false, 1, "Flag down");
        return 0;
    }

    /// <summary>
    /// The 16x2 station board through the app's own StationBoard and LcdBoardDisplay: a pretend mail run, so every
    /// screen a real run shows appears in turn, or any two lines of text. Either way it ends with the board's own
    /// "Signal box off", as when the service stops. Opens only the LCD's six pins.
    /// </summary>
    static async Task<int> BoardAsync(string[] args, SignalBoxOptions options, ILogger log, CancellationToken ct)
    {
        var b = options.Trackside.Board;
        string? top = null, bottom = null;
        var seconds = 10.0;
        if (args.Length > 0)
        {
            if (!args[0].Equals("text", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Unknown board command '{args[0]}': use bench board, or bench board text \"top line\" [\"bottom line\"] [seconds]");
            top = args.Length > 1 ? args[1] : throw new ArgumentException("Give the text to show, for example: bench board text \"Hello North Pole\"");
            bottom = args.Length > 2 ? args[2] : "";
            seconds = args.Length > 3 ? Seconds(args[3]) : seconds;
        }

        log.LogInformation("Station board: RS on GPIO{Rs}, E on GPIO{E}, D4 to D7 on GPIO{D4}, {D5}, {D6} and {D7}",
            b.RsPin, b.EnablePin, b.D4Pin, b.D5Pin, b.D6Pin, b.D7Pin);
        using var display = new LcdBoardDisplay(Options.Create(options));

        if (top is not null)
        {
            var (t, bt) = (Fit(top), Fit(bottom!));
            display.Show(t, bt);
            log.LogInformation("[{Top}] [{Bottom}] for {Seconds} s", Plain(t), Plain(bt), seconds);
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            return 0;
        }

        var board = new StationBoard(Options.Create(options), TimeProvider.System);
        var line = new LineStatus(HqConnected: true, TrainAwake: true, BatteryPercent: 87);
        var job = new MailDispatch(Guid.NewGuid(), "Quibble", DateTimeOffset.Now);
        (MailStage? Stage, double Hold, string What)[] run =
        [
            (null, 12, "Waiting for a letter: the bottom line takes turns"),
            (MailStage.Loading, 4, "Loading the post"),
            (MailStage.Departed, 7, "On the way to the North Pole: the little train runs along"),
            (MailStage.Arrived, 4, "At the North Pole"),
            (MailStage.Returning, 7, "Going home"),
            (MailStage.Home, 4, "Home again"),
        ];
        foreach (var (stage, hold, what) in run)
        {
            if (stage is { } s) board.Show(job, s);
            log.LogInformation("{What}", what);
            var moving = stage is MailStage.Departed or MailStage.Returning;
            var shown = new HashSet<string>();
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(hold))
            {
                var (t, bt) = board.Render(line);
                display.Show(t, bt);
                if ((!moving || shown.Count == 0) && shown.Add(t + bt))
                    log.LogInformation("  [{Top}] [{Bottom}]", Plain(t), Plain(bt));
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
            }
        }
        log.LogInformation("Done: the board now says it's off");
        return 0;

        static string Fit(string text)
        {
            var lcd = StationBoard.ToLcd(text);
            return lcd.Length >= StationBoard.Width ? lcd[..StationBoard.Width] : lcd.PadRight(StationBoard.Width);
        }

        static string Plain(string lcd) =>
            lcd.Replace(StationBoard.Letter, '@').Replace(StationBoard.Engine, '>').Replace(StationBoard.Tree, '*');
    }

    /// <summary>
    /// The locomotive's hub (88009) over the Pi's own Bluetooth, through the BlueZTrain the mail run uses: connect, read
    /// the battery, the headlights on and off, then a slow nudge forward and back at ApproachSpeed. Or one motor power
    /// held for a few seconds, to feel out CruiseSpeed and ApproachSpeed. Either way it ends braked, lights off and
    /// disconnected, also when stopped with Ctrl+C. The signal shows where it is: red while it waits for the hub's
    /// green button, green from the moment the train is connected until it lets go.
    /// </summary>
    static async Task<int> TrainAsync(string[] args, SignalBoxOptions options, ILoggerFactory loggers, ILogger log, CancellationToken ct)
    {
        var o = options.Train;
        int? power = null;
        var seconds = 2.0;
        if (args.Length > 0)
        {
            if (!args[0].Equals("power", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Unknown train command '{args[0]}': use bench train, or bench train power 30 [seconds]");
            power = args.Length > 1 ? Power(args[1], o.MaxSpeed) : throw new ArgumentException("Give a motor power, for example: bench train power 30");
            seconds = args.Length > 2 ? Seconds(args[2], max: 60) : seconds;
        }

        log.LogInformation("Train over Bluetooth ({Adapter}): motor on port {Motor}, headlights on port {Light}. Keep the LEGO remote switched off",
            o.BluetoothAdapter, (char)('A' + o.MotorPort), (char)('A' + o.LightPort));
        // Declared first, so it is disposed last: the signal goes off only after the train has braked and let go.
        using var track = Open(options, loggers);
        await using var train = new BlueZTrain(Options.Create(options), loggers.CreateLogger<BlueZTrain>());
        track.SetSignal(SignalAspect.Red);
        log.LogInformation("Signal red: press the hub's green button now");
        try
        {
            await train.ConnectAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("No LEGO hub answered in 60 s. Press the hub's green button so its light flashes, keep the LEGO remote off, and bring the train within a few metres of the Pi");
            return 1;
        }
        track.SetSignal(SignalAspect.Green);
        log.LogInformation("Signal green: the train is connected");

        async Task Step(string what, Func<Task> act, double hold)
        {
            log.LogInformation("{What}", what);
            await act();
            await Task.Delay(TimeSpan.FromSeconds(hold), ct);
        }

        await train.RefreshBatteryAsync(ct);
        log.LogInformation("Battery {Battery}", train.BatteryPercent is { } b ? $"{b}%" : "not reported yet");
        if (power is { } p)
        {
            await Step("Headlights on", () => train.SetLightAsync(100, ct), 0.5);
            await Step($"Motor power {p} for {seconds} s", () => train.SetPowerAsync(p, ct), seconds);
        }
        else
        {
            await Step("Headlights on", () => train.SetLightAsync(100, ct), 2);
            await Step("Headlights off", () => train.SetLightAsync(0, ct), 1);
            await Step("Headlights on", () => train.SetLightAsync(100, ct), 1);
            await Step($"Forward, power {o.ApproachSpeed}, for 1 s", () => train.SetPowerAsync(o.ApproachSpeed, ct), 1);
            await Step("Brake", () => train.BrakeAsync(ct), 1);
            await Step($"Back, power {-o.ApproachSpeed}, for 1 s", () => train.SetPowerAsync(-o.ApproachSpeed, ct), 1);
        }
        await Step("Brake", () => train.BrakeAsync(ct), 0.5);
        await Step("Headlights off", () => train.SetLightAsync(0, ct), 0.3);
        await train.RefreshBatteryAsync(ct);
        log.LogInformation("Done: battery {Battery}. Disconnecting; the hub's light goes back to flashing",
            train.BatteryPercent is { } after ? $"{after}%" : "not reported");
        return 0;
    }

    /// <summary>
    /// The real GPIO trackside, with the signal, the one station's sensor a test watches, and the flag servo when asked
    /// for. Every other station sensor stays closed, so a test can open one itself.
    /// </summary>
    static GpioTrackside Open(SignalBoxOptions options, ILoggerFactory loggers, bool servo = false, Station? sensor = null)
    {
        var o = options.Trackside;
        o.Mode = TracksideMode.Gpio;
        o.ServoEnabled = servo;
        if (sensor != Station.NorthPole) o.NorthPoleSensor = new StationSensorOptions { Kind = SensorKind.None };
        if (sensor != Station.Home) o.HomeSensor = new StationSensorOptions { Kind = SensorKind.None };
        return new GpioTrackside(o, loggers.CreateLogger<GpioTrackside>(), needsNorthPole: false);
    }

    /// <summary>The station whose sensor is of a kind a test needs, the North Pole's first.</summary>
    static (Station Station, StationSensorOptions Sensor) Find(TracksideOptions o, Func<SensorKind, bool> kind, string what) =>
        kind(o.NorthPoleSensor.Kind) && o.NorthPoleSensor.Pin >= 0 ? (Station.NorthPole, o.NorthPoleSensor)
        : kind(o.HomeSensor.Kind) && o.HomeSensor.Pin >= 0 ? (Station.Home, o.HomeSensor)
        : throw new ArgumentException($"Neither station's sensor is {what}: see Trackside:NorthPoleSensor and Trackside:HomeSensor");

    static string Name(Station station, bool capital = false) =>
        station == Station.NorthPole ? "North Pole" : capital ? "Mailbox" : "mailbox";

    /// <summary>About how long an SG90 takes to swing the flag between down and up, unloaded.</summary>
    const double ServoTravelSeconds = 0.6;

    static double Seconds(string value, double max = 600) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0 && s <= max
            ? s
            : throw new ArgumentException($"'{value}' isn't a number of seconds between 0 and {max}");

    /// <summary>A motor power for the train, kept within Train:MaxSpeed either way so a typo can't send it flying.</summary>
    static int Power(string value, int max) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p != 0 && Math.Abs(p) <= max
            ? p
            : throw new ArgumentException($"'{value}' isn't a motor power between -{max} and {max} (not 0; negative runs backwards)");

    /// <summary>A servo duty cycle at 50 Hz, kept to 0.4 to 2.6 ms so a typo can't drive the SG90 against its end stops.</summary>
    static double Duty(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0.02 && d <= 0.13
            ? d
            : throw new ArgumentException($"'{value}' isn't a duty cycle between 0.02 and 0.13 (0.4 to 2.6 ms at 50 Hz)");
}
