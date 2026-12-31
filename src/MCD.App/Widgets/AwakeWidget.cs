using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcd.App.Settings;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Mcd.Sensors.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mcd.App.Widgets;

/// <summary>
/// A full cup, and the machine stays awake; an empty one, and it may sleep.
/// </summary>
/// <remarks>
/// <para>
/// For the machine that has to look like somebody is at it: a call that runs
/// long without a key pressed, a build that outlasts the screen saver, a
/// chat program that turns amber after five minutes. A press fills the cup,
/// another empties it; the right click offers a time after which it empties
/// itself, so that nobody leaves a laptop awake in a bag over a weekend.
/// </para>
/// <para>
/// On by default: the first cup on a bar in a run of the program fills
/// itself, so that putting the widget there is enough, and a cup that has
/// been emptied by hand stays empty until the program is started again.
/// Whether it was on is not saved - a restart is a fresh decision, and the
/// answer to it is "on".
/// </para>
/// <para>
/// Unless a cup is set to fill while something is so - a program runs, a
/// second screen is connected, the charger is in. Then the condition decides,
/// from the start of the program on, and a dot in the cup says that it did.
/// What is decided is in <see cref="AwakeState"/>; this only draws it.
/// </para>
/// </remarks>
public sealed class AwakeWidget(WidgetContext context, WidgetConfig entry)
    : GlyphWidget(context, entry)
{
    public const string Type = "mcd.awake";

    public override string TypeId => Type;

    /// <summary>
    /// Whether this run of the program has already decided about the cup.
    /// Static, because the bar rebuilds its widgets whenever a setting
    /// changes and a rebuilt cup must not fill itself again after somebody
    /// emptied it.
    /// </summary>
    private static bool _decided;

    /// <summary>Whether a bar that is on has a cup on it that is not hidden.</summary>
    private static bool _onBars;

    /// <summary>What a plain press starts, in minutes; 0 for "until turned off".</summary>
    private static readonly int[] Spans = [0, 15, 30, 60, 120, 240, 480];

    /// <summary>The charges offered as a limit, in per cent; 0 for none.</summary>
    private static readonly int[] Charges = [0, 10, 20, 30, 50];

    /// <summary>How long a plain press keeps the machine awake, or null for no end.</summary>
    private TimeSpan? Span =>
        WidgetOptions.Number(Options, "press") is int minutes and > 0 ? TimeSpan.FromMinutes(minutes) : null;

    private bool WithTime => WidgetOptions.Number(Options, "time") is 1;

    /// <summary>
    /// Hands over what the cups on the bars are set to.
    /// </summary>
    /// <remarks>
    /// The machine is let sleep again once no bar has a cup on it: the cup
    /// is the only thing that keeps it awake, and the only thing that shows
    /// that it is. Taken off a bar, it used to leave the machine awake with
    /// nothing anywhere to say so or to turn it off.
    /// </remarks>
    public static void Follow(SettingsModel settings)
    {
        AwakeRules[] cups =
        [
            .. settings.Monitors
                .Where(m => m.Enabled)
                .SelectMany(m => m.Widgets)
                .Where(w => w.TypeId == Type && !w.Hidden)
                .Select(w => RulesOf(w.Config))
        ];

        KeepAwake.Follow(AwakeRules.Together(cups));
        _onBars = cups.Length > 0;

        if (!_onBars && KeepAwake.On)
        {
            KeepAwake.Stop();
        }
    }

    private static AwakeRules RulesOf(JsonElement? options) => new(
        WidgetOptions.Number(options, "screenrests") is 1,
        WidgetOptions.Number(options, "battery") ?? 0,
        WidgetOptions.Number(options, "second") is 1,
        WidgetOptions.Number(options, "mains") is 1)
    {
        Programs = WidgetOptions.Text(options, "program") is { Length: > 0 } program ? [program] : [],
    };

    /// <summary>What was last written down, so the log has a line for each change and no more.</summary>
    private static (bool On, AwakeReasons Because) _said;

    public override void Tick(SensorSnapshot snapshot)
    {
        // On its first tick on a bar, not when it is made: a cup is also made
        // just to be measured, when one is carried over a bar, and carrying
        // one past a bar and letting go elsewhere switched the machine to
        // staying awake with no cup anywhere to say so.
        // Nor when it is only the picture on the settings page of one that is
        // hidden, or on a bar that is switched off.
        if (!_decided && _onBars)
        {
            _decided = true;
            KeepAwake.Start(Span, byItself: true);
        }

        AwakeState state = KeepAwake.State;

        if (_said != (state.On, state.Because))
        {
            _said = (state.On, state.Because);
            Context.Log.LogInformation(
                "awake.state on={On} held={Held} until={Until} because={Because} low={Low}",
                state.On, state.Held, state.Until, state.Because, state.Low);
        }

        Draw(
            state.On ? "CoffeeOn" : "CoffeeOff",
            faded: state.On ? 1 : 0.55,
            alert: false,
            Says(state));

        Marked = state.Because != AwakeReasons.None ? 1 : 0;
        FigureShown = WithTime ? Visibility.Visible : Visibility.Collapsed;

        if (WithTime)
        {
            FigureSize = ReadingFont;
            FigureWidth = Metric.Wide(AwakeTimes.Widest, FigureSize);
            FigureMargin = Orientation == Orientation.Vertical ? new Thickness(0, 2, 0, 0) : new Thickness(4, 0, 0, 0);

            // Nothing while only a condition holds: when that ends is not known.
            Figure = !state.Held ? string.Empty
                : state.Until is { } end ? AwakeTimes.Figure(end - DateTimeOffset.Now)
                : "\u221E";
        }
    }

    /// <summary>
    /// From the settings alone, never from what the cup says now: it takes
    /// the same room full, empty and with an hour left.
    /// </summary>
    public override double Length()
    {
        if (!WithTime)
        {
            return base.Length();
        }

        return Orientation == Orientation.Vertical
            ? ReadingIcon + ReadingFont + 12
            : ReadingIcon + 6 + 4 + Metric.Wide(AwakeTimes.Widest, ReadingFont) + 6;
    }

    /// <summary>The hover: whether the machine may sleep, why, and what a press does.</summary>
    private static string Says(AwakeState state)
    {
        var more = new List<string>();

        if (!state.On)
        {
            if (state.Low)
            {
                more.Add(Filled(Loc.Tr("AwakeLowTip", "The battery is at {0}% or less"), KeepAwake.Rules.LowBattery));
            }
            else if (state.Paused != AwakeReasons.None)
            {
                more.Add(Loc.Tr("AwakePausedTip", "Turned off by hand until the condition begins again"));
            }

            return Lines(Loc.Tr("AwakeOffTip", "The computer can sleep · Click to keep it awake"), more);
        }

        if (state.Held)
        {
            more.Add(state.Until is { } end
                ? Filled(Loc.Tr("AwakeFor", "Awake: {0} left"), Left(end - DateTimeOffset.Now))
                : Loc.Tr("AwakeUntilOff", "Awake until turned off"));
        }

        more.AddRange(Reasons(state.Because));

        string first = more[0] + " · " + Loc.Tr("AwakeOnTip", "Click to allow sleep");
        more.RemoveAt(0);

        if (KeepAwake.Rules.ScreenMayRest)
        {
            more.Add(Loc.Tr("AwakeScreenTip", "The screen may switch off"));
        }

        return Lines(first, more);
    }

    private static string Lines(string first, IEnumerable<string> more) =>
        string.Join(Environment.NewLine, more.Prepend(first));

    private static IEnumerable<string> Reasons(AwakeReasons because)
    {
        if (because.HasFlag(AwakeReasons.Program))
        {
            yield return Filled(
                Loc.Tr("AwakeWhileProgram", "Awake while {0} is running"),
                Path.GetFileNameWithoutExtension(KeepAwake.Running ?? string.Empty));
        }

        if (because.HasFlag(AwakeReasons.SecondScreen))
        {
            yield return Loc.Tr("AwakeWhileSecond", "Awake while a second screen is connected");
        }

        if (because.HasFlag(AwakeReasons.Mains))
        {
            yield return Loc.Tr("AwakeWhileMains", "Awake while on mains power");
        }
    }

    private static string Filled(string pattern, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, pattern, values);

    public override void Press()
    {
        if (KeepAwake.On)
        {
            KeepAwake.Stop();
        }
        else
        {
            KeepAwake.Start(Span);
        }

        Tick(SensorSnapshot.Empty);
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu()
    {
        (string Name, TimeSpan? Span)[] choices =
        [
            (Loc.Tr("AwakeMenu15", "Keep awake for 15 minutes"), TimeSpan.FromMinutes(15)),
            (Loc.Tr("AwakeMenu30", "Keep awake for 30 minutes"), TimeSpan.FromMinutes(30)),
            (Loc.Tr("AwakeMenu60", "Keep awake for an hour"), TimeSpan.FromHours(1)),
            (Loc.Tr("AwakeMenu120", "Keep awake for two hours"), TimeSpan.FromHours(2)),
            (Loc.Tr("AwakeMenu240", "Keep awake for four hours"), TimeSpan.FromHours(4)),
            (Loc.Tr("AwakeMenu480", "Keep awake for eight hours"), TimeSpan.FromHours(8)),
            (Loc.Tr("AwakeMenuForever", "Keep awake until turned off"), null),
        ];

        foreach ((string name, TimeSpan? span) in choices)
        {
            var item = new MenuFlyoutItem { Text = name };

            item.Click += (_, _) =>
            {
                KeepAwake.Start(span);
                Tick(SensorSnapshot.Empty);
            };

            yield return item;
        }

        var until = new MenuFlyoutSubItem { Text = Loc.Tr("AwakeMenuUntil", "Keep awake until a time") };

        foreach (DateTimeOffset hour in AwakeTimes.RoundHours(DateTimeOffset.Now, TimeZoneInfo.Local, 12))
        {
            var item = new MenuFlyoutItem { Text = hour.ToString("t", CultureInfo.CurrentCulture) };

            item.Click += (_, _) =>
            {
                KeepAwake.StartUntil(hour);
                Tick(SensorSnapshot.Empty);
            };

            until.Items.Add(item);
        }

        yield return until;

        if (KeepAwake.On)
        {
            var off = new MenuFlyoutItem { Text = Loc.Tr("AwakeMenuOff", "Allow sleep") };

            off.Click += (_, _) =>
            {
                KeepAwake.Stop();
                Tick(SensorSnapshot.Empty);
            };

            yield return off;
        }

        yield return new MenuFlyoutSeparator();
    }

    /// <summary>"1 h 12 min", "45 min", "under a minute".</summary>
    private static string Left(TimeSpan span)
    {
        int minutes = (int)Math.Ceiling(Math.Max(0, span.TotalMinutes));

        return minutes < 1 ? Loc.Tr("AwakeLessThanMinute", "less than a minute")
            : minutes < 60 ? Filled(Loc.Tr("AwakeMinutes", "{0} min"), minutes)
            : Filled(Loc.Tr("AwakeHours", "{0} h {1} min"), minutes / 60, minutes % 60);
    }

    /// <summary>What it is doing and why: read out by a screen reader, to whom the dot says nothing.</summary>
    public override string Summarise()
    {
        AwakeState state = KeepAwake.State;

        return !state.On ? Loc.Tr("AwakeSummaryOff", "The computer can sleep")
            : string.Join(
                " · ",
                Reasons(state.Because).Prepend(Loc.Tr("AwakeSummaryOn", "Keeping the computer awake")));
    }

    public override FrameworkElement CreateEditor(Action<JsonElement?> changed)
    {
        // Kept here, not read back from the settings on every change: the
        // page does not rebuild this editor when a switch writes, so the
        // options it was built from are out of date from then on.
        JsonElement? options = Options;

        void Set(string name, JsonNode? value)
        {
            options = WidgetOptions.Merge(options, (name, value));
            changed(options);
        }

        Button Toggle(string name) => Braun.Switch(
            WidgetOptions.Number(options, name) is 1,
            on => Set(name, JsonValue.Create(on ? 1 : 0)));

        var panel = new StackPanel { Spacing = 14 };

        panel.Children.Add(Braun.Field(
            Loc.Tr("AwakePressHeader", "A click keeps the computer awake"),
            Numbers(
                Spans,
                WidgetOptions.Number(options, "press") ?? 0,
                minutes => minutes == 0 ? Loc.Tr("AwakePressForever", "Until turned off")
                    : minutes < 60 ? Filled(Loc.Tr("AwakeMinutes", "{0} min"), minutes)
                    : Filled(Loc.Tr("AwakeHoursOnly", "{0} h"), minutes / 60),
                minutes => Set("press", JsonValue.Create(minutes)))));

        panel.Children.Add(Braun.Field(
            Loc.Tr("AwakeScreenHeader", "Let the screen switch off"),
            Toggle("screenrests"),
            Loc.Tr(
                "AwakeScreenHint",
                "The computer stays awake, and the screen goes dark as set in Windows. Chat apps may then show you as away.")));

        panel.Children.Add(Braun.Field(
            Loc.Tr("AwakeTimeHeader", "Show time left on the bar"),
            Toggle("time"),
            Loc.Tr("AwakeTimeHint", "Hours and minutes beside the cup, or ∞ when no end is set.")));

        BatteryState battery = Power.Read();

        if (battery.Present)
        {
            panel.Children.Add(Braun.Field(
                Loc.Tr("AwakeBatteryHeader", "Turn off at low battery"),
                Numbers(
                    Charges,
                    WidgetOptions.Number(options, "battery") ?? 0,
                    percent => percent == 0 ? Loc.Tr("AwakeBatteryNever", "Don't turn off") : $"{percent} %",
                    percent => Set("battery", JsonValue.Create(percent))),
                Loc.Tr("AwakeBatteryHint", "Only while running on battery. A click still turns it back on.")));
        }

        var conditions = new StackPanel { Spacing = 14, Margin = new Thickness(0, 4, 0, 0) };

        conditions.Children.Add(Braun.Field(
            Loc.Tr("AwakeProgramHeader", "While a program is running"),
            ProgramPicker(
                WidgetOptions.Text(options, "program") ?? string.Empty,
                program => Set("program", program.Length > 0 ? JsonValue.Create(program) : null))));

        conditions.Children.Add(Braun.Field(
            Loc.Tr("AwakeSecondHeader", "While a second screen is connected"), Toggle("second")));

        // On a machine with no battery it would be "always", which is what
        // the cup does anyway. Shown there only to be switched off again.
        if (battery.Present || WidgetOptions.Number(options, "mains") is 1)
        {
            conditions.Children.Add(Braun.Field(
                Loc.Tr("AwakeMainsHeader", "While on mains power"), Toggle("mains")));
        }

        panel.Children.Add(Braun.Field(
            Loc.Tr("AwakeConditionsHeader", "Turn on by itself"),
            conditions,
            Loc.Tr(
                "AwakeConditionsHint",
                "A dot in the cup means a condition is keeping the computer awake; hover to see which. With a condition set, the cup no longer turns on when the program starts.")));

        return panel;
    }

    /// <summary>A list of numbers to choose from, with the one that is set in it even if it was written by hand.</summary>
    private static ComboBox Numbers(int[] offered, int set, Func<int, string> named, Action<int> pick)
    {
        int[] all = offered.Contains(set) ? offered : [.. offered.Append(set).Order()];

        return Braun.Choice([.. all.Select(named)], Array.IndexOf(all, set), i => pick(all[i]));
    }

    /// <summary>
    /// The programs with a window open now to choose from, and a file for the
    /// one that is not running yet.
    /// </summary>
    private StackPanel ProgramPicker(string set, Action<string> pick)
    {
        var picker = new StackPanel { Spacing = 8 };

        void Fill()
        {
            string[] files =
            [
                string.Empty,
                .. Programs.WithWindows().Append(set)
                    .Where(f => f.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.CurrentCultureIgnoreCase)
            ];

            picker.Children.Clear();

            picker.Children.Add(Braun.Choice(
                [.. files.Select(f => f.Length == 0 ? Loc.Tr("AwakeProgramNone", "No program") : f)],
                Array.FindIndex(files, f => string.Equals(f, set, StringComparison.OrdinalIgnoreCase)),
                i =>
                {
                    set = files[i];
                    pick(set);
                }));

            Button file = Braun.Action(Loc.Tr("AwakeProgramPick", "Choose a file…"), () => _ = Browse(), "Folder");
            file.HorizontalAlignment = HorizontalAlignment.Left;
            picker.Children.Add(file);
        }

        async Task Browse()
        {
            try
            {
                var open = new Windows.Storage.Pickers.FileOpenPicker();

                WinRT.Interop.InitializeWithWindow.Initialize(
                    open,
                    Microsoft.UI.Win32Interop.GetWindowFromWindowId(
                        picker.XamlRoot.ContentIslandEnvironment.AppWindowId));

                open.FileTypeFilter.Add(".exe");

                if (await open.PickSingleFileAsync() is not { } chosen)
                {
                    return;
                }

                set = chosen.Name;
                pick(set);
                Fill();
            }
            catch (Exception e)
            {
                Context.Log.LogError(e, "awake.program could not open the file picker");
            }
        }

        Fill();
        return picker;
    }
}
