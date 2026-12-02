using System.Text.Json;
using NorthPole.Contracts;

namespace NorthPole.SignalBox;

/// <summary>
/// Where the train was last known to be, kept in <c>data/position.json</c> beside the signal box so it outlives a restart.
/// A leg that starts makes it Unknown and a leg that ends at a station makes it that station, so a run stopped or failed
/// between stations, or the train driver's controls, leave it Unknown. A train picked up and moved by hand fools it, and
/// Reset train puts it right.
/// </summary>
public sealed class TrainPositionStore(ILogger<TrainPositionStore> log)
{
    readonly string _file = Path.Combine(AppContext.BaseDirectory, "data", "position.json");
    readonly Lock _lock = new();
    TrainPosition? _position;

    public TrainPosition Position
    {
        get
        {
            lock (_lock) return _position ??= Load();
        }
        set
        {
            lock (_lock)
            {
                if (_position == value) return;
                _position = value;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(new Saved(value), NorthPoleJson.Options));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogWarning("Couldn't save where the train is ({Message}); it's remembered until the next restart", ex.Message);
                }
            }
            log.LogInformation("The train is {Where}", Describe(value));
        }
    }

    public static string Describe(TrainPosition position) => position switch
    {
        TrainPosition.Home => "at the mailbox",
        TrainPosition.NorthPole => "at the North Pole",
        _ => "somewhere on the line",
    };

    TrainPosition Load()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file), NorthPoleJson.Options) is { } saved)
            {
                log.LogInformation("Last known, the train was {Where}", Describe(saved.Position));
                return saved.Position;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't read where the train was ({Message})", ex.Message);
        }
        return TrainPosition.Unknown;
    }

    sealed record Saved(TrainPosition Position);
}
