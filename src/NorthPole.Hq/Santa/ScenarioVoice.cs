using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Santa's voice from the cloud: a text-to-speech model on Scenario (scenario.com) that clones a voice from a short clip,
/// such as HeyGen Voice Turbo. HQ starts a job with Santa's words, waits for it, and saves the WAV it makes. Each line is
/// a paid job, and the words leave the Pi, so <see cref="SantaVoice"/> asks for it only when Santa himself speaks, and
/// falls back to Piper whenever this says no.
/// </summary>
public sealed class ScenarioVoice(IOptions<HqOptions> options, HttpClient http, ScenarioUsage usage, ILogger<ScenarioVoice> log)
{
    readonly ScenarioVoiceOptions _o = options.Value.Voice.Scenario;

    /// <summary>
    /// Speaks <paramref name="text"/> into <paramref name="file"/>; false, with the reason in the log, if it couldn't.
    /// Every call that reaches Scenario is counted in <see cref="ScenarioUsage"/>; <paramref name="test"/> marks the
    /// dashboard's speaker test.
    /// </summary>
    public async Task<bool> SpeakAsync(string text, string file, bool test, CancellationToken ct)
    {
        if (!_o.HasKey)
        {
            log.LogWarning("Santa has no cloud voice: Voice:Scenario:ApiKey and ApiSecret aren't set (they go in hq.env)");
            return false;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(_o.TimeoutSeconds));
        var started = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        var cu = 0.0;
        string? problem = null;
        try
        {
            var job = await StartAsync(text, budget.Token);
            (var asset, cu) = await FinishedAsync(job, budget.Token);
            var audio = await http.GetByteArrayAsync(await UrlOfAsync(asset, budget.Token), budget.Token);
            if (!IsWav(audio))
            {
                problem = "the audio came back in a format the speakers can't play";
                log.LogWarning("Santa's cloud voice came back in a format aplay can't play (job {Job}); is {Model} a model that makes WAV?",
                    job, _o.Model);
                return false;
            }
            await File.WriteAllBytesAsync(file, audio, ct);
            log.LogInformation("Santa spoke from the cloud in {Seconds:0} s for {Cu} CU ({Model}, job {Job})",
                clock.Elapsed.TotalSeconds, cu, _o.Model, job);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            problem = $"no answer within {_o.TimeoutSeconds} s";
            log.LogWarning("Santa's cloud voice took longer than {Seconds} s", _o.TimeoutSeconds);
            return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            problem = ex.Message;
            log.LogWarning("Santa's cloud voice failed: {Message}", ex.Message);
            return false;
        }
        finally
        {
            if (!ct.IsCancellationRequested) // HQ stopping isn't a call that went wrong
                usage.Add(new(started, test, problem is null, cu, Math.Round(clock.Elapsed.TotalSeconds, 1), problem));
        }
    }

    /// <summary>Starts the job; returns its id.</summary>
    async Task<string> StartAsync(string text, CancellationToken ct)
    {
        // A model that clones from a clip, like HeyGen Voice Turbo: the words, the clip as an asset id, the language.
        var body = new Dictionary<string, string> { ["text"] = text };
        if (!string.IsNullOrWhiteSpace(_o.ReferenceAsset)) body["audio"] = _o.ReferenceAsset;
        if (!string.IsNullOrWhiteSpace(_o.Language)) body["language"] = _o.Language;

        using var request = Api(HttpMethod.Post, $"generate/custom/{Uri.EscapeDataString(_o.Model)}");
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        var reply = await ReadAsync(response, ct);
        return reply.GetProperty("job").GetProperty("jobId").GetString()
            ?? throw new InvalidOperationException("Scenario started a job with no id");
    }

    /// <summary>Waits for the job to finish; returns the asset it made and what Scenario charged for it.</summary>
    async Task<(string Asset, double Cu)> FinishedAsync(string job, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct); // Scenario suggests polling every 2 to 3 seconds
            using var request = Api(HttpMethod.Get, $"jobs/{Uri.EscapeDataString(job)}");
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) continue; // asked too often: ask again later

            var state = (await ReadAsync(response, ct)).GetProperty("job");
            var status = state.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (status == "success")
            {
                if (state.TryGetProperty("metadata", out var metadata)
                    && metadata.TryGetProperty("assetIds", out var assets)
                    && assets.ValueKind == JsonValueKind.Array && assets.GetArrayLength() > 0
                    && assets[0].GetString() is { } asset)
                    return (asset, CostOf(state));
                throw new InvalidOperationException($"job {job} finished without any audio");
            }
            if (status is "failure" or "canceled" or "cancelled")
                throw new InvalidOperationException($"job {job} ended in {status}");
            // queued, warming up, in progress, finalizing: still working
        }
    }

    /// <summary>
    /// What Scenario charged for a job, from its billing: <c>cuCost</c> for the model, plus <c>cuCostDetails</c> for any
    /// add-ons; 0 when the job doesn't say.
    /// </summary>
    static double CostOf(JsonElement job)
    {
        if (!job.TryGetProperty("billing", out var billing) || billing.ValueKind != JsonValueKind.Object) return 0;
        var cu = billing.TryGetProperty("cuCost", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDouble() : 0;
        if (billing.TryGetProperty("cuCostDetails", out var addOns) && addOns.ValueKind == JsonValueKind.Object)
            foreach (var fee in addOns.EnumerateObject())
                if (fee.Value.ValueKind == JsonValueKind.Number) cu += fee.Value.GetDouble();
        return cu;
    }

    /// <summary>
    /// Where to download the asset from: its original file when Scenario keeps one, as it does for audio it converted
    /// (HeyGen's WAV, where <c>url</c> serves a converted copy), else <c>url</c>.
    /// </summary>
    async Task<string> UrlOfAsync(string asset, CancellationToken ct)
    {
        using var request = Api(HttpMethod.Get, $"assets/{Uri.EscapeDataString(asset)}");
        using var response = await http.SendAsync(request, ct);
        var found = (await ReadAsync(response, ct)).GetProperty("asset");
        foreach (var name in (string[])["originalFileUrl", "url"])
            if (found.TryGetProperty(name, out var url) && url.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(url.GetString()))
                return url.GetString()!;
        throw new InvalidOperationException($"asset {asset} has no download address");
    }

    /// <summary>A request to Scenario's API, signed with the key. The download itself goes without it.</summary>
    HttpRequestMessage Api(HttpMethod method, string path)
    {
        var url = $"{_o.ApiUrl.TrimEnd('/')}/{path}";
        if (!string.IsNullOrWhiteSpace(_o.ProjectId)) url += $"?projectId={Uri.EscapeDataString(_o.ProjectId)}";
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_o.ApiKey}:{_o.ApiSecret}")));
        return request;
    }

    static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var why = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "check the key and secret",
                // The key works but its role can't do this: Scenario names the missing scope.
                HttpStatusCode.Forbidden => $"{Reason(body) ?? "not allowed"} (check the key's role in Scenario)",
                _ => Reason(body),
            };
            throw new HttpRequestException($"Scenario answered {(int)response.StatusCode}{(why is null ? "" : $": {why}")}",
                null, response.StatusCode);
        }
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    /// <summary>Scenario's own words for an error: "reason", or a gateway's "message".</summary>
    static string? Reason(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            foreach (var name in (string[])["reason", "message"])
                if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Whether the bytes are a WAV file, the only kind Santa's speakers play.</summary>
    static bool IsWav(byte[] audio) =>
        audio.Length > 44 && Encoding.ASCII.GetString(audio, 0, 4) == "RIFF" && Encoding.ASCII.GetString(audio, 8, 4) == "WAVE";
}
