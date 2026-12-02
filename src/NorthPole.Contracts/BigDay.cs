namespace NorthPole.Contracts;

/// <summary>
/// When the family opens its presents: on Christmas Day, or on Christmas Eve, as many families do. It's the day the
/// children wait for most, so every countdown on the train counts to it.
/// </summary>
public enum PresentsOn { ChristmasDay, ChristmasEve }

/// <summary>The big day the countdowns aim at: 25 December, or 24 December for a Christmas Eve family.</summary>
public static class BigDay
{
    public static DateOnly In(int year, PresentsOn on) => new(year, 12, on == PresentsOn.ChristmasEve ? 24 : 25);

    /// <summary>The sleeps until the big day: 0 on it and for the rest of December.</summary>
    public static int SleepsTo(DateOnly day, PresentsOn on) => Math.Max(0, In(day.Year, on).DayNumber - day.DayNumber);

    /// <summary>"Christmas Eve" or "Christmas", as in "12 sleeps until Christmas Eve".</summary>
    public static string Name(PresentsOn on) => on == PresentsOn.ChristmasEve ? "Christmas Eve" : "Christmas";
}
