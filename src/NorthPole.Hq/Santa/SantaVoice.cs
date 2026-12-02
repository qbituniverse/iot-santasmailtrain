using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Gives Santa a voice with Piper (fast, offline neural TTS that runs happily on a Pi 5).
/// Piper runs as its own little HTTP server so the voice model stays loaded:
///   python3 -m piper.http_server -m en_GB-northern_english_male-medium
/// With <see cref="VoiceMode.Scenario"/>, Santa speaks from the cloud instead (<see cref="ScenarioVoice"/>), and Piper
/// stands in whenever the cloud can't; the elves always speak with Piper. His fixed lines can be recordings instead
/// (<see cref="SantaLines"/>).
/// The WAV is saved next to the wish, played on Santa's speakers at the station (<see cref="StationSpeaker"/>), and
/// offered to the child's phone.
/// </summary>
public sealed class SantaVoice(IOptions<HqOptions> options, HttpClient http, ScenarioVoice cloud, SantaLines lines,
    StationSpeaker speaker, ILogger<SantaVoice> log)
{
    const string TestLine = "Ho ho ho! This is Santa, checking the speaker at the North Pole. Can you hear me?";

    /// <summary>
    /// What Santa says at the station when the child chose not to have the reply read out loud: kind, and about no letter
    /// in particular. The reply itself is on the child's phone.
    /// </summary>
    static readonly string[] QuietLines =
    [
        "Ho ho ho! I've read every word of your letter, and it made me smile. My answer is waiting for you on your screen.",
        "What a lovely letter! Thank you for writing to me. I've sent my answer back to your screen, just for you.",
        "Ho ho ho! Your letter is safe with me at the North Pole. Have a look at your screen: my answer is there.",
        "Thank you for your letter! The elves and I loved reading it. My reply is on your screen, ready for you.",
    ];

    /// <summary>
    /// One of Santa's quiet lines, in his voice, for the station: spoken the first time it's needed and kept in the voice
    /// folder. Null if Santa has no voice.
    /// </summary>
    public async Task<string?> QuietLineAsync(CancellationToken ct)
    {
        var i = Random.Shared.Next(QuietLines.Length);
        var text = QuietLines[i];
        // The text's hash in the name, so a reworded line is spoken afresh.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..8];
        var name = $"quiet-{i}-{hash}.wav";
        if (File.Exists(Path.Combine(VoiceDir, name))) return name;
        return await SynthesizeAsync(name, text, ct);
    }

    readonly HqOptions _o = options.Value;

    string VoiceDir => Directory.CreateDirectory(Path.Combine(Path.GetFullPath(_o.DataDirectory), "voice")).FullName;

    public Task<string?> SynthesizeAsync(Guid wishId, string text, CancellationToken ct) =>
        SynthesizeAsync($"{wishId}.wav", text, ct);

    /// <summary>
    /// Speaks <paramref name="text"/> into the voice folder as <paramref name="fileName"/>; null if nothing could. Santa
    /// speaks from the cloud when <c>Voice:Mode</c> is <c>Scenario</c>; <paramref name="santa"/> false is an elf, who
    /// always uses Piper. <paramref name="test"/> marks the dashboard's speaker test.
    /// </summary>
    public async Task<string?> SynthesizeAsync(string fileName, string text, CancellationToken ct, bool santa = true,
        bool test = false)
    {
        var mode = _o.Voice.Mode;
        if (mode == VoiceMode.None || string.IsNullOrWhiteSpace(text)) return null;
        if (santa && mode == VoiceMode.Scenario)
        {
            if (await cloud.SpeakAsync(text, Path.Combine(VoiceDir, fileName), test, ct)) return Path.GetFileName(fileName);
            log.LogInformation("Santa speaks with Piper this time");
        }
        try
        {
            using var response = await http.PostAsJsonAsync(
                $"{_o.Voice.PiperUrl.TrimEnd('/')}/synthesize",
                new PiperRequest(text, _o.Voice.PiperVoice, _o.Voice.LengthScale),
                ct);
            response.EnsureSuccessStatusCode();

            var file = Path.Combine(VoiceDir, fileName);
            await using (var stream = File.Create(file))
                await response.Content.CopyToAsync(stream, ct);
            return Path.GetFileName(file);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Santa lost his voice (is Piper running at {Url}?): {Message}", _o.Voice.PiperUrl, ex.Message);
            return null;
        }
    }

    public string? PathOf(string? voiceFile) =>
        voiceFile is null ? null : Path.Combine(VoiceDir, Path.GetFileName(voiceFile));

    /// <summary>
    /// Plays the arrival line or jingle (if any) and then Santa, on Santa's speakers at the station; <paramref name="what"/>
    /// is what the dashboard shows meanwhile, and <paramref name="byReindeer"/> says Rudolph brought the letter, not the
    /// train. <paramref name="arrival"/> false plays Santa alone, for lines that come with no letter, like the Elf
    /// Cipher's. Returns where it played, or null when station playback is off, there was nothing to play, or the
    /// speakers couldn't (their state says why).
    /// </summary>
    public Task<string?> PlayOnStationAsync(string? voiceFile, string what, CancellationToken ct, bool byReindeer = false,
        bool arrival = true)
    {
        if (!_o.Voice.PlayOnStation) return Task.FromResult<string?>(null);

        var files = new List<string>();
        if (arrival)
        {
            // Santa's recorded line for how the letter came; with none, the arrival jingle. Rudolph's letter never gets
            // the train's line.
            if (lines.Find(byReindeer ? "arrival-rudolph" : "arrival") is { } line) files.Add(line);
            else if (_o.Voice.ArrivalSound is { } jingle)
            {
                var jinglePath = Path.Combine(Path.GetFullPath(_o.DataDirectory), jingle);
                if (File.Exists(jinglePath)) files.Add(jinglePath);
            }
        }
        if (PathOf(voiceFile) is { } path && File.Exists(path)) files.Add(path);
        return PlayAsync(files, what, ct);
    }

    /// <summary>The files one after another, when the speakers are free; null if there's nothing or they couldn't.</summary>
    async Task<string?> PlayAsync(List<string> files, string what, CancellationToken ct)
    {
        if (files.Count == 0) return null;
        await speaker.OneAtATime.WaitAsync(ct);
        try
        {
            return await speaker.PlayAsync(files, what, ct);
        }
        finally
        {
            speaker.OneAtATime.Release();
        }
    }

    /// <summary>The longest line an elf can give Santa to test with, so a slip can't keep Piper busy for minutes.</summary>
    public const int LongestTestLine = 300;

    /// <summary>
    /// The dashboard's speaker check: Santa says <paramref name="text"/>, or his usual test line when it's empty, on his
    /// speakers; the usual line is its recording when there is one. Each spoken test has a file of its own, gone once it
    /// has played.
    /// </summary>
    public async Task<VoiceTest> TestStationAsync(string? text, CancellationToken ct)
    {
        if (!_o.Voice.PlayOnStation) return new(null, "Voice:PlayOnStation is off, so Santa doesn't play at the station");
        if (string.IsNullOrWhiteSpace(text) && lines.Find("speaker-test") is { } recorded)
        {
            return await PlayAsync([recorded], "a test", ct) is { } there
                ? new(there, null)
                : new(null, speaker.State.Problem ?? "Santa couldn't speak");
        }
        var line = string.IsNullOrWhiteSpace(text) ? TestLine : text.Trim();
        if (line.Length > LongestTestLine) line = line[..LongestTestLine];
        var file = await SynthesizeAsync($"speaker-test-{Guid.NewGuid():N}.wav", line, ct, test: true);
        if (file is null) return new(null, "Santa got no voice: is Piper running?");
        try
        {
            return await PlayAsync([PathOf(file)!], "a test", ct) is { } where
                ? new(where, null)
                : new(null, speaker.State.Problem ?? "Santa couldn't speak");
        }
        finally
        {
            try { File.Delete(PathOf(file)!); }
            catch (IOException) { } // still open somewhere: a leftover test file does no harm
        }
    }

    sealed record PiperRequest(
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text,
        [property: System.Text.Json.Serialization.JsonPropertyName("voice"),
                   System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? Voice,
        [property: System.Text.Json.Serialization.JsonPropertyName("length_scale")] double LengthScale);
}

/// <summary>How the dashboard's speaker check went: where Santa spoke, or why he couldn't.</summary>
public sealed record VoiceTest(string? Where, string? Problem);
