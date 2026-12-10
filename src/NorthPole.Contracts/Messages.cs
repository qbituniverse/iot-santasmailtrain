using System.Text.Json;
using System.Text.Json.Serialization;

namespace NorthPole.Contracts;

/// <summary>MQTT topics between HQ (the web app and Santa) and the SignalBox (the train and the track).</summary>
public static class Topics
{
    /// <summary>HQ → SignalBox: carry this wish from the mailbox to the North Pole.</summary>
    public const string Dispatch = "northpole/mailtrain/dispatch";

    /// <summary>SignalBox → HQ: progress of a mail run (Loading, Departed, Arrived...).</summary>
    public const string Progress = "northpole/mailtrain/progress";

    /// <summary>HQ → SignalBox: Santa has finished reading, the train may go home.</summary>
    public const string ReturnHome = "northpole/mailtrain/return";

    /// <summary>HQ → SignalBox: the elves have finished greeting the letter's writer at the mailbox, the train may set off.</summary>
    public const string Greeted = "northpole/mailtrain/greeted";

    /// <summary>
    /// HQ → SignalBox: the train's sound has had its first seconds (the engine getting up steam), so the wheels may turn.
    /// Sent for every leg of every run.
    /// </summary>
    public const string GoAhead = "northpole/mailtrain/goahead";

    /// <summary>SignalBox → anyone (retained): live train state, battery, speed.</summary>
    public const string TrainState = "northpole/train/state";

    /// <summary>HQ → SignalBox: manual commands from the parents' dashboard.</summary>
    public const string Command = "northpole/train/command";

    /// <summary>
    /// HQ → SignalBox (retained): settings saved from the dashboard, such as the standby time, and the day the family
    /// opens its presents.
    /// </summary>
    public const string TrainSettings = "northpole/train/settings";

    /// <summary>
    /// HQ → SignalBox (retained): a line for the station board to show between its usual idle lines, such as which
    /// shift is on or that a cipher card is waiting. Empty for none.
    /// </summary>
    public const string Notice = "northpole/board/notice";

    /// <summary>
    /// HQ → SignalBox: an announcement for the station board, shown for a few seconds over the idle screen, such as the
    /// North Pole's weather or a joke's first line. Never over a run.
    /// </summary>
    public const string BoardMessage = "northpole/board/message";

    // ---- Ask Santa: HQ and Santa's ears (the microphone's service on the Pi) --------------------------------------

    /// <summary>HQ → ears (retained): whether to listen for "Hello Santa" now, which sound card, how sure to be.</summary>
    public const string EarsSettings = "northpole/ears/settings";

    /// <summary>Ears → HQ: someone said "Hello Santa".</summary>
    public const string EarsWake = "northpole/ears/wake";

    /// <summary>HQ → ears: record one question now.</summary>
    public const string EarsListen = "northpole/ears/listen";

    /// <summary>HQ → ears: the chat is over, stop listening for a question.</summary>
    public const string EarsStop = "northpole/ears/stop";

    /// <summary>Ears → HQ: a question's words, or why there are none.</summary>
    public const string EarsHeard = "northpole/ears/heard";

    /// <summary>Ears → HQ (retained, with a last will): online or not, and how the microphone and models are.</summary>
    public const string EarsStatus = "northpole/ears/status";
}

/// <param name="Wake">Listen for "Hello Santa" now: Ask Santa is on, in its hours, and the station is free.</param>
/// <param name="Card">The microphone's sound card by its ALSA id; empty for the default capture device.</param>
/// <param name="Threshold">How sure the wake word model must be, 0 to 1.</param>
/// <param name="Measure">Nothing plays and nobody is chatting, so the ears may measure how loud the room is when quiet;
/// false while Santa's speakers play, so his voice and the carols never count as the room.</param>
public sealed record EarsSettings(bool Wake, string? Card, double Threshold, bool Measure = true);

/// <param name="Score">How sure the wake word model was, 0 to 1.</param>
public sealed record EarsWake(double Score, DateTimeOffset At);

/// <param name="Turn">This question's id, which the answer carries back.</param>
/// <param name="WaitSeconds">How long to wait for someone to start speaking.</param>
/// <param name="MaxSeconds">The longest a question may run.</param>
public sealed record EarsListen(Guid Turn, double WaitSeconds, double MaxSeconds);

/// <param name="ChatOver">The chat is over: stop listening for a question too. False only stops waiting after a wake
/// that won't be answered, so a question being recorded carries on.</param>
public sealed record EarsStop(bool ChatOver = false);

