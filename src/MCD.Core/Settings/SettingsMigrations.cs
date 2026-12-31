using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Mcd.Core.Settings;

/// <summary>
/// Brings a settings file written by an older version up to date.
/// </summary>
/// <remarks>
/// Each step moves the file forward by exactly one version and is kept for good.
/// Someone who skips five releases runs all five steps in order; a step that
/// were ever rewritten to "do the right thing overall" would break for them and
/// for nobody the author could test against.
/// </remarks>
public static class SettingsMigrations
{
    public static SettingsModel Apply(SettingsModel model, ILogger log)
    {
        SettingsModel current = model;

        while (current.SchemaVersion < SettingsDefaults.SchemaVersion)
        {
            int from = current.SchemaVersion;

            current = from switch
            {
                1 => ToTwo(current),
                2 => ToThree(current),
                3 => ToFour(current),
                4 => ToFive(current),
                5 => ToSix(current),
                6 => ToSeven(current),
                7 => ToEight(current),
                8 => ToNine(current),
                9 => ToTen(current),
                _ => current with { SchemaVersion = SettingsDefaults.SchemaVersion },
            };

            log.LogInformation("settings.migrated from={From} to={To}", from, current.SchemaVersion);
        }

        return current;
    }

    /// <summary>
    /// Version 2 adds the temperature widget.
    /// </summary>
    /// <remarks>
    /// Appended to every dock that does not already have one rather than left to
    /// the defaults, which only ever apply to a monitor being seen for the first
    /// time. Without this, everyone who ran version 1 would have to delete their
    /// settings - and with them their monitor layout - to get the feature the
    /// release is about.
    /// </remarks>
    private static SettingsModel ToTwo(SettingsModel model) => model with
    {
        SchemaVersion = 2,
        Monitors = [.. model.Monitors.Select(WithTemperature)],
    };

    /// <summary>Version 3 adds the launcher, at the opposite end from the readings.</summary>
    private static SettingsModel ToThree(SettingsModel model) => model with
    {
        SchemaVersion = 3,
        Monitors = [.. model.Monitors.Select(WithLauncher)],
    };

    /// <summary>
    /// Version 4 flattens the three regions into one run of widgets, with
    /// spacers standing where the free stretches of bar used to be.
    /// </summary>
    /// <remarks>
    /// The spacers are placed so the bar looks exactly as it did: one before
    /// the centre group keeps it centred, one before the end group pushes it to
    /// the far end, and a centre group with nothing after it gets a trailing
    /// spacer so it stays in the middle rather than sliding to the end.
    /// </remarks>
    private static SettingsModel ToFour(SettingsModel model) => model with
    {
        SchemaVersion = 4,
        Monitors = [.. model.Monitors.Select(Flatten)],
    };

    /// <summary>
    /// The invisible widget that held free length open before schema 7.
    /// </summary>
    /// <remarks>
    /// Kept here rather than in the model: version 4 has to go on producing
    /// exactly what it always produced, and version 7 takes them all out again.
    /// Nothing outside this file has any business making one.
    /// </remarks>
    private static WidgetConfig Spacer() => WidgetConfig.New("mcd.spacer");

    private static MonitorConfig Flatten(MonitorConfig monitor)
    {
        if (monitor.Bands is not { } bands)
        {
            // A fresh entry, already living on the defaults.
            return monitor;
        }

        List<WidgetConfig> flat = [.. bands.Start];

        if (!bands.Center.IsEmpty)
        {
            flat.Add(Spacer());
            flat.AddRange(bands.Center);
        }

        if (!bands.End.IsEmpty)
        {
            flat.Add(Spacer());
            flat.AddRange(bands.End);
        }
        else if (!bands.Center.IsEmpty)
        {
            flat.Add(Spacer());
        }

        return monitor with { Widgets = [.. flat], Bands = null };
    }

    /// <summary>
    /// Version 5 puts the launcher on every dock that lacks one, at the start
    /// of the run. Pinned programs live inside the launcher widget, and a dock
    /// without one silently showed none of them - which read as pinning being
    /// broken, not as a widget being absent. Anyone who does not want it
    /// removes it in the settings like any other widget.
    /// </summary>
    private static SettingsModel ToFive(SettingsModel model) => model with
    {
        SchemaVersion = 5,
        Monitors = [.. model.Monitors.Select(WithLauncherAnywhere)],
    };

