using System.Text.Json;
using System.Text.Json.Nodes;
using Mcd.App.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mcd.App.Widgets;

/// <summary>
/// The settings several kinds of reading have in common.
/// </summary>
/// <remarks>
/// Each takes a way to ask for the widget's options rather than the options:
/// the editor stays on the page while they change under it.
/// </remarks>
internal static class WidgetFields
{
    /// <summary>The caption given to this one widget, or null.</summary>
    public static string? Own(JsonElement? options) =>
        WidgetOptions.Text(options, "caption") is { Length: > 0 } own ? own : null;

    public static FrameworkElement Caption(Func<JsonElement?> options, Action<JsonElement?> changed)
    {
        var box = new TextBox
        {
            Text = Own(options()) ?? string.Empty,
            PlaceholderText = Loc.Tr("CaptionAuto", "Automatic"),
            Width = 220,

            // Captions on the bar are cut at a hundred points.
            MaxLength = 24,
        };

        box.LostFocus += (_, _) =>
        {
            string typed = box.Text.Trim();

            if (typed != (Own(options()) ?? string.Empty))
            {
                changed(WidgetOptions.Merge(
                    options(), ("caption", typed.Length > 0 ? JsonValue.Create(typed) : null)));
            }
        };

        return Braun.Field(
            Loc.Tr("CaptionOwn", "Caption"),
            box,
            Loc.Tr("CaptionOwnHint", "For this widget only. On compact and side bars it is in the tooltip."));
    }

    /// <summary>Where the load turns yellow and where it turns red. Nowhere, until somebody says so.</summary>
    public static FrameworkElement Limits(Func<JsonElement?> options, Action<JsonElement?> changed)
    {
        // One under the other: side by side they are wider than the column.
        var limits = new StackPanel { Spacing = 8 };
        limits.Children.Add(Limit(Loc.Tr("LoadWarnAt", "Yellow from, %"), "warn"));
        limits.Children.Add(Limit(Loc.Tr("LoadCritAt", "Red from, %"), "crit"));

        return Braun.Field(Loc.Tr("LoadLimits", "Color at high load"), limits);

        NumberBox Limit(string header, string key)
        {
            var number = new NumberBox
            {
                Header = header,
                Width = 220,
                HorizontalAlignment = HorizontalAlignment.Left,
                Minimum = 1,
                Maximum = 100,
                SmallChange = 5,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                PlaceholderText = Loc.Tr("LimitOff", "Off"),
                Value = WidgetOptions.Number(options(), key) ?? double.NaN,
            };

            number.ValueChanged += (_, _) => changed(WidgetOptions.Merge(
                options(),
                (key, double.IsNaN(number.Value) ? null : JsonValue.Create((int)number.Value))));

            return number;
        }
    }

    /// <summary>Network speed as Windows counts it or as a provider does.</summary>
    public static FrameworkElement RateUnit(bool bits, Action<bool> changed) =>
        Braun.Field(
            Loc.Tr("RateUnit", "Unit"),
            Braun.Choice(
                [Loc.Tr("RateBytes", "Megabytes per second (MB/s)"), Loc.Tr("RateBits", "Megabits per second (Mbit/s)")],
                bits ? 1 : 0,
                i => changed(i == 1)));
}
