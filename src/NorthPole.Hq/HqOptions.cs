using NorthPole.Contracts;

namespace NorthPole.Hq;

public sealed class HqOptions
{
    /// <summary>Where wishes, drawings, Santa's voice files and the QR codes are kept.</summary>
    public string DataDirectory { get; set; } = "data";

    public List<ChildOptions> Family { get; set; } = [];
    public SantaOptions Santa { get; set; } = new();
    public VoiceOptions Voice { get; set; } = new();
    public QrOptions Qr { get; set; } = new();
    public ElvesOptions Elves { get; set; } = new();
    public HqMqttOptions Mqtt { get; set; } = new();
    public CipherOptions Cipher { get; set; } = new();
    public SurprisesOptions Surprises { get; set; } = new();
    public SleepOptions Sleep { get; set; } = new();
    public AskSantaOptions AskSanta { get; set; } = new();
    public QuizOptions Quiz { get; set; } = new();
    public HouseOptions House { get; set; } = new();

    /// <summary>How many wishes each child may send per day.</summary>
    public int WishesPerDay { get; set; } = 1;

    /// <summary>
    /// When the family opens its presents: <c>ChristmasDay</c>, or <c>ChristmasEve</c> for a family whose big day is the
    /// 24th. The wish page, the station board and Santa count down to it, and Santa never talks of presents on the
    /// wrong day.
    /// </summary>
    public PresentsOn PresentsOn { get; set; } = PresentsOn.ChristmasDay;
}

public sealed class ChildOptions
{
    /// <summary>Stable id used in files and URLs, e.g. "limelight-mole".</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int? Age { get; set; }

    /// <summary>Anything Santa should know: "loves dinosaurs", "just learned to ride a bike".</summary>
    public string? AboutMe { get; set; }

    /// <summary>
    /// As many wishes a day as the card likes, still one at a time: for a grown-up's demo or test card, like an elf's.
    /// Everything else works as for a child.
    /// </summary>
    public bool UnlimitedWishes { get; set; }

    /// <summary>
    /// A grown-up who plays along with their own card, like a parent: Santa knows they're a grown-up, and the Elf Cipher's
    /// puzzles aren't pitched at them. Everything else works as for a child.
    /// </summary>
    public bool GrownUp { get; set; }

    /// <summary>
    /// How the logs name this child, such as <c>child-3f9a</c>: HQ works it out from <see cref="Id"/> as it starts (see
    /// <c>ChildTags</c>), and it isn't a setting. The logs never hold the name, the id or the card's code.
    /// </summary>
    public string Tag { get; internal set; } = "";
}

public enum BrainMode { Claude, Offline }

public sealed class SantaOptions
{
    public BrainMode Brain { get; set; } = BrainMode.Claude;

    /// <summary>Sonnet 5.5 reads handwriting and drawings well and costs well under a cent per wish.</summary>
    public string Model { get; set; } = "claude-sonnet-5-5";

    /// <summary>Leave empty and set the ANTHROPIC_API_KEY environment variable instead (recommended).</summary>
    public string? ApiKey { get; set; }

    /// <summary>How many earlier wishes Santa sees, so he can say "how is that teddy from last week?"</summary>
    public int RememberWishes { get; set; } = 5;

    /// <summary>The language Santa writes and speaks in. Pick a matching Piper voice.</summary>
    public string Language { get; set; } = "British English";

    /// <summary>Your family's own Christmas world: elf names, pets, traditions.</summary>
    public string FamilyLore { get; set; } = "";
}

/// <summary>
/// How Santa speaks: <c>Piper</c> on the Pi, <c>Scenario</c> from the cloud with Piper as his fallback, or <c>None</c>
/// for text only.
/// </summary>
public enum VoiceMode { Piper, None, Scenario }

public sealed class VoiceOptions
{
    public VoiceMode Mode { get; set; } = VoiceMode.Piper;

    /// <summary>Santa's voice from the cloud, when <see cref="Mode"/> is <c>Scenario</c>.</summary>
    public ScenarioVoiceOptions Scenario { get; set; } = new();