    /// <summary>
    /// Version 6 breaks the composite widgets into atoms: one widget per
    /// reading, per temperature sensor, per pinned icon. Every slot on the bar
    /// becomes a thing of its own that can be dragged, added and removed alone.
    /// </summary>
    /// <remarks>
    /// The order of the run is preserved exactly - each composite is replaced
    /// in place by its parts, in the order it drew them. The launcher expands
    /// into the shared pinned list as it stood, which from here on lives on
    /// each dock rather than in one list for all of them.
    /// </remarks>
    private static SettingsModel ToSix(SettingsModel model) => model with
    {
        SchemaVersion = 6,
        Monitors =
        [
            .. model.Monitors.Select(m => m with
            {
                Widgets = [.. m.Widgets.SelectMany(w => Atoms(w, model.App.Launcher))],
            })
        ],
    };

    /// <summary>
    /// Version 7 makes the bar a row of slots and drops the spacers.
    /// </summary>
    /// <remarks>
    /// A spacer was an invisible widget that held free length open, which meant
    /// the only places a widget could go were the ends of those three stretches
    /// - and a person aiming at what looked like an empty slot was told nothing
    /// when it refused. Now every widget carries the slot it sits at, empty
    /// slots are simply empty, and a spacer has nothing left to do. Each dock
    /// packs its widgets onto the first free slots the next time it is built,
    /// in the order they were in.
    /// </remarks>
    /// <summary>
    /// Version 8 gives every bar the battery and the Wi-Fi.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Added rather than left to be found. On a laptop the charge is the one
    /// reading that decides what somebody does next, and a bar arranged before
    /// these existed would never show it unless its owner went looking for a
    /// widget they had no reason to know had been added.
    /// </para>
    /// <para>
    /// Nothing already on the bar moves: both arrive unplaced, so they take
    /// the first free slots after everything else, and on a machine they are
    /// not about - a desktop, or a machine on a cable - they take none at all
    /// and cost the arrangement nothing. A bar that already has one keeps the
    /// one it has rather than gaining a second.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Version 9 puts the settings widget on every bar.
    /// </summary>
    /// <remarks>
    /// The one widget that must not be left to be found. It exists for the
    /// person who never discovered that a bar answers a right click - and
    /// that person is, by definition, not going to go looking through a
    /// settings window for a widget called Settings. Version 8 made this
    /// argument about the battery and then left the door itself only in the
    /// set a brand-new screen gets.
    ///
    /// It goes on the end, unplaced, so nothing already arranged moves; and
    /// anyone who has learnt the right click can take it off again.
    /// </remarks>
    private static SettingsModel ToNine(SettingsModel model) => model with
    {
        SchemaVersion = 9,
        Monitors = [.. model.Monitors.Select(WithTheDoor)],
    };

    /// <summary>
    /// Version 10 makes the Maximum profile the soft one.
    /// </summary>
    /// <remarks>
    /// 0.1.24 shipped a Maximum that lifted whatever frequency ceilings the
    /// plan had and set the keenest turbo; on an i9-14900HX that took the
    /// processor to its 100 °C limit in seconds, and the machine stuttered as
    /// it throttled. That version wrote the profile into every settings file
    /// on its first start, so a new default alone would never reach them: a
    /// Maximum still exactly as 0.1.24 left it is replaced. One somebody
    /// changed by hand is theirs, and stays.
    /// </remarks>
    private static SettingsModel ToTen(SettingsModel model)
    {
        var hot = new CpuProfile { Mode = CpuProfile.Performance, Boost = 2, MaxP = 0, MaxE = 0 };

        return model with
        {
            SchemaVersion = 10,
            Processor = model.Processor.Max == hot
                ? model.Processor with { Max = new ProcessorSettings().Max }
                : model.Processor,
        };
    }

    private static MonitorConfig WithTheDoor(MonitorConfig monitor) =>
        monitor.Widgets.Any(w => w.TypeId == "mcd.settings")
            ? monitor
            : monitor with { Widgets = [.. monitor.Widgets, WidgetConfig.New("mcd.settings")] };

    private static SettingsModel ToEight(SettingsModel model) => model with
    {
        SchemaVersion = 8,
        Monitors = [.. model.Monitors.Select(WithConditional)],
    };

    private static MonitorConfig WithConditional(MonitorConfig monitor)
    {
        var widgets = monitor.Widgets.ToList();

        foreach (string typeId in (string[])["mcd.battery", "mcd.wifi"])
        {
            if (!widgets.Any(w => w.TypeId == typeId))
            {
                widgets.Add(WidgetConfig.New(typeId));
            }
        }

        return monitor with { Widgets = [.. widgets] };
    }