/// <param name="Text">What was said; null when nothing was (see <paramref name="Why"/>).</param>
/// <param name="Seconds">How long the recording ran.</param>
/// <param name="NoSpeech">Whisper's own doubt that it was speech at all, 0 to 1.</param>
/// <param name="LevelDb">How loud the speech was, in dBFS.</param>
/// <param name="Why">Why there are no words: "silence", "not speech", "too far away", "no words".</param>
public sealed record EarsHeard(Guid Turn, string? Text, double Seconds = 0, double? NoSpeech = null, double? LevelDb = null,
    string? Why = null);

/// <param name="WakeModel">The "Hello Santa" model is loaded, so the ears can be woken by voice.</param>
/// <param name="Whisper">Whisper's model, such as base.en.</param>
/// <param name="Mic">The microphone is recording; false with <paramref name="Problem"/> saying why; null before it starts.</param>
/// <param name="FloorDb">How loud the room is when nobody speaks, in dBFS.</param>
/// <param name="Mode">idle, waiting, listening or thinking.</param>
/// <param name="Keyboard">Typed questions stand in for a microphone, for trying HQ on a laptop.</param>
public sealed record EarsStatus(bool Online, bool WakeModel = false, string? Whisper = null, bool? Mic = null,
    string? Card = null, string? Problem = null, double? FloorDb = null, string? Mode = null, bool Keyboard = false,
    DateTimeOffset? At = null);

/// <summary>Where the signal box last knew the train to be. A train moved by hand fools it; Reset train puts it right.</summary>
public enum TrainPosition
{
    /// <summary>Somewhere on the line: after driving, a run stopped or failed between stations, or no record yet.</summary>
    Unknown,
    /// <summary>At the mailbox, ready for a letter.</summary>
    Home,
    NorthPole,
}

/// <summary>An idle surprise's trip for the real train, with no letter: never a pretend one.</summary>
public enum IdleTrip
{
    None,
    /// <summary>Round the whole loop, back to where it started.</summary>
    Lap,
    /// <summary>To the other station: the mailbox to the North Pole, or the North Pole back home.</summary>
    HalfLoop,
}

public enum MailStage
{
    /// <summary>Signal box accepted the job (it may still be queued behind another run).</summary>
    Accepted,
    /// <summary>
    /// The train is on its way to the mailbox at the reset speed before the letter loads: always for a letter (the whole
    /// loop if it's there already), and for a test run or an Elf Cipher card only if it isn't known to be there.
    /// </summary>
    Fetching,
    /// <summary>
    /// The train has come to the mailbox and braked there: it stands a moment while its stopping sound plays out, then
    /// the letter loads.
    /// </summary>
    Fetched,
    /// <summary>Mailbox flag up, headlights blinking: the letter is being loaded.</summary>
    Loading,
    Departed,
    Arrived,
    Returning,
    Home,
    /// <summary>The run went wrong (timeout, hub lost). The train has been stopped.</summary>
    Failed,
    /// <summary>The signal box refused the job (low battery, hub not connected).</summary>
    Rejected,
}

/// <param name="WaitForSanta">False for test runs: go straight home instead of waiting for Santa to finish speaking.</param>
/// <param name="Reset">The dashboard's Reset train: no letter, just slowly back to the mailbox, wherever the train is.</param>
/// <param name="Cipher">
/// The Elf Cipher's run: the train fetches the day's puzzle card from the North Pole rather than taking a letter there,
/// and this is the card's name for the station board, such as "Cipher 07". It runs like a letter's: it waits at the
/// mailbox for the go-ahead, and at the North Pole for Santa.
/// </param>
/// <param name="Trip">An idle surprise: the real train out for a spin, with no letter. Refused unless the train can go.</param>
/// <param name="ChildName">The first name the station board shows; never logged.</param>
/// <param name="ChildTag">How the logs name the letter's writer, such as child-3f9a; null for a run with no letter.</param>
public sealed record MailDispatch(
    Guid WishId, string ChildName, DateTimeOffset At, bool WaitForSanta = true, bool Reset = false, string? Cipher = null,
    IdleTrip Trip = IdleTrip.None, string? ChildTag = null);

/// <param name="Pretend">
/// The run is a pretend one: the real train couldn't go (its hub asleep, its batteries low, or an elf driving), so the
/// flag, the signal and the station board play their parts while the train stays put, and each leg takes a few seconds.
/// </param>
public sealed record MailProgress(Guid WishId, MailStage Stage, string? Detail, DateTimeOffset At, bool Pretend = false);

