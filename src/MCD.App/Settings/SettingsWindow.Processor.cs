using System.Collections.Immutable;
using System.Globalization;
using Mcd.Core.Processor;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Mcd.Sensors;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mcd.App.Settings;

/// <summary>
/// The Processor page: the three profiles, what the plan in force says, what
/// the two editable profiles change, and the programs with a kind of core or a
/// profile of their own.
/// </summary>
public sealed partial class SettingsWindow
{
    /// <summary>
    /// What the page was built from - all but the figures of the plan, which
    /// are kept up to date in place.
    /// </summary>
    private sealed record ProcessorPage(
        ProcessorSettings Chosen,
        string? Because,
        bool Refusing,
        ImmutableHashSet<string> Refused,
        bool Open,
        bool Held,
        bool Blind);

    private ProcessorPage? _processorPage;

    private TextBlock? _planName;
    private TextBlock? _planTurbo;
    private TextBlock? _planP;
    private TextBlock? _planE;

    private ProcessorPage PageOf(CpuControl cpu, PlanNow now) => new(
        _settings.Current.Processor,
        cpu.Because,
        cpu.Refusing,
        cpu.Refused,
        now.Open,
        now.Held,
        !_sensors.Catalog.Any(ProcessorHeat.Measures));

    /// <summary>
    /// Brings the open page up to date with the plan and the controller.
    /// </summary>
    /// <remarks>
    /// Built again only when there is something else to show, not for every
    /// new figure: a field that is being typed in would go, and so would a
    /// button between being pressed and being let go.
    /// </remarks>
    private void RefreshProcessor()
    {
        if (ProcessorSection.Visibility != Visibility.Visible || CpuControl.Current is not { } cpu)
        {
            return;
        }

        PlanNow now = cpu.Look();

        if (PageOf(cpu, now) == _processorPage)
        {
            ShowPlan(now);
        }
        else
        {
            ShowProcessor();
        }
    }

    private static (string Id, string Name)[] ProfileNames() =>
    [
        (CpuProfile.Quiet, Loc.Tr("CpuProfileQuiet", "Quiet")),
        (CpuProfile.Normal, Loc.Tr("CpuProfileNormal", "Normal")),
        (CpuProfile.Max, Loc.Tr("CpuProfileMax", "Maximum")),
    ];

    private void ShowProcessor()
    {
        if (CpuControl.Current is not { } cpu)
        {
            return;
        }

        // Windows is asked before the page is touched: a question to it may
        // let waiting events run, and one of them may be this page's own.
        PlanNow now = cpu.Look();
        bool battery = Power.Read().Present;

        Braun.Theme = Root.ActualTheme;
        ProcessorBody.Children.Clear();
        _processorPage = PageOf(cpu, now);

        ProcessorSettings chosen = _settings.Current.Processor;
        bool hybrid = Cores.Here.Hybrid;
        (string Id, string Name)[] profiles = ProfileNames();

        // What these settings reach, said before any of them: they outlive
        // the app, and a wrong one is felt as heat, noise or a slow machine.
        ProcessorBody.Children.Add(new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = false,
            Title = Loc.Tr("CpuWarningTitle", "These settings change the Windows power plan"),
            Message = Loc.Tr(
                "CpuWarning",
                "They stay in force when the app is closed. Lifting a frequency limit lets the processor run as hot as it can: louder fans, slowing down from the heat, stutters. Turning the turbo off, or keeping a program to the E-cores, makes it slower. If something feels wrong, restore the defaults below. Before uninstalling the app, choose Normal and remove the limit for every profile."),
        });

        ProcessorBody.Children.Add(Braun.Heading("Cpu", Loc.Tr("CpuProfilesGroup", "Profile")));

        // What is in force says why, when it is not simply what was chosen.
        string note = chosen.Guarded
            ? Loc.Tr("CpuProfileCooled", "The processor overheated, so Quiet is in force until you choose a profile.")
            : cpu.Because is { } program
            ? string.Format(
                CultureInfo.CurrentCulture,
                Loc.Tr("CpuProfileBecause", "While {0} runs, its own profile is in force."),
                program)
            : cpu.Refusing
                ? Loc.Tr("CpuProfileRefused", "Windows did not accept every setting of this profile.")
                : Loc.Tr("CpuProfileNowHint", "Normal leaves the power plan as Windows has it. A profile stays in force when the app is closed.");