    private static SettingsModel ToSeven(SettingsModel model) => model with
    {
        SchemaVersion = 7,
        Monitors =
        [
            .. model.Monitors.Select(m => m with
            {
                Widgets =
                [
                    .. m.Widgets
                        .Where(w => w.TypeId != "mcd.spacer")
                        .Select(w => w with { Cell = -1 })
                ],
            })
        ],
    };

    private static IEnumerable<WidgetConfig> Atoms(
        WidgetConfig entry, ImmutableArray<LaunchItem> pinned)
    {
        switch (entry.TypeId)
        {
            case "mcd.load":
                foreach (string reading in Readings(entry))
                {
                    yield return DockContents.Gauge(reading);
                }

                break;

            case "mcd.temperature":
                int? warn = Number(entry, "warn");
                int? crit = Number(entry, "crit");

                string[] sensors = Text(entry, "mode") == "chosen"
                    ? [.. Strings(entry, "sensors")]
                    : [];

                if (sensors.Length == 0)
                {
                    // The hottest reading, whichever it is - one widget, no key.
                    yield return Temp(sensor: null, warn, crit);
                    break;
                }

                foreach (string sensor in sensors)
                {
                    yield return Temp(sensor, warn, crit);
                }

                break;

            case "mcd.launcher":
                foreach (LaunchItem item in pinned)
                {
                    yield return WidgetConfig.New("mcd.icon") with
                    {
                        Config = WidgetJson.Object(
                            ("target", item.Target),
                            ("name", item.Name.Length > 0 ? item.Name : null),
                            ("icon", item.Icon.Length > 0 ? item.Icon : null)),
                    };
                }

                break;

            default:
                yield return entry;
                break;
        }
    }

    private static WidgetConfig Temp(string? sensor, int? warn, int? crit) =>
        WidgetConfig.New("mcd.temp") with
        {
            // Each object gets values of its own: a JsonNode belongs to one
            // parent, so nothing here may be shared between two configs.
            Config = WidgetJson.Object(
                ("sensor", sensor),
                ("warn", warn is { } w ? JsonValue.Create(w) : null),
                ("crit", crit is { } c ? JsonValue.Create(c) : null)),
        };

    /// <summary>The readings the load widget was showing; all of them when unset.</summary>
    private static IEnumerable<string> Readings(WidgetConfig entry)
    {
        if (Property(entry, "readings") is { ValueKind: JsonValueKind.Array } list)
        {
            // "net" is what the download reading was called before send and
            // receive were separated.
            return list.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() == "net" ? "down" : v.GetString()!);
        }

        return ["cpu", "ram", "up", "down", "gpu"];
    }

    private static string? Text(WidgetConfig entry, string name) =>
        Property(entry, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? Number(WidgetConfig entry, string name) =>
        Property(entry, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out int n)
            ? n
            : null;

    private static IEnumerable<string> Strings(WidgetConfig entry, string name = "sensors") =>
        Property(entry, name) is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString()!)
            : [];

    private static JsonElement? Property(WidgetConfig entry, string name) =>
        entry.Config is { ValueKind: JsonValueKind.Object } config
        && config.TryGetProperty(name, out JsonElement value)
            ? value
            : null;

    private static MonitorConfig WithLauncherAnywhere(MonitorConfig monitor) =>
        monitor.Widgets.Any(w => w.TypeId == "mcd.launcher")
            ? monitor
            : monitor with { Widgets = [WidgetConfig.New("mcd.launcher"), .. monitor.Widgets] };

    private static MonitorConfig WithTemperature(MonitorConfig monitor) =>
        Add(monitor, "mcd.temperature", atStart: false);

    private static MonitorConfig WithLauncher(MonitorConfig monitor) =>
        Add(monitor, "mcd.launcher", atStart: true);

    /// <summary>The dock with one more widget, unless it already had one.</summary>
    private static MonitorConfig Add(MonitorConfig monitor, string typeId, bool atStart)
    {
        DockBands bands = monitor.Bands ?? new DockBands();

        if (All(bands).Any(w => w.TypeId == typeId))
        {
            return monitor;
        }

        return monitor with
        {
            Bands = atStart
                ? bands with { Start = [.. bands.Start, WidgetConfig.New(typeId)] }
                : bands with { End = [.. bands.End, WidgetConfig.New(typeId)] },
        };
    }

    private static IEnumerable<WidgetConfig> All(DockBands bands) =>
        bands.Start.Concat(bands.Center).Concat(bands.End);
}
