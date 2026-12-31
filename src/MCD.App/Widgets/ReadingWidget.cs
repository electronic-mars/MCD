using System.Text.Json;
using System.Text.Json.Nodes;
using Mcd.App.Dock;
using Mcd.Core.Settings;
using Mcd.Sensors.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mcd.App.Widgets;

/// <summary>
/// Any one reading of the sensors page: a drive's writing, a graphics card's
/// watts, the memory left.
/// </summary>
/// <remarks>
/// The readings with a widget of their own - the loads, the temperatures, the
/// charge of a mouse - keep it: see <see cref="WidgetCatalog.Showing"/>.
/// </remarks>
public sealed class ReadingWidget(WidgetContext context, WidgetConfig entry)
    : WidgetViewModel(context, entry)
{
    public const string Type = "mcd.reading";

    public override string TypeId => Type;

    /// <summary>The one chip, for the template to hold directly - see GaugeWidget.Front.</summary>
    public Metric? Front { get; private set; }

    /// <summary>
    /// The settings of a widget that shows this reading.
    /// </summary>
    /// <remarks>
    /// The unit is written down beside the key: how wide the chip is follows
    /// from it, and the width is decided before a driver still loading has
    /// said what it can read.
    /// </remarks>
    public static WidgetConfig Of(SensorDescriptor sensor) => WidgetConfig.New(Type) with
    {
        Config = WidgetJson.Object(("sensor", sensor.Key.Value), ("unit", sensor.Unit)),
    };

    private string Key => WidgetOptions.Text(Options, "sensor") ?? string.Empty;

    private SensorDescriptor? Found => Sensors.Catalog.FirstOrDefault(d => d.Key.Value == Key);

    public override void Attach()
    {
        string key = Key;
        string unit = WidgetOptions.Text(Options, "unit") ?? string.Empty;
        SensorDescriptor? known = Found;

        Front = new Metric(
            "reading",
            known is null ? "Activity" : IconFor(known),
            known is null ? Loc.Tr("WidgetGaugeName", "Reading") : Caption(known),
            unit,
            sensors => sensors.Catalog.FirstOrDefault(d => d.Key.Value == key))
        {
            Spacing = GaugeWidget.Gap(Orientation),
            Accent = Context.Accent,
            Braun = Context.Backdrop == "braun",
            Sample = Readable.Widest(unit),
            WarnAt = unit == "%" ? WidgetOptions.Number(Options, "warn") : null,
            CritAt = unit == "%" ? WidgetOptions.Number(Options, "crit") : null,
            IconFound = IconFor,
            NameFound = Caption,
        };

        Front.SizeFor(
            ReadingIcon,
            ReadingFont,
            narrow: Orientation == Orientation.Vertical,

            // Not down the side of a screen: see TempWidget.
            subtitle: Density == DockDensity.Default && Orientation == Orientation.Horizontal);

        OnPropertyChanged(nameof(Front));
    }

    public override void Tick(SensorSnapshot snapshot)
    {
        Front?.Update(Sensors, snapshot);

        if (Front?.Sensor is null && _waited < Patience)
        {
            _waited++;
        }
    }

    /// <summary>How many ticks a missing sensor is given before its slots are handed back.</summary>
    private const int Patience = 10;

    private int _waited;

    public override bool Matters => Front?.Sensor is not null || _waited < Patience;

    public override bool Possible => Matters;

    /// <summary>Under its icon: its own caption, the name somebody gave the reading, or a word short enough for the bar.</summary>
    private string Caption(SensorDescriptor sensor) => WidgetFields.Own(Options) is { } own ? own
        : Names.Renamed(sensor.Key) ? Names.For(sensor) : SensorNames.Short(sensor);

    public override string Called => WidgetFields.Own(Options) is { } own ? own : Found is { } sensor ? Names.For(sensor) : Key;

    public override string Summarise() => Called;

    public override double Length() =>
        Front is null ? 60 : Orientation == Orientation.Vertical ? Front.Height() : Front.Width();

    public override FrameworkElement CreateEditor(Action<JsonElement?> changed)
    {
        // Temperatures and charges have widgets of their own, with settings
        // that suit them.
        SensorDescriptor[] all =
        [
            .. Sensors.Catalog
                .Where(d => d.Kind != SensorKind.Temperature && d.Group != HardwareGroup.Peripheral)
                .OrderBy(d => d.Group)
                .ThenBy(d => d.Hardware, StringComparer.CurrentCulture)
                .ThenBy(d => d.Kind)
                .ThenBy(d => d.Label, StringComparer.CurrentCulture),
        ];

        var editor = new StackPanel { Spacing = 12 };
        var rest = new StackPanel { Spacing = 12 };

        editor.Children.Add(Mcd.App.Settings.Braun.Field(
            Loc.Tr("GaugeWhich", "Reading"),
            Mcd.App.Settings.Braun.Choice(
                [.. all.Select(Describe)],
                Array.FindIndex(all, d => d.Key.Value == Key),
                i =>
                {
                    changed(WidgetOptions.Merge(
                        Options,
                        ("sensor", JsonValue.Create(all[i].Key.Value)),
                        ("unit", JsonValue.Create(all[i].Unit))));

                    // Another reading has other settings.
                    Fill();
                })));

        editor.Children.Add(rest);
        Fill();

        return editor;

        void Fill()
        {
            rest.Children.Clear();
            string? unit = WidgetOptions.Text(Options, "unit");

            if (Found is { Group: HardwareGroup.Network, Kind: SensorKind.BytesPerSecond } net)
            {
                rest.Children.Add(WidgetFields.RateUnit(
                    unit == Readable.BitRate,
                    bits => changed(WidgetOptions.Merge(
                        Options, ("unit", JsonValue.Create(bits ? Readable.BitRate : net.Unit))))));
            }

            if (unit == "%")
            {
                rest.Children.Add(WidgetFields.Limits(() => Options, changed));
            }

            rest.Children.Add(WidgetFields.Caption(() => Options, changed));
        }
    }

    private string Describe(SensorDescriptor sensor) =>
        SensorNames.Detail(sensor) is { Length: > 0 } detail
            ? $"{Names.For(sensor)} \u2014 {detail}"
            : Names.For(sensor);

    internal static string IconFor(SensorDescriptor sensor) => sensor.Kind switch
    {
        SensorKind.Fan => "Fan",
        SensorKind.BytesPerSecond when sensor.Group == HardwareGroup.Network =>
            SensorNames.Slot(sensor.Key) == "up" ? "ArrowUp" : "ArrowDown",
        _ => TempWidget.IconFor(sensor.Group),
    };

    public override bool Pressable => true;

    /// <summary>A press opens the last hour of what this widget reads.</summary>
    public override FrameworkElement? Details() =>
        Front?.Sensor is { } sensor
            ? ReadingHistory.Panel([(Names.For(sensor), sensor with { Unit = Front.Unit.Length > 0 ? Front.Unit : sensor.Unit })])
            : null;
}