/// <param name="Top">The board's top line, up to 16 characters.</param>
/// <param name="Bottom">The bottom line: longer text scrolls along it.</param>
/// <param name="Seconds">How long it stays, from 3 to 60 seconds.</param>
/// <param name="TheirWords">The bottom line is what someone said, such as an Ask Santa question: shown, never logged.</param>
public sealed record BoardMessage(string Top, string? Bottom, double Seconds = 12, bool TheirWords = false);

public sealed record ReturnHome(Guid WishId);

public sealed record Greeted(Guid WishId);

public sealed record GoAhead(Guid WishId);

/// <param name="BatteryPercent">The hub's own battery reading, as LEGO works it out.</param>
/// <param name="MaxSpeed">The signal box's speed cap, so the dashboard's speed slider can stop there.</param>
/// <param name="BatteryVolts">The hub's measured battery voltage: six fresh AA or AAA cells give about 9 V.</param>
/// <param name="ConnectedSince">When the hub connected, so the dashboard can show how long it has been.</param>
/// <param name="LowBatteryPercent">Below this the train stays put and letters go as pretend runs, so the dashboard can
/// say why.</param>
/// <param name="Listening">
/// The signal box is looking for the hub, so pressing its green button connects it. It does from start-up and after
/// a Connect, and stops after a Disconnect.
/// </param>
/// <param name="IdleMinutes">The standby time the signal box is using; 0 never lets the hub go.</param>
/// <param name="SleepAt">When it will let the hub go if nothing happens before then; null while driving, on a run,
/// or with no standby.</param>
/// <param name="Asleep">It let the hub go after the standby time, rather than at a Disconnect.</param>
/// <param name="DryRun">A pretend train stands in for the real one, while the station at the mailbox stays real, so a
/// grown-up can play the sensors by hand. Until Stop dry run, or the signal box's next start.</param>
/// <param name="TestRun">The run going round is a test run, with no letter, so the dashboard can offer to stop it.</param>
/// <param name="Driving">An elf has the train driver's controls: letters go with Rudolph until Stop driving.</param>
/// <param name="Resetting">The train is on its way back to the mailbox after Reset train.</param>
/// <param name="RunSpeed">The speed letters and test runs go at, as the dashboard's run speed dial set it.</param>
/// <param name="Position">Where the signal box last knew the train to be.</param>
/// <param name="ResetSpeed">The speed Reset train, and the fetch before a letter, go back to the mailbox at.</param>
/// <param name="IdleTrip">The run going round is an idle surprise's spin, with no letter.</param>
/// <param name="Sleeping">Sleep mode is on: the board says when the station wakes, and the signal and flag rest, until
/// HQ wakes it. The hub is let go and the Bluetooth radio is off, unless sleep mode keeps the train connected.</param>
/// <param name="Lights">The headlights' brightness, 0 to 100, as the signal box last set it; null while the hub isn't
/// connected, or before it has set them.</param>
/// <param name="LowPowerMinutes">The low power time the signal box is using; 0 never.</param>
/// <param name="LowPowerAt">When the train goes into low power if nothing happens before then; null when it can't
/// (not connected, on a run, driving, in sleep mode, nothing to switch off) or already has.</param>
/// <param name="LowPowerSince">When the train went into low power; null while it isn't in it.</param>
/// <param name="StatusLight">The light on the hub itself: on (white) or off, as the signal box last set it; null while
/// the hub isn't connected.</param>
public sealed record TrainState(
    bool HubConnected,
    int? BatteryPercent,
    int Speed,
    bool Busy,
    string TrainMode,
    string TracksideMode,
    DateTimeOffset At,
    int MaxSpeed = 0,
    double? BatteryVolts = null,
    DateTimeOffset? ConnectedSince = null,
    int LowBatteryPercent = 0,
    bool Listening = false,
    int IdleMinutes = 0,
    DateTimeOffset? SleepAt = null,
    bool Asleep = false,
    bool DryRun = false,
    bool TestRun = false,
    bool Driving = false,
    bool Resetting = false,
    int RunSpeed = 0,
    TrainPosition Position = TrainPosition.Unknown,
    int ResetSpeed = 0,
    bool IdleTrip = false,
    bool Sleeping = false,
    int? Lights = null,
    int LowPowerMinutes = 0,
    DateTimeOffset? LowPowerAt = null,
    DateTimeOffset? LowPowerSince = null,
    bool? StatusLight = null);

