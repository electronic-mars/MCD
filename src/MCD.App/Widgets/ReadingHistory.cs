using System.Globalization;
using Mcd.Sensors;
using Mcd.Sensors.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mcd.App.Widgets;

/// <summary>
/// The last hour of every reading, and the panel a press on a reading opens
/// to show it.
/// </summary>
/// <remarks>
/// <para>
/// A figure on the bar says how things are this second; whether they were the
/// same a minute ago - a processor busy for a moment or busy for half an hour,
/// a drive warming up or cooling down - is the question that number cannot
/// answer, and the one people asked monitoring programs for.
/// </para>
/// <para>
/// Kept for every reading, not only the ones on a bar: an hour of one value a
/// second is 3 600 numbers, some thirty readings make a few hundred kilobytes,
/// and a history that starts the moment somebody adds the widget is a history
/// of nothing. Written on the hub's thread, read on the interface thread.
/// </para>
/// </remarks>
public static class ReadingHistory
{
    private const int Hour = 3600;

    private static readonly Dictionary<SensorKey, Ring> Rings = [];
    private static readonly Lock Gate = new();

    public static void Start(SensorHub hub) => hub.Updated += (_, snapshot) => Record(snapshot);

    private static void Record(SensorSnapshot snapshot)
    {
        lock (Gate)
        {
            foreach ((SensorKey key, SensorReading reading) in snapshot.Readings)
            {
                if (!Rings.TryGetValue(key, out Ring? ring))
                {
                    Rings[key] = ring = new Ring();

                    // An hour that has already happened, so the panel of a
                    // recording is not a line that starts at its right edge.
                    if (Mcd.Interop.Demo.On)
                    {
                        for (int ago = Hour - 1; ago > 0; ago--)
                        {
                            ring.Add((float)Mcd.Interop.Demo.Past(key.Value, ago));
                        }
                    }
                }

                ring.Add(reading.HasValue ? (float)reading.Value : float.NaN);
            }
        }
    }

    /// <summary>The last hour, oldest first, one value a second; gaps are NaN.</summary>
    public static float[] Of(SensorKey key)
    {
        lock (Gate)
        {
            return Rings.TryGetValue(key, out Ring? ring) ? ring.Copy() : [];
        }
    }

    private sealed class Ring
    {
        private readonly float[] _values = new float[Hour];
        private int _next;
        private int _count;

        public void Add(float value)
        {
            _values[_next] = value;
            _next = (_next + 1) % Hour;
            _count = Math.Min(_count + 1, Hour);
        }

        public float[] Copy()
        {
            var copy = new float[_count];

            for (int i = 0; i < _count; i++)
            {
                copy[i] = _values[(_next - _count + i + Hour) % Hour];
            }

            return copy;
        }
    }

    /// <summary>
    /// The panel for one or more readings: per reading its name, the line of
    /// the last hour, and the lowest, the average and the highest over it.
    /// </summary>
    /// <param name="below">What stands under the charts, if anything.</param>
    public static FrameworkElement Panel(
        IEnumerable<(string Name, SensorDescriptor Sensor)> readings, FrameworkElement? below = null)
    {
        var stack = new StackPanel { Spacing = 14, Width = Wide };

        foreach ((string name, SensorDescriptor sensor) in readings)
        {
            stack.Children.Add(Chart(name, sensor, Of(sensor.Key)));
        }

        if (below is not null)
        {
            stack.Children.Add(below);
        }

        return stack;
    }

    /// <summary>How wide a panel of charts is.</summary>
    internal const double Wide = 280;