    /// <summary>Piper's HTTP server (python3 -m piper.http_server ...).</summary>
    public string PiperUrl { get; set; } = "http://localhost:5000";

    /// <summary>Optional: a voice name if the Piper server has several loaded.</summary>
    public string? PiperVoice { get; set; }

    /// <summary>&gt; 1 speaks slower. Santa is never in a hurry.</summary>
    public double LengthScale { get; set; } = 1.15;

    /// <summary>Play Santa out loud at the North Pole station, on his speakers.</summary>
    public bool PlayOnStation { get; set; } = true;

    /// <summary>
    /// The sound card Santa's speakers hang on, by its ALSA id: the name in brackets in /proc/asound/cards (a USB sound
    /// card is often "Audio" or "Device"). HQ plays Santa on it, watches that it's plugged in, and sets its volume from
    /// the dashboard. Empty plays on the Pi's default output, which on a Pi 5 is HDMI, with nothing to watch.
    /// </summary>
    public string? SoundCard { get; set; }

    /// <summary>The card's volume control, as <c>amixer -c CARD scontrols</c> lists it.</summary>
    public string VolumeControl { get; set; } = "PCM";

    /// <summary>
    /// Command used to play a WAV file; the file path is appended. For aplay with a <see cref="SoundCard"/>, HQ adds
    /// <c>-D plughw:CARD=…,DEV=0</c> itself.
    /// </summary>
    public string PlayCommand { get; set; } = "aplay -q";

    /// <summary>
    /// Optional sound played when the train arrives (sleigh bells, a whistle). Relative to the data directory. A recorded
    /// arrival line in <see cref="Lines"/> plays instead, when there is one.
    /// </summary>
    public string? ArrivalSound { get; set; } = "sounds/arrival.wav";

    /// <summary>
    /// The folder, inside the data directory, of Santa's fixed lines recorded once as WAV files: greeting*.wav,
    /// arrival.wav, arrival-rudolph.wav, home.wav and speaker-test.wav, and every other fixed line as &lt;id&gt;.wav
    /// listed in lines.json (see <c>SantaLines</c> and <c>FixedLines</c>). Each one there plays in its place; one that
    /// isn't is left out, or said by Piper as before. Empty for none.
    /// </summary>
    public string? Lines { get; set; } = "lines";

    /// <summary>
    /// The train's sounds on Santa's speakers, on every run (a letter's, a test run or a dry run, but not when an elf
    /// drives): train-start.wav as it sets off, train-rolling.wav over and over until it reaches the station, then
    /// train-stop.wav. The folder is relative to HQ's own, where the build puts them; empty for none. A trip that sets
    /// off while Santa is speaking goes quietly.
    /// </summary>
    public string? TrainSounds { get; set; } = "sounds";

    /// <summary>
    /// How long the train's sound plays before its wheels turn, at every station: its whistle is the engine getting up
    /// steam. With no sound to play, the wheels turn at once.
    /// </summary>
    public double TrainLeadInSeconds { get; set; } = 1;
}

/// <summary>
/// Santa's voice from Scenario (scenario.com): a text-to-speech model there that clones a voice from a short clip, such
/// as HeyGen Voice Turbo. Every line Santa says is a job paid for in Scenario's credits, and his words, with the child's
/// name, go to Scenario and the model's maker. Only Santa speaks this way: the elves' mailbox greetings stay with Piper,
/// and so does Santa whenever the cloud is out of reach.
/// </summary>
public sealed class ScenarioVoiceOptions
{
    public string ApiUrl { get; set; } = "https://api.cloud.scenario.com/v1";

    /// <summary>Leave empty and set NorthPole__Voice__Scenario__ApiKey in hq.env instead.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Leave empty and set NorthPole__Voice__Scenario__ApiSecret in hq.env instead.</summary>
    public string? ApiSecret { get; set; }