/// <summary>
/// Stop brakes and ends the mail run in progress. DrivingOn hands the train to the train driver and DrivingOff takes it
/// back; Drive then sets the motor to <see cref="TrainCommand.Speed"/> (above 0 forward, below 0 in reverse, 0 brakes),
/// and the lights follow LightsOn and LightsOff. Disconnect stops the train, lets the hub go and stops looking for it;
/// Connect looks for it again, so the hub's green button connects it. DryRunOn swaps the real train for a pretend one and
/// DryRunOff swaps it back. A test run, a dry run and driving each wait for the others to end, and none starts mid-run.
/// Reset stops whatever is going and takes the train back to the mailbox at the reset speed, unless the signal box knows
/// it's there already (<see cref="TrainCommand.Force"/> sends it anyway). Wave is an idle surprise at the mailbox: the
/// flag waves and the signal flashes, with the train left alone. Flag holds the mailbox flag up while an idle surprise
/// plays, for at most <see cref="TrainCommand.Seconds"/>, and lowers it again with 0; a run takes the flag over at once.
/// </summary>
public enum TrainCommandKind
{
    Stop, TestRun, LightsOn, LightsOff, Whistle, Drive, Connect, Disconnect, DryRunOn, DryRunOff, DrivingOn, DrivingOff,
    Reset, Wave, Flag,
}

/// <param name="Force">Reset train even when the signal box thinks the train is at the mailbox already.</param>
/// <param name="Seconds">For Flag: how long at most the flag stays up (0 lowers it now), so it comes down even if HQ
/// never says so.</param>
public sealed record TrainCommand(TrainCommandKind Kind, int? Speed = null, bool Force = false, int? Seconds = null);

/// <param name="IdleMinutes">After this long with nothing happening, the signal box lets the hub go so it can switch
/// itself off and save its batteries. 0 never does.</param>
/// <param name="RunSpeed">The speed letters and test runs go at, from the dashboard's dial; null keeps the signal box's
/// own CruiseSpeed.</param>
/// <param name="PresentsOn">When the family opens its presents, from HQ's settings: the station board counts the sleeps
/// to it.</param>
/// <param name="ResetSpeed">The speed back to the mailbox, from the dashboard's reset dial; null keeps the signal box's
/// own Train:ResetSpeed.</param>
/// <param name="Sleep">Sleep mode, from the workshop's Power and night: the station goes quiet, and lets the hub and the
/// Bluetooth radio go (unless <paramref name="KeepTrain"/>), until it's false again.</param>
/// <param name="SleepUntil">While asleep, when the station wakes, as HH:mm, for the station board; null in a 24h sleep.</param>
/// <param name="Listen">The dashboard's "Listen for the train" switch: on, the signal box looks for the hub and keeps it;
/// off, it lets the hub go and stops looking, through restarts and the night, until it's switched back on.</param>
/// <param name="KeepTrain">Sleep mode's "Keep the train connected" switch: on, sleep mode keeps the hub connected with
/// the motor stopped, leaves the radio on and keeps the standby from switching it off, so in the
/// morning the train is ready with no green button. For a train on USB power; batteries would run down overnight.
/// Through a kept night the lights follow <paramref name="LowPowerHeadlights"/> and <paramref name="LowPowerStatusLight"/>:
/// both off is the lowest draw, but a power bank that switches itself off below a small draw needs the headlights on.</param>
/// <param name="LowPowerMinutes">Low power: after this long with the train standing and nothing happening, the signal
/// box switches off what <paramref name="LowPowerHeadlights"/> and <paramref name="LowPowerStatusLight"/> say, while the
/// hub stays connected. 0 never; null keeps the signal box's own Train:LowPowerMinutes.</param>
/// <param name="LowPowerHeadlights">Low power, and a kept night, switch the headlights off (about 25 mA).</param>
/// <param name="LowPowerStatusLight">Low power, and a kept night, switch the light on the hub itself off (about 3 mA).</param>
/// <param name="SleepAllDay">While asleep, sleep mode's "All day (24h)" switch is on: the station sleeps until it's switched
/// off, with no wake time, so the board says "Sleeping all day". False from an HQ that doesn't know it.</param>
public sealed record TrainSettings(int IdleMinutes, int? RunSpeed = null, PresentsOn PresentsOn = PresentsOn.ChristmasDay,
    int? ResetSpeed = null, bool Sleep = false, string? SleepUntil = null, bool Listen = true, bool KeepTrain = false,
    int? LowPowerMinutes = null, bool LowPowerHeadlights = true, bool LowPowerStatusLight = true, bool SleepAllDay = false);

/// <param name="Line">At most 16 characters for the station board's idle lines; null for none.</param>
public sealed record BoardNotice(string? Line);

public static class NorthPoleJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
