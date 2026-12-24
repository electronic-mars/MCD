using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcd.App.Dock;
using Mcd.App.Settings;
using Mcd.Core.Settings;
using Mcd.Core.Usage;
using Mcd.Sensors.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mcd.App.Widgets;

/// <summary>
/// How much of the Claude plan's limits is used: the five hours, the week, or
/// both.
/// </summary>
/// <remarks>
/// The figures are the Claude app's own, up to a quarter of an hour old: see
/// <see cref="ClaudeLimits"/>. They dim once it has missed two checks, and
/// give way to a dash once the limit has renewed since - what is used of it
/// now, nobody has asked yet.
/// </remarks>
public sealed class ClaudeWidget(WidgetContext context, WidgetConfig entry)
    : WidgetViewModel(context, entry)
{
    public const string Type = "mcd.claude";

    public override string TypeId => Type;

    public ObservableCollection<Metric> Metrics { get; } = [];

    /// <summary>The chips, for the template to hold directly - see GaugeWidget.Front.</summary>
    public Metric? Front => Metrics.Count > 0 ? Metrics[0] : null;

    public Metric? Second => Metrics.Count > 1 ? Metrics[1] : null;

    public Visibility SecondShown => Second is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// The icon over the figures, down the side of a screen: "5h 34 %" fills
    /// the width of the bar there, and leaves none for an icon beside it.
    /// </summary>
    public Visibility HeadShown =>
        Orientation == Orientation.Vertical && Both ? Visibility.Visible : Visibility.Collapsed;

    public string HeadIcon => Icons.For("claude", "Hourglass");

    public double HeadIconSize => ReadingIcon;

    public double HeadStroke => 36 / HeadIconSize;

    private bool Both => WidgetOptions.Text(Options, "show") is not (ClaudeUsage.Session or ClaudeUsage.Week);

    private bool Left => WidgetOptions.Number(Options, "left") is 1;

    private static int Warning(JsonElement? config) => WidgetOptions.Number(config, "warn") ?? 75;

    internal static int Critical(JsonElement? config) => WidgetOptions.Number(config, "crit") ?? 90;

    internal static bool Notifies(JsonElement? config) => WidgetOptions.Number(config, "notify") is not 0;

    /// <summary>Whether a widget set up like this is about this limit; one model's week goes with the week.</summary>
    internal static bool Shows(JsonElement? config, string limit) => WidgetOptions.Text(config, "show") switch
    {
        ClaudeUsage.Session => limit == ClaudeUsage.Session,
        ClaudeUsage.Week => limit != ClaudeUsage.Session,
        _ => true,
    };

    internal static string NameOf(string limit) => limit switch
    {
        ClaudeUsage.Session => Loc.Tr("ClaudeSession", "5 hours"),
        ClaudeUsage.Opus => "Opus · " + Loc.Tr("ClaudeWeek", "Week"),
        ClaudeUsage.Sonnet => "Sonnet · " + Loc.Tr("ClaudeWeek", "Week"),
        _ => Loc.Tr("ClaudeWeek", "Week"),
    };

    /// <summary>"5 hours · used", for the hover and the panel: a bare per cent does not say of what.</summary>
    private string Meaning(string limit) => string.Format(
        CultureInfo.CurrentCulture,
        Left ? Loc.Tr("ClaudeLeft", "{0} · left") : Loc.Tr("ClaudeUsed", "{0} · used"),
        NameOf(limit));

    /// <summary>When a limit renews, in as many words as is known.</summary>
    internal static string Renewal(ClaudeLimit limit, DateTimeOffset now)
    {
        if (limit.Renews is not { } at)
        {
            return limit.Id == ClaudeUsage.Session && limit.Used == 0
                ? Loc.Tr("ClaudeIdle", "Starts with your next message")
                : Loc.Tr("ClaudeRenewsUnknown", "Reset time not known yet");
        }

        return now >= at
            ? Loc.Tr("ClaudeRenewed", "Has reset since the last check")
            : string.Format(
                CultureInfo.CurrentCulture,
                limit.Id == ClaudeUsage.Session
                    ? Loc.Tr("ClaudeRenewsBy", "Resets no later than {0}")
                    : Loc.Tr("ClaudeRenewsAt", "Resets: {0}"),
                Moment(at, now));
    }

    /// <summary>A time, with the day in front of it once it is not within a day of now.</summary>
    private static string Moment(DateTimeOffset at, DateTimeOffset now)
    {
        DateTimeOffset local = at.ToLocalTime();
        string time = local.ToString("t", CultureInfo.CurrentCulture);

        return (at - now).Duration() < TimeSpan.FromHours(12)
            ? time
            : local.ToString("ddd d MMM", CultureInfo.CurrentCulture) + ", " + time;
    }

    public override void Attach()
    {
        Metrics.Clear();
        _told = null;

        bool stacked = Density == DockDensity.Default && Orientation == Orientation.Horizontal;
        Thickness gap = GaugeWidget.Gap(Orientation);

        foreach (string limit in new[] { ClaudeUsage.Session, ClaudeUsage.Week }.Where(l => Shows(Options, l)))
        {
            bool second = Metrics.Count > 0;
            var sensor = new SensorDescriptor(
                ClaudeLimits.Key(limit, Left),
                SensorKind.Load,

                // Asked for, and looked at by nobody: no list has this reading.
                HardwareGroup.Peripheral,
                "Claude",
                Meaning(limit),
                "%");

            var metric = new Metric(limit, HeadIcon, NameOf(limit), "%", _ => sensor)
            {
                // Two limits under one icon, and far enough apart to be two.
                Spacing = second && Orientation == Orientation.Horizontal ? new Thickness(6, 0, gap.Right, 0) : gap,
                Accent = Context.Accent,
                Braun = Context.Backdrop == "braun",
                Bare = second || HeadShown == Visibility.Visible,
                Prefix = !Both || stacked ? string.Empty
                    : limit == ClaudeUsage.Session ? Loc.Tr("ClaudeSessionShort", "5h")
                    : Loc.Tr("ClaudeWeekShort", "7d"),
                Falls = Left,
                WarnAt = Left ? 100 - Warning(Options) : Warning(Options),
                CritAt = Left ? 100 - Critical(Options) : Critical(Options),
                OwnStory = true,
            };

            metric.SizeFor(ReadingIcon, ReadingFont, narrow: Orientation == Orientation.Vertical, subtitle: stacked);
            Metrics.Add(metric);
        }

        OnPropertyChanged(nameof(Front));
        OnPropertyChanged(nameof(Second));
        OnPropertyChanged(nameof(SecondShown));
    }

    /// <summary>The readings the hover was last written from.</summary>
    private SensorSnapshot? _told;

    public override void Tick(SensorSnapshot snapshot)
    {
        SensorSnapshot readings = ClaudeLimits.Readings;

        foreach (Metric metric in Metrics)
        {
            metric.Update(Sensors, readings);

            if (!ReferenceEquals(readings, _told))
            {
                ClaudeLimit? limit = ClaudeLimits.Now?.Limits.FirstOrDefault(l => l.Id == metric.Id);

                metric.Story = limit is null ? string.Empty : Renewal(limit, DateTimeOffset.Now);
                metric.StoryShown = limit is null ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        _told = readings;
    }

    public override string Summarise() =>
        Called + ": " + string.Join(", ", Metrics.Select(m => m.Label + " " + m.Text));

    public override double Length() => Orientation == Orientation.Vertical
        ? Metrics.Sum(m => m.Height()) + (HeadShown == Visibility.Visible ? HeadIconSize : 0)
        : Metrics.Sum(m => m.Width());

    public override FrameworkElement CreateEditor(Action<JsonElement?> changed)
    {
        // Kept here rather than read back on every press: see GaugeWidget.
        string[] choices = ["both", ClaudeUsage.Session, ClaudeUsage.Week];
        string show = Both ? "both" : WidgetOptions.Text(Options, "show")!;
        bool left = Left;
        bool notify = Notifies(Options);
        int warn = Warning(Options);
        int crit = Critical(Options);

        void Write() => changed(WidgetOptions.Merge(
            Options,
            ("show", JsonValue.Create(show)),
            ("left", JsonValue.Create(left ? 1 : 0)),
            ("notify", JsonValue.Create(notify ? 1 : 0)),
            ("warn", JsonValue.Create(warn)),
            ("crit", JsonValue.Create(crit))));

        NumberBox Level(int value, Action<int> set)
        {
            var number = new NumberBox
            {
                Width = 150,
                Minimum = 1,
                Maximum = 100,
                SmallChange = 5,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                Value = value,
            };

            number.ValueChanged += (_, _) =>
            {
                if (!double.IsNaN(number.Value))
                {
                    set((int)number.Value);
                    Write();
                }
            };

            return number;
        }

        var panel = new StackPanel { Spacing = 14 };

        panel.Children.Add(Braun.Field(
            Loc.Tr("ClaudeWhich", "Limits"),
            Braun.Choice(
                [
                    Loc.Tr("ClaudeBoth", "5 hours and week"),
                    NameOf(ClaudeUsage.Session),
                    NameOf(ClaudeUsage.Week),
                ],
                Array.IndexOf(choices, show),
                i =>
                {
                    show = choices[i];
                    Write();
                })));

        panel.Children.Add(Braun.Field(
            Loc.Tr("ClaudeShowLeft", "Show what is left"),
            Braun.Switch(left, on =>
            {
                left = on;
                Write();
            }),
            Loc.Tr("ClaudeShowLeftHint", "Instead of what is used.")));

        panel.Children.Add(Braun.Field(
            Loc.Tr("ClaudeWarnAt", "Amber from (% used)"), Level(warn, value => warn = value)));

        panel.Children.Add(Braun.Field(
            Loc.Tr("ClaudeCritAt", "Red from (% used)"), Level(crit, value => crit = value)));

        panel.Children.Add(Braun.Field(
            Loc.Tr("ClaudeNotify", "Notify at the red level"),
            Braun.Switch(notify, on =>
            {
                notify = on;
                Write();
            }),
            Loc.Tr("ClaudeNotifyHint", "One Windows notification per limit until it resets.")));

        return panel;
    }

    /// <summary>A press opens every limit there is, with what was used of it before.</summary>
    public override bool Pressable => true;

    public override FrameworkElement? Details()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        var stack = new StackPanel { Spacing = 14, Width = ReadingHistory.Wide };

        if (ClaudeLimits.Now is not { } usage)
        {
            stack.Children.Add(Small(ClaudeLimits.Here
                ? Loc.Tr("ClaudeUnread", "No data: the Claude app's file is empty or in a form this version does not know.")
                : Loc.Tr("ClaudeNothing", "No data yet: open the Claude app on this computer.")));

            return stack;
        }

        foreach (ClaudeLimit limit in usage.Limits)
        {
            stack.Children.Add(Chart(limit, now));
        }

        string check = string.Format(
            CultureInfo.CurrentCulture,
            Loc.Tr("ClaudeChecked", "The Claude app's last check: {0}"),
            Moment(usage.CheckedAt, now));

        stack.Children.Add(Small(now - usage.CheckedAt > ClaudeLimits.Old
            ? check + Environment.NewLine + Loc.Tr("ClaudeChecks", "It checks about every 15 minutes while it is open.")
            : check));

        return stack;
    }

    private static TextBlock Small(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.8,
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>One limit: its figure, the line of the last day or week, and when it renews.</summary>
    private StackPanel Chart(ClaudeLimit limit, DateTimeOffset now)
    {
        double Shown(double used) => Left ? 100 - used : used;

        bool session = limit.Id == ClaudeUsage.Session;
        TimeSpan span = session ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7);
        var canvas = ReadingHistory.Field();
        ClaudeReading? before = null;
        Microsoft.UI.Xaml.Shapes.Polyline? line = null;

        foreach (ClaudeReading reading in limit.History.Where(r => r.At >= now - span))
        {
            var point = new Windows.Foundation.Point(
                (1 - ((now - reading.At) / span)) * canvas.Width,
                canvas.Height * (1 - (Shown(reading.Used) / 100)));

            if (line is null || reading.At - before!.Value.At > TimeSpan.FromHours(1))
            {
                // Nobody looked for a while: a gap, not a line drawn across
                // it. A line starts as a dot - its point twice, and thick -
                // and stays one if this reading is alone.
                line = ReadingHistory.Line();
                line.StrokeThickness *= 3;
                line.Points.Add(point);
                canvas.Children.Add(line);
            }
            else if (line.Points.Count == 2)
            {
                line.StrokeThickness /= 3;
            }

            line.Points.Add(point);
            before = reading;
        }

        var block = new StackPanel { Spacing = 6 };

        block.Children.Add(ReadingHistory.Title(
            Meaning(limit.Id),
            limit.UsedAt(now) is { } used ? Readable.Value(Shown(used), "%") : Metric.Silent));
        block.Children.Add(canvas);
        block.Children.Add(ReadingHistory.Axis(session
            ? Loc.Tr("ClaudeDayAgo", "24 hours ago")
            : Loc.Tr("ClaudeWeekAgo", "7 days ago")));
        block.Children.Add(Small(Renewal(limit, now)));

        return block;
    }
}