    /// <summary>Optional: the Scenario project the clip and Santa's lines belong to.</summary>
    public string? ProjectId { get; set; }

    /// <summary>A model that takes <c>text</c>, <c>audio</c> (the clip) and <c>language</c>, like HeyGen Voice Turbo.</summary>
    public string Model { get; set; } = "model_heygen-voice-turbo";

    /// <summary>
    /// The clip to clone, as a Scenario asset id: one speaker, clean, with no music or echo. Empty: the model's own
    /// voice.
    /// </summary>
    public string? ReferenceAsset { get; set; }

    /// <summary>The language code of Santa's words; empty lets the model tell.</summary>
    public string Language { get; set; } = "en";

    /// <summary>How long Santa waits for the cloud before Piper speaks instead. A reply takes about half a minute.</summary>
    public int TimeoutSeconds { get; set; } = 75;

    /// <summary>What the dashboard calls the cloud voice, beside Piper.</summary>
    public string Name { get; set; } = "HeyGen";

    /// <summary>Whether HQ has the key and secret to call Scenario at all.</summary>
    internal bool HasKey => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);
}

public sealed class QrOptions
{
    /// <summary>
    /// The address phones use to reach this Pi. Keep it short so the QR code stays small enough
    /// to build from LEGO tiles on one 32×32 baseplate (e.g. http://np.local with the Pi's hostname set to "np").
    /// </summary>
    public string BaseUrl { get; set; } = "http://np.local";

    /// <summary>Baseplate size in studs for the LEGO mosaic plan.</summary>
    public int BaseplateStuds { get; set; } = 32;

    /// <summary>
    /// Whether the QR cards page also draws each card's LEGO build plan, with its parts list. Off: printed cards only.
    /// </summary>
    public bool LegoPlans { get; set; }
}

public sealed class ElvesOptions
{
    /// <summary>PIN for the parents' dashboard. Change it, the kids will try 1225 first.</summary>
    public string Pin { get; set; } = "1225";

    /// <summary>
    /// The letters page counts the wishes, and starts its wish graph, from this day of the season (month-day), so the
    /// grown-ups' tries before the cards went out don't count.
    /// </summary>
    public string CountFrom { get; set; } = "11-01";
}

/// <summary>
/// The train's Advent job, the Elf Cipher: a puzzle card a day, each solved card one letter of the password for the
/// Christmas Eve run. Dates are month-day in the current year, times the Pi's local time.
/// </summary>
public sealed class CipherOptions
{
    /// <summary>
    /// Whether the Elf Cipher runs. Off, no card comes and nothing is said of it: not on the wish page, the station board
    /// or in the idle surprises, the post office keeps its usual hours with no morning shift, and the workshop's menu has no
    /// Elf Cipher link. Its cards and password stay saved, and its page still opens at /cipher.html for the grown-ups.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The first card's day, as month-day: "12-01" is 1 December.</summary>
    public string FirstDay { get; set; } = "12-01";

    /// <summary>How many daily cards, and so how many letters the password has.</summary>
    public int Days { get; set; } = 24;

    /// <summary>The last day of the mail season, as month-day: no letters to Santa after it. Empty: letters all season.</summary>
    public string? MailUntil { get; set; } = "12-06";

    /// <summary>The day's card waits at the North Pole from this time.</summary>
    public string MorningFrom { get; set; } = "06:00";

    /// <summary>
    /// On the days with both the cipher and the mail (1 to 6 December), the morning is the cipher's and the mail opens at
    /// this time. Empty: letters all day.
    /// </summary>
    public string? EveningFrom { get; set; } = "16:00";

    /// <summary>A card still unsolved at bedtime is cracked by the elves, and its letter given anyway.</summary>
    public string Bedtime { get; set; } = "20:00";
}

/// <summary>
/// The MQTT broker HQ hosts for the signal box and Santa's ears. It listens on the Pi itself (127.0.0.1 and ::1), so
/// nothing else on the Wi-Fi can reach it; <see cref="Lan"/> opens it to the network, for a signal box on a second Pi or a
/// digital twin, and then only with <see cref="Username"/> and <see cref="Password"/>.
/// </summary>
public sealed class HqMqttOptions
{
    public bool EmbeddedBroker { get; set; } = true;

