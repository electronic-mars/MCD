using System.Globalization;

namespace Mcd.Interop.Machine;

/// <summary>Why the machine is being kept awake without anybody having pressed the cup.</summary>
[Flags]
public enum AwakeReasons
{
    None = 0,
    Program = 1,
    SecondScreen = 2,
    Mains = 4,
}

/// <summary>What the cups on the bars ask for. The defaults are what the cup did before it had settings.</summary>
/// <param name="ScreenMayRest">The machine stays awake and the display may switch off.</param>
/// <param name="LowBattery">Let go at this charge while running on the battery; 0 for never.</param>
/// <param name="SecondScreen">Awake while more than one screen is connected.</param>
/// <param name="Mains">Awake while on mains power.</param>
public sealed record AwakeRules(
    bool ScreenMayRest = false,
    int LowBattery = 0,
    bool SecondScreen = false,
    bool Mains = false)
{
    /// <summary>Awake while any of these runs, by file name: "blender.exe".</summary>
    public IReadOnlyList<string> Programs { get; init; } = [];

    public bool HasConditions => SecondScreen || Mains || Programs.Count > 0;

    /// <summary>Whether anything has to be looked at while the cup is empty or full.</summary>
    public bool Watches => HasConditions || LowBattery > 0;

    /// <summary>
    /// Several cups, one machine: what is switched on for any of them is on.
    /// </summary>
    public static AwakeRules Together(IEnumerable<AwakeRules> cups)
    {
        AwakeRules[] all = [.. cups];

        return new AwakeRules(
            all.Any(c => c.ScreenMayRest),
            all.Select(c => c.LowBattery).DefaultIfEmpty().Max(),
            all.Any(c => c.SecondScreen),
            all.Any(c => c.Mains))
        {
            Programs = [.. all.SelectMany(c => c.Programs).Distinct(StringComparer.OrdinalIgnoreCase)],
        };
    }

    public bool SameConditions(AwakeRules other) =>
        SecondScreen == other.SecondScreen
        && Mains == other.Mains
        && Programs.SequenceEqual(other.Programs, StringComparer.OrdinalIgnoreCase);
}

/// <summary>What the machine looks like at one moment.</summary>
/// <param name="Running">The first chosen program found running, or null.</param>
public sealed record AwakeFacts(string? Running, int Screens, BatteryState Battery)
{
    public static AwakeFacts None { get; } = new(null, 1, BatteryState.None);
}

/// <summary>Whether the machine is kept awake, and by what.</summary>
/// <param name="Held">Somebody filled the cup, or it filled itself at the start.</param>
/// <param name="Until">When a filled cup empties itself; null for "when somebody says so".</param>
/// <param name="ByItself">It filled itself at the start; nobody pressed it.</param>
/// <param name="Holding">The conditions that are true now.</param>
/// <param name="Paused">The ones somebody has overruled by emptying the cup, until each next begins.</param>
/// <param name="Low">The charge is at the limit or under it.</param>
/// <param name="Anyway">Filled by hand while the charge was already low.</param>
public sealed record AwakeState(
    bool Held = false,
    DateTimeOffset? Until = null,
    bool ByItself = false,
    AwakeReasons Holding = AwakeReasons.None,
    AwakeReasons Paused = AwakeReasons.None,
    bool Low = false,
    bool Anyway = false)
{
    /// <summary>The conditions keeping the machine awake now.</summary>
    public AwakeReasons Because => Low ? AwakeReasons.None : Holding & ~Paused;

    public bool On => Held || Because != AwakeReasons.None;

    /// <summary>The cup filled, until a moment or until somebody empties it.</summary>
    /// <remarks>
    /// By hand it is filled even at a low charge: the limit empties the cup
    /// when the charge falls to it, and a press after that is somebody who
    /// has seen the charge and wants it anyway. A press that did nothing
    /// would only look broken.
    /// </remarks>
    public AwakeState Fill(DateTimeOffset? until, bool byItself, AwakeRules rules)
    {
        if (byItself && (Low || rules.HasConditions))
        {
            return this;
        }

        return this with
        {
            Held = true,
            Until = until,
            ByItself = byItself,
            Paused = AwakeReasons.None,
            Anyway = Low,
        };
    }

    /// <summary>
    /// The cup emptied by hand. The conditions true at this moment are set
    /// aside until each has ended and begun again, or the next look would
    /// fill the cup right after the press.
    /// </summary>
    public AwakeState Empty() => this with
    {
        Held = false,
        Until = null,
        ByItself = false,
        Paused = Holding,
        Anyway = false,
    };

    /// <summary>The same, a look at the machine later.</summary>
    public AwakeState Next(AwakeRules rules, AwakeFacts facts, DateTimeOffset now)
    {
        BatteryState battery = facts.Battery;

        bool low = rules.LowBattery > 0
            && battery is { Present: true, Plugged: false, Percent: >= 0 }
            && battery.Percent <= rules.LowBattery;

        AwakeReasons holding =
            (rules.Programs.Count > 0 && facts.Running is not null ? AwakeReasons.Program : 0)
            | (rules.SecondScreen && facts.Screens > 1 ? AwakeReasons.SecondScreen : 0)
            | (rules.Mains && battery.Plugged ? AwakeReasons.Mains : 0);

        bool anyway = Anyway && low;

        // With a condition set, the cup that filled itself gives way to it:
        // "until turned off" on top would leave the condition nothing to decide.
        bool held = Held
            && !(Until <= now)
            && !(low && !anyway)
            && !(ByItself && rules.HasConditions);

        return new AwakeState(
            held,
            held ? Until : null,
            held && ByItself,
            holding,
            Paused & holding,
            low,
            held && anyway);
    }
}

/// <summary>The times the cup shows and offers.</summary>
public static class AwakeTimes
{
    /// <summary>The widest <see cref="Figure"/> gets: the menu offers twelve hours at most.</summary>
    public const string Widest = "00:00";

    /// <summary>What is left, as the bar has room for it: "1:25", "0:07". A minute begun counts whole.</summary>
    public static string Figure(TimeSpan left)
    {
        int minutes = (int)Math.Ceiling(Math.Max(0, left.TotalMinutes));

        return string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}:{minutes % 60:00}");
    }

    /// <summary>
    /// The next round hours on the clock, the first at least a quarter of an
    /// hour away.
    /// </summary>
    public static IEnumerable<DateTimeOffset> RoundHours(DateTimeOffset now, TimeZoneInfo zone, int count)
    {
        DateTimeOffset here = TimeZoneInfo.ConvertTime(now, zone);
        DateTimeOffset hour = here - new TimeSpan(0, 0, here.Minute, here.Second, here.Millisecond, here.Microsecond);

        // Through UTC, so that on the night the clocks change every entry is
        // still an hour after the one before it.
        hour = new DateTimeOffset(hour.Ticks - (hour.Ticks % TimeSpan.TicksPerSecond), hour.Offset).AddHours(1);

        if (hour - now < TimeSpan.FromMinutes(15))
        {
            hour = hour.AddHours(1);
        }

        for (int i = 0; i < count; i++)
        {
            yield return TimeZoneInfo.ConvertTime(hour.AddHours(i), zone);
        }
    }
}
