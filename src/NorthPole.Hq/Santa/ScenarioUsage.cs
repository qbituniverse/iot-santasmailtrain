using System.Text.Json;
using Microsoft.Extensions.Options;

namespace NorthPole.Hq.Santa;

/// <summary>
/// Santa's calls to the cloud, for the dashboard: when, whether each gave him his voice, how long it took, and what
/// Scenario charged for it in Creative Units. Kept in data/scenario-calls.json; Santa's words are not kept.
/// </summary>
public sealed class ScenarioUsage(IOptions<HqOptions> options, ILogger<ScenarioUsage> log)
{
    readonly string _file = Path.Combine(Path.GetFullPath(options.Value.DataDirectory), "scenario-calls.json");
    readonly Lock _lock = new();
    List<Call>? _calls;

    /// <param name="Test">The dashboard's speaker test rather than a letter.</param>
    /// <param name="Ok">Santa spoke from the cloud; false when Piper stood in.</param>
    /// <param name="Cu">What Scenario charged for the job, add-ons included, as its job record says; 0 when unknown.</param>
    /// <param name="Seconds">From the call to the WAV on the Pi, or to the failure.</param>
    /// <param name="Problem">Why the cloud didn't give Santa his voice.</param>
    public sealed record Call(DateTimeOffset At, bool Test, bool Ok, double Cu, double Seconds, string? Problem);

    public void Add(Call call)
    {
        lock (_lock)
        {
            Calls.Add(call);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(Calls));
            }
            catch (IOException ex)
            {
                log.LogWarning("Couldn't save Santa's cloud calls to {File}: {Message}", _file, ex.Message);
            }
        }
    }

    public IReadOnlyList<Call> All()
    {
        lock (_lock) return [.. Calls];
    }

    List<Call> Calls => _calls ??= Load();

    List<Call> Load()
    {
        try
        {
            if (File.Exists(_file)) return JsonSerializer.Deserialize<List<Call>>(File.ReadAllText(_file)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogWarning("Couldn't read Santa's cloud calls from {File} ({Message}); counting from zero", _file, ex.Message);
        }
        return [];
    }
}