    /// <summary>Another broker to use when <see cref="EmbeddedBroker"/> is off.</summary>
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1883;

    /// <summary>
    /// LAN mode: the embedded broker listens on every address, and HQ won't start it without a username and password.
    /// Off, it listens on the Pi itself only.
    /// </summary>
    public bool Lan { get; set; }

    /// <summary>
    /// When both are set, the broker refuses any client without them, and HQ uses them too. Leave them empty here and
    /// set NorthPole__Mqtt__Username and NorthPole__Mqtt__Password in hq.env.
    /// </summary>
    public string? Username { get; set; }
    public string? Password { get; set; }
}

/// <summary>
/// Idle surprises: while nothing else is happening, now and then a line on the station board, and less often something on
/// Santa's speakers too: a carol, a joke or a fact, the weather, the countdown, Rudolph flying over, the train out for a
/// spin. They're switched on and off on the dashboard; these are the hours and the pace.
/// </summary>
public sealed class SurprisesOptions
{
    /// <summary>No surprises before this time of day...</summary>
    public string From { get; set; } = "08:00";

    /// <summary>...or from this time on.</summary>
    public string To { get; set; } = "20:00";

    /// <summary>A line on the station board on its own, every this many minutes or so (picked at random between the two).</summary>
    public double BoardMinMinutes { get; set; } = 4;
    public double BoardMaxMinutes { get; set; } = 7;

    /// <summary>Something on Santa's speakers, always with a line on the board, every this many minutes or so.</summary>
    public double SpeakMinMinutes { get; set; } = 20;
    public double SpeakMaxMinutes { get; set; } = 40;

    /// <summary>After a letter, a run or a test, the station stays quiet at least this long.</summary>
    public double QuietAfterMinutes { get; set; } = 3;

    /// <summary>
    /// A carol or Christmas song halfway between two of the speakers' surprises, so there's music about twice as often.
    /// False: music only when it's the speakers' turn and the draw picks it.
    /// </summary>
    public bool SongsBetween { get; set; } = true;

    /// <summary>A folder inside data/ for your own music, as WAV files: they take turns with the built-in carols.</summary>
    public string Music { get; set; } = "music";

    public WeatherOptions Weather { get; set; } = new();
}

/// <summary>
/// The weather for Santa's weather report, from Open-Meteo (open-meteo.com: free, no key or account). The North Pole's
/// is always there; your home's only when you give its name and coordinates.
/// </summary>
public sealed class WeatherOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>What Santa calls home, such as your town's name; empty for no home weather.</summary>
    public string? HomeName { get; set; }

    public double? HomeLatitude { get; set; }
    public double? HomeLongitude { get; set; }
}

/// <summary>
/// Sleep mode's hours until the dashboard sets its own: the station goes quiet and dark from <see cref="From"/> to
/// <see cref="To"/>, overnight when From is the later. It's switched on and off under Power and night in the workshop.
/// </summary>
public sealed class SleepOptions
{
    public string From { get; set; } = "21:00";
    public string To { get; set; } = "07:00";
}

/// <summary>
/// Ask Santa: say "Hello Santa" at the station, or press Talk to Santa on the dashboard, and ask him anything about
/// Christmas. Santa's ears (the northpole-ears service on the Pi) hear the wake word and turn each question into words
/// there; only the words go to Claude, and Santa answers on his speakers. The microphone is switched on and off on the
/// dashboard; these are its hours and limits until the dashboard sets its own.
/// </summary>
public sealed class AskSantaOptions
{
    /// <summary>Santa listens for "Hello Santa" from this time of day...</summary>
    public string From { get; set; } = "08:00";

    /// <summary>...until this one.</summary>
    public string To { get; set; } = "20:00";