        // Following the power source is offered only where there is one.
        string[] follow = [Loc.Tr("CpuFollowNone", "Leave as it is"), .. profiles.Select(p => p.Name)];

        ProcessorBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("CpuProfileNow", "Processor profile"),
                note,
                Braun.Segs(
                    [.. profiles.Select(p => p.Name)],
                    Array.FindIndex(profiles, p => p.Id == chosen.Profile),
                    i => ChangeCpu(
                        c => c with { Profile = profiles[i].Id, Guarded = false },
                        Loc.Tr("UndoCpuProfile", "switching the processor profile")))),
            battery
                ? Braun.Row(
                    Loc.Tr("CpuOnBattery", "On battery"),
                    Loc.Tr("CpuOnBatteryHint", "Switches to this profile when the charger is unplugged."),
                    Braun.Choice(
                        follow,
                        Array.FindIndex(profiles, p => p.Id == chosen.OnBattery) + 1,
                        i => ChangeCpu(
                            c => c with { OnBattery = i == 0 ? string.Empty : profiles[i - 1].Id },
                            Loc.Tr("UndoCpuFollow", "changing when the profile switches"))))
                : null,
            battery
                ? Braun.Row(
                    Loc.Tr("CpuOnMains", "Plugged in"),
                    Loc.Tr("CpuOnMainsHint", "Switches to this profile when the charger is plugged in."),
                    Braun.Choice(
                        follow,
                        Array.FindIndex(profiles, p => p.Id == chosen.OnMains) + 1,
                        i => ChangeCpu(
                            c => c with { OnMains = i == 0 ? string.Empty : profiles[i - 1].Id },
                            Loc.Tr("UndoCpuFollow", "changing when the profile switches"))))
                : null,
            Braun.Row(
                Loc.Tr("CpuGuardRow", "Overheating protection"),
                string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr(
                        "CpuGuardHint",
                        "Above {0} °C for more than {1} seconds, the app switches to Quiet and shows a notification. It does not switch back by itself. Works while the app is open, except in Normal with no limit and no rules."),
                    HeatGuard.Limit,
                    HeatGuard.Patience.TotalSeconds)
                    + (_processorPage.Blind
                        ? "\n" + Loc.Tr("CpuGuardBlind", "No processor temperature is being read, so it cannot work now: see the Sensors page.")
                        : string.Empty),
                Braun.Switch(chosen.HeatGuard, on => ChangeCpu(
                    c => c with { HeatGuard = on },
                    Loc.Tr("UndoCpuGuard", "changing the overheating protection"),
                    rebuild: false))),
            Braun.Row(
                Loc.Tr("CpuResetRow", "Default processor settings"),
                Loc.Tr(
                    "CpuResetHint",
                    "Normal, the power plan as it was, the profiles as shipped and no program rules. Press Ctrl+Z to undo.")
                    + (now.Held ? " " + Loc.Tr("CpuResetKeeps", "The limit for every profile stays.") : string.Empty),
                Braun.Action(
                    Loc.Tr("CpuResetButton", "Restore defaults"),
                    () => ChangeCpu(_ => new ProcessorSettings(), Loc.Tr("UndoCpuReset", "restoring the processor defaults")),
                    "Undo"))));

        _planName = Braun.Reading(string.Empty);
        _planTurbo = Braun.Reading(string.Empty);
        _planP = Braun.Reading(string.Empty);
        _planE = Braun.Reading(string.Empty);
        ShowPlan(now);

        ProcessorBody.Children.Add(Braun.Heading("Pulse", Loc.Tr("CpuNowGroup", "In force now")));
        ProcessorBody.Children.Add(Braun.Group(
            Braun.Row(Loc.Tr("CpuPlan", "Power plan"), null, _planName),
            Braun.Row(Loc.Tr("CpuBoost", "Turbo boost"), null, _planTurbo),
            Braun.Row(NameOfCeiling(hybrid), null, _planP),
            hybrid ? Braun.Row(Loc.Tr("CpuMaxE", "E-cores up to"), null, _planE) : null,
            now.Open || now.Held ? KeptCeiling(cpu, now, hybrid) : null));

        ProfileEditor(
            Loc.Tr("CpuProfileQuiet", "Quiet"),
            Loc.Tr("CpuQuietHint", "Cooler and quieter, slower at its peak."),
            chosen.Quiet,
            now,
            hybrid,
            (change, rebuild) => ChangeCpu(
                c => c with { Quiet = change(c.Quiet) },
                Loc.Tr("UndoCpuEdit", "changing a processor profile"),
                rebuild));

        ProfileEditor(
            Loc.Tr("CpuProfileMax", "Maximum"),
            Loc.Tr("CpuMaxSoftHint", "As shipped, only Windows' best performance mode: the turbo and the frequency limits stay as the power plan has them."),
            chosen.Max,
            now,
            hybrid,
            (change, rebuild) => ChangeCpu(
                c => c with { Max = change(c.Max) },
                Loc.Tr("UndoCpuEdit", "changing a processor profile"),
                rebuild),
            // Named for speed, and slower than anything with the turbo off.
            chosen.Max.Boost == 0 && now.BaseClock > 0
                ? Caution(string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("CpuMaxSlow", "With the turbo off, Maximum runs no faster than {0}."),
                    Mhz(now.BaseClock)))
                : null);

        ShowPrograms(chosen, cpu, hybrid, profiles);
    }

    private static string Mhz(uint value) =>
        string.Format(CultureInfo.CurrentCulture, Loc.Tr("CpuMhz", "{0} MHz"), value);

    /// <summary>The performance cores' ceiling, or the only one there is.</summary>
    private static string NameOfCeiling(bool hybrid) =>
        hybrid ? Loc.Tr("CpuMaxP", "P-cores up to") : Loc.Tr("CpuMaxAll", "Cores up to");

    /// <summary>The figures of the plan in force, whoever has set them.</summary>
    private void ShowPlan(PlanNow now)
    {
        const string Unknown = "—";

        static string Ceiling(uint? value) => value switch
        {
            null => Unknown,
            0 => Loc.Tr("CpuNoLimit", "No limit"),
            { } mhz => Mhz(mhz),
        };

        _planName!.Text = (now.Plan.Length > 0 ? now.Plan : Unknown) + " · "
            + (now.Mains ? Loc.Tr("CpuOnMains", "Plugged in") : Loc.Tr("CpuOnBattery", "On battery"));

        _planTurbo!.Text = now.Boost switch
        {
            null => Unknown,
            > 0 => Loc.Tr("CpuBoostOn", "On"),
            _ when now.BaseClock == 0 => Loc.Tr("CpuBoostOff", "Off"),
            _ => string.Format(
                CultureInfo.CurrentCulture, Loc.Tr("CpuTurboOffNow", "Off, no faster than {0}"), Mhz(now.BaseClock)),
        };

        _planP!.Text = Ceiling(now.P);
        _planE!.Text = Ceiling(now.E);
    }

    /// <summary>
    /// The ceiling the app keeps wherever there is no other: put there, changed
    /// and taken away here and nowhere else.
    /// </summary>
    private static Grid KeptCeiling(CpuControl cpu, PlanNow now, bool hybrid)
    {
        (int p, int e) = CpuWatch.Offer(now.BaseClock);

        NumberBox? fieldP = null;
        NumberBox? fieldE = null;

        // A field left empty decides nothing about those cores.
        static int In(NumberBox field, int kept) => double.IsNaN(field.Value) ? kept : (int)field.Value;

        void Put() => cpu.Hold(In(fieldP!, now.HoldP), hybrid ? In(fieldE!, now.HoldE) : 0);

        // Once it is kept, a new figure is taken as it is typed in.
        void Typed(int _)
        {
            if (now.Held)
            {
                Put();
            }
        }

        fieldP = Frequency(now.Held ? now.HoldP : p, Typed);
        fieldP.Header = hybrid ? Loc.Tr("CpuFieldP", "P-cores, MHz") : Loc.Tr("CpuFieldAll", "Cores, MHz");
        fieldE = Frequency(now.Held ? now.HoldE : e, Typed);
        fieldE.Header = Loc.Tr("CpuFieldE", "E-cores, MHz");

        Button key = now.Held
            ? Braun.Action(Loc.Tr("CpuLimitTake", "Remove the limit"), () => cpu.Hold(0, 0), "Delete")
            : Braun.Action(Loc.Tr("CpuLimitPut", "Set the limit"), Put, "Plus");
        key.VerticalAlignment = VerticalAlignment.Bottom;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(fieldP);

        if (hybrid)
        {
            row.Children.Add(fieldE);
        }

        row.Children.Add(key);

        return Braun.Row(
            Loc.Tr("CpuLimitRow", "Limit for every profile"),
            now.Held
                ? Loc.Tr("CpuLimitOnHint", "Kept in every profile and power plan that has no limit of its own, and after the app is closed. Without it the processor can overheat.")
                : Loc.Tr("CpuLimitOffHint", "Windows sets no frequency limit by default. If this computer overheats, the app can keep one in every profile and power plan that has none of its own."),
            row,
            stack: true);
    }

    /// <summary>
    /// A field for a frequency in MHz, empty when there is none. What is typed
    /// is taken on Enter and on leaving the field.
    /// </summary>
    private static NumberBox Frequency(int value, Action<int> set)
    {
        var field = new NumberBox
        {
            Width = 130,
            Minimum = 1000,
            Maximum = 10000,
            SmallChange = 100,
            LargeChange = 500,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            PlaceholderText = Loc.Tr("CpuNoLimit", "No limit"),
            Value = value > 0 ? value : double.NaN,
        };

        field.ValueChanged += (_, e) =>
        {
            // Emptied is not yet a wish to go without: the last figure stands.
            if (double.IsNaN(e.NewValue))
            {
                field.Value = e.OldValue;
            }
            else
            {
                set((int)e.NewValue);
            }
        };

        return field;
    }

    /// <summary>A warning among the rows of a group, with the way out of it.</summary>
    private static InfoBar Caution(string text, string? label = null, Action? act = null)
    {
        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = false,
            Message = text,
        };

        if (label is not null)
        {
            var key = new Button { Content = label };
            key.Click += (_, _) => act!();
            bar.ActionButton = key;
        }

        return bar;
    }

    /// <summary>What one profile changes, each line with "as Windows has it" first.</summary>
    /// <param name="set">
    /// Changes the profile as it is by then, not as it was when the page was
    /// built; the second argument is whether to build the page again.
    /// </param>
    private void ProfileEditor(
        string name,
        string hint,
        CpuProfile values,
        PlanNow now,
        bool hybrid,
        Action<Func<CpuProfile, CpuProfile>, bool> set,
        InfoBar? caution = null)
    {
        (int p, int e) = CpuWatch.Offer(now.BaseClock);
        bool open = values.Boost != 0 && (values.MaxP == 0 || (hybrid && values.MaxE == 0));

        ProcessorBody.Children.Add(Braun.Heading("Sliders", name));

        string asIs = Loc.Tr("CpuAsWindows", "As Windows has it");

        string[] modes = [CpuProfile.Efficiency, CpuProfile.Balanced, CpuProfile.Performance];
        string[] modeNames =
        [
            asIs,
            Loc.Tr("CpuModeEfficiency", "Best power efficiency"),
            Loc.Tr("CpuModeBalanced", "Balanced"),
            Loc.Tr("CpuModePerformance", "Best performance"),
        ];

        // On is the turbo as Windows ordinarily runs it (1), not the keenest
        // setting (2).
        int[] boosts = [0, 1];
        string[] boostNames = [asIs, Loc.Tr("CpuBoostOff", "Off"), Loc.Tr("CpuBoostOn", "On")];

        ProcessorBody.Children.Add(Braun.Group(
            Braun.Row(name, hint, null),
            Braun.Row(
                Loc.Tr("CpuMode", "Windows power mode"),
                null,
                Braun.Choice(
                    modeNames,
                    Array.IndexOf(modes, values.Mode) + 1,
                    i => set(v => v with { Mode = i == 0 ? string.Empty : modes[i - 1] }, true))),
            Braun.Row(
                Loc.Tr("CpuBoost", "Turbo boost"),
                Loc.Tr("CpuBoostHint", "Off keeps the processor at its base speed: the coolest and the slowest."),
                Braun.Choice(
                    boostNames,
                    values.Boost switch { 0 => 1, > 0 => 2, _ => 0 },
                    i => set(v => v with { Boost = i == 0 ? -1 : boosts[i - 1] }, true))),
            caution,
            Ceiling(
                NameOfCeiling(hybrid),
                Loc.Tr("CpuCeilingHint", "Without a limit the processor runs hotter and louder under load, and the heat may slow it down."),
                values.MaxP,
                now.P is > 0 and { } ofP ? (int)ofP : p,
                (value, rebuild) => set(v => v with { MaxP = value }, rebuild)),
            hybrid
                ? Ceiling(
                    Loc.Tr("CpuMaxE", "E-cores up to"),
                    null,
                    values.MaxE,
                    now.E is > 0 and { } ofE ? (int)ofE : e,
                    (value, rebuild) => set(v => v with { MaxE = value }, rebuild))
                : null,
            open
                ? Caution(
                    Loc.Tr("CpuOpenCaution", "With the turbo on and no frequency limit, the processor can overheat under load: loud fans, and slowing down from the heat."),
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Loc.Tr("CpuOffer", "Set {0}"),
                        CpuWatch.Limits(values.MaxP == 0 ? p : 0, values.MaxE == 0 ? e : 0)),
                    () => set(
                        v => v with { MaxP = v.MaxP == 0 ? p : v.MaxP, MaxE = v.MaxE == 0 && hybrid ? e : v.MaxE },
                        true))
                : null));
    }

    /// <summary>
    /// A frequency ceiling of a profile: as Windows has it, one of its own, or
    /// none.
    /// </summary>
    /// <param name="first">What its own one starts from.</param>
    private static Grid Ceiling(string name, string? hint, int value, int first, Action<int, bool> set)
    {
        var control = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        control.Children.Add(Braun.Choice(
            [
                Loc.Tr("CpuAsWindows", "As Windows has it"),
                Loc.Tr("CpuOwnLimit", "Own limit, MHz"),
                Loc.Tr("CpuNoLimit", "No limit"),
            ],
            value switch { < 0 => 0, > 0 => 1, _ => 2 },
            i => set(i switch { 0 => -1, 1 => first, _ => 0 }, true)));

        if (value > 0)
        {
            NumberBox field = Frequency(value, v => set(v, false));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(field, name);
            control.Children.Add(field);
        }

        return Braun.Row(name, hint, control);
    }

    private void ShowPrograms(ProcessorSettings chosen, CpuControl cpu, bool hybrid, (string Id, string Name)[] profiles)
    {
        ProcessorBody.Children.Add(Braun.Heading("Rocket", Loc.Tr("CpuProgramsGroup", "Programs")));

        var rows = new List<FrameworkElement?>
        {
            Braun.Row(
                Loc.Tr("CpuProgramAdd", "Add a program"),
                hybrid
                    ? Loc.Tr("CpuProgramAddHint", "Keep a program to the P- or E-cores, or switch the profile while it runs.")
                    : Loc.Tr("CpuProgramAddHintOneKind", "Switch the profile while a program runs."),
                Braun.Action(Loc.Tr("CpuProgramAddButton", "Choose a program…"), () => _ = PickProgram(), "Plus")),
        };

        string[] kinds = ["", "p", "e"];
        string[] kindNames =
        [
            Loc.Tr("CpuCoresAny", "Any cores"),
            Loc.Tr("CpuCoresP", "P-cores only"),
            Loc.Tr("CpuCoresE", "E-cores only"),
        ];

        string[] profileNames = [Loc.Tr("CpuProgramNoProfile", "Profile unchanged"), .. profiles.Select(p => p.Name)];

        // Each list as wide as its longest choice, so the rows line up
        // whichever choice each one shows.
        double kindWidth = ChoiceWidth(kindNames);
        double profileWidth = ChoiceWidth(profileNames);

        foreach (ProgramRule rule in chosen.Programs)
        {
            ProgramRule current = rule;

            var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

            if (hybrid)
            {
                ComboBox cores = Braun.Choice(
                    kindNames,
                    Array.IndexOf(kinds, current.Cores),
                    i => ChangeRule(current, current with { Cores = kinds[i] }));
                cores.MinWidth = 0;
                cores.Width = kindWidth;
                keys.Children.Add(cores);
            }

            ComboBox profile = Braun.Choice(
                profileNames,
                Array.FindIndex(profiles, p => p.Id == current.Profile) + 1,
                i => ChangeRule(current, current with { Profile = i == 0 ? string.Empty : profiles[i - 1].Id }));
            profile.MinWidth = 0;
            profile.Width = profileWidth;
            keys.Children.Add(profile);

            keys.Children.Add(Braun.Action(
                Loc.Tr("CpuProgramRemove", "Remove"),
                () => ChangeCpu(
                    c => c with { Programs = c.Programs.Remove(current) },
                    string.Format(CultureInfo.CurrentCulture, Loc.Tr("UndoCpuProgramRemoved", "removing {0}"), current.Program)),
                "Delete"));

            string? refused = cpu.Refused.Contains(current.Program)
                ? Loc.Tr("CpuProgramRefused", "Windows did not allow changing its cores: it may run as administrator or be protected by anti-cheat.")
                : null;

            rows.Add(Braun.Row(current.Program, refused, keys, stack: true));
        }

        ProcessorBody.Children.Add(Braun.Group([.. rows]));
    }

    /// <summary>The width of a list that holds the longest of its choices whole.</summary>
    private static double ChoiceWidth(IEnumerable<string> labels)
    {
        // A new ruler each time, as Braun's own: an element kept in a static
        // field outlives the window it was made under.
        var ruler = new TextBlock { FontSize = 14 };
        double widest = 0;

        foreach (string label in labels)
        {
            ruler.Text = label;
            ruler.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, ruler.DesiredSize.Width);
        }

        // The list's padding either side, its chevron and its border:
        // 62 measured on a rendered row, rounded up.
        return Math.Ceiling(widest) + 64;
    }

    /// <summary>Asks for a program file and adds a rule for it.</summary>
    private async Task PickProgram()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();

            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            picker.FileTypeFilter.Add(".exe");

            if (await picker.PickSingleFileAsync() is not { } file)
            {
                return;
            }

            string program = file.Name;

            if (_settings.Current.Processor.Programs.Any(r => string.Equals(r.Program, program, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            // The commonest wish first: a game kept off the slow cores.
            ChangeCpu(
                c => c with
                {
                    Programs = c.Programs.Add(new ProgramRule { Program = program, Cores = Cores.Here.Hybrid ? "p" : string.Empty }),
                },
                string.Format(CultureInfo.CurrentCulture, Loc.Tr("UndoCpuProgramAdded", "adding {0}"), program));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "settings.processor could not open the file picker");
        }
    }

    private void ChangeRule(ProgramRule was, ProgramRule now) =>
        ChangeCpu(
            c => c with { Programs = c.Programs.Replace(was, now) },
            string.Format(CultureInfo.CurrentCulture, Loc.Tr("UndoCpuProgramChanged", "changing {0}"), now.Program));

    /// <param name="rebuild">
    /// False for a control that already shows the change and is still in use.
    /// </param>
    private void ChangeCpu(Func<ProcessorSettings, ProcessorSettings> change, string what, bool rebuild = true)
    {
        SettingsModel current = _settings.Current;
        ProcessorSettings next = change(current.Processor);

        if (next != current.Processor)
        {
            Write(current with { Processor = next }, WriteReason.UserAction, what);
            _log.LogInformation("settings.processor {What}", what);
        }

        if (rebuild)
        {
            ShowProcessor();
        }
        else
        {
            _processorPage = _processorPage! with { Chosen = next };
        }
    }
}