    /// <summary>What a chart is about, and the figure it stands at now.</summary>
    internal static Grid Title(string name, string value) => Ends(
        new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
        new TextBlock { Text = value, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

    /// <summary>The ground a chart's line is drawn on.</summary>
    internal static Canvas Field() => new()
    {
        Width = Wide,
        Height = 64,
        Background = Palette.Get("SubtleFillColorSecondaryBrush"),
    };

    internal static Microsoft.UI.Xaml.Shapes.Polyline Line() => new()
    {
        Stroke = Palette.Get("AccentFillColorDefaultBrush"),
        StrokeThickness = 1.5,
        StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
    };

    /// <summary>Under a chart: how far back its left edge is, and "now" at the right one.</summary>
    internal static Grid Axis(string start) => Ends(
        new TextBlock { Text = start, FontSize = 11, Opacity = 0.6 },
        new TextBlock { Text = Loc.Tr("HistoryNow", "now"), FontSize = 11, Opacity = 0.6 });

    private static Grid Ends(TextBlock left, TextBlock right)
    {
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(right, 1);
        line.Children.Add(left);
        line.Children.Add(right);
        return line;
    }

    private static FrameworkElement Chart(string name, SensorDescriptor sensor, float[] values)
    {
        var block = new StackPanel { Spacing = 6 };
        float[] known = [.. values.Where(v => !float.IsNaN(v))];

        // The figure and its unit stay on one line when the summary wraps:
        // "69" ending one line and "°C" starting the next read as two things.
        string Say(double v) => Readable.Value(v, sensor.Unit).Replace(' ', ' ');

        block.Children.Add(Title(name, known.Length > 0 ? Say(known[^1]) : "—"));

        // The scale stands beside the chart rather than in it: a processor at
        // rest draws its line along the very bottom, through any figure there.
        const double wide = Wide - 54;

        Canvas canvas = Field();
        canvas.Width = wide;
        double tall = canvas.Height;

        var plot = new Grid();
        plot.Children.Add(canvas);
        canvas.HorizontalAlignment = HorizontalAlignment.Left;

        if (known.Length > 1)
        {
            double low = known.Min(), high = known.Max();

            // A flat line in the middle rather than a line glued to the floor
            // when nothing moved; and a little air above and below otherwise.
            double floor = sensor.Kind == SensorKind.Load ? 0
                : Math.Max(Math.Min(0, low), low - Math.Max(1, (high - low) * 0.15));
            double ceiling = sensor.Kind == SensorKind.Load ? Math.Max(100, high) : high + Math.Max(1, (high - low) * 0.15);

            // Whole figures, so that the scale says exactly where it stands: a
            // line half way between "38" and "40" would otherwise be 38 too.
            if (sensor.Unit != "GHz")
            {
                (floor, ceiling) = (Math.Floor(floor), Math.Ceiling(ceiling));
            }

            Microsoft.UI.Xaml.Shapes.Polyline line = Line();

            // Over as much as there is: a program started ten minutes ago has
            // ten minutes to show, and squeezed into the last sixth of an
            // hour-wide box it looked like nothing at all. The right edge is
            // always "now"; the label on the left says how far back it goes.
            double step = wide / (values.Length - 1);
            double start = 0;

            for (int i = 0; i < values.Length; i++)
            {
                if (float.IsNaN(values[i]))
                {
                    continue;
                }

                double y = tall - ((values[i] - floor) / (ceiling - floor) * tall);
                line.Points.Add(new Windows.Foundation.Point(start + (i * step), Math.Clamp(y, 0, tall)));
            }

            canvas.Children.Add(line);

            foreach ((double value, VerticalAlignment at) in new[]
            {
                (ceiling, VerticalAlignment.Top),
                (floor, VerticalAlignment.Bottom),
            })
            {
                plot.Children.Add(new TextBlock
                {
                    Text = Say(value),
                    FontSize = 11,
                    Opacity = 0.6,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = at,
                });
            }
        }

        block.Children.Add(plot);

        int minutes = Math.Max(1, (int)Math.Round(values.Length / 60.0));
        Grid axis = Axis(string.Format(CultureInfo.CurrentCulture, Loc.Tr("HistoryAgo", "{0} min ago"), minutes));
        axis.Width = wide;
        axis.HorizontalAlignment = HorizontalAlignment.Left;
        block.Children.Add(axis);

        block.Children.Add(new TextBlock
        {
            FontSize = 12,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
            Text = known.Length > 0
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("HistorySpread", "Lowest {0} · average {1} · highest {2}"),
                    Say(known.Min()),
                    Say(known.Average()),
                    Say(known.Max()))
                : Loc.Tr("HistoryNothing", "No data yet."),
        });

        return block;
    }
}