    /// <summary>The most questions Santa answers in a day, all chats together; after that, the elves need him.</summary>
    public int QuestionsPerDay { get; set; } = 100;

    /// <summary>How sure the wake word model must be that it heard "Hello Santa", 0 to 1. Higher wakes less by mistake.
    /// Our model scores British voices low, so 0.1 hears far more of them, and ordinary sound still stays below it.</summary>
    public double WakeThreshold { get; set; } = 0.1;

    /// <summary>The microphone's sound card, by its ALSA id; empty uses Santa's speakers' card (Voice:SoundCard).</summary>
    public string? MicCard { get; set; }

    /// <summary>After the chime, how long Santa waits for someone to start speaking.</summary>
    public double FirstWaitSeconds { get; set; } = 6;

    /// <summary>After each answer, how long Santa waits for the next question before the chat ends.</summary>
    public double FollowUpSeconds { get; set; } = 8;

    /// <summary>The longest one question may run.</summary>
    public double QuestionSeconds { get; set; } = 12;

    /// <summary>How many days the dashboard keeps the questions and Santa's answers.</summary>
    public int KeepDays { get; set; } = 30;
}

public sealed class QuizOptions
{
    /// <summary>
    /// How many rounds a quiz has. They take turns: Christmas and winter, the sound round (name the carol), and "Who am
    /// I?", then round again.
    /// </summary>
    public int Rounds { get; set; } = 3;

    /// <summary>The questions in each round for the whole family, before the round's harder bonus question.</summary>
    public int QuestionsPerRound { get; set; } = 4;

    /// <summary>The most quizzes in a day, counted as they start.</summary>
    public int PerDay { get; set; } = 5;

    /// <summary>After "What's your answer?" and the chime, how long Santa waits for someone to start answering.</summary>
    public double AnswerSeconds { get; set; } = 8;

    /// <summary>The longest one answer may run.</summary>
    public double LongestAnswerSeconds { get; set; } = 8;

    /// <summary>How much of a carol the sound round plays, from its start.</summary>
    public double SongSeconds { get; set; } = 15;

    /// <summary>The mail train does a lap between rounds, carrying the next one, and a victory lap at the end.</summary>
    public bool Laps { get; set; } = true;

    /// <summary>How many days the dashboard keeps past quizzes.</summary>
    public int KeepDays { get; set; } = 30;
}

/// <summary>
/// The house joins in: lamps and smart plugs on an IKEA DIRIGERA hub, switched through the hub's local API. The elves
/// choose on the dashboard which of them HQ may use and what each does on a run. With no hub or token here, the house
/// never joins in. Nothing waits for the hub: a call it doesn't answer in 2 seconds is given up and logged.
/// </summary>
public sealed class HouseOptions
{
    /// <summary>The hub's address on the home network, such as 192.168.1.20 (reserve it in the router). Empty: off.</summary>
    public string? Hub { get; set; }

    /// <summary>The hub's access token from pairing (House/pair.py, published with HQ). Set NorthPole__House__Token in hq.env.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// The SHA-256 fingerprint of the hub's own certificate, in hex, which pair.py prints. The hub signs its certificate
    /// itself, so HQ talks only to the hub with this one. Empty: HQ talks to no hub, and logs the one it saw.
    /// </summary>
    public string? CertificateSha256 { get; set; }

    /// <summary>How long after a run's train is home the lights go back to how they were.</summary>
    public int RestoreAfterSeconds { get; set; } = 60;

    /// <summary>While Santa speaks, the lamps that are on dim to this level, 1 to 100.</summary>
    public int SantaLevel { get; set; } = 40;

    /// <summary>And to this warm white, in kelvin, unless a run or Ask Santa has coloured them.</summary>
    public int SantaKelvin { get; set; } = 2700;

    /// <summary>How long Ask Santa's colours stay before the lamps go back to how they were.</summary>
    public int ChatColourMinutes { get; set; } = 30;

    internal bool Configured => !string.IsNullOrWhiteSpace(Hub) && !string.IsNullOrWhiteSpace(Token);
}
