using System.Globalization;
using Mcd.Core.Processor;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Mcd.Sensors;
using Mcd.Sensors.Contracts;
using Microsoft.Extensions.Logging;

namespace Mcd.App;

/// <summary>
/// Gives the heat guard its thermometer, and tells the person what the
/// processor's control has done without being asked.
/// </summary>
/// <remarks>
/// The readings are looked at where they arrive, on the hub's own thread: a
/// processor at its hottest is when the interface is the last to answer.
/// </remarks>
internal sealed class CpuWatch
{
    private readonly ILogger _log;
    private readonly SettingsService _settings;
    private readonly SensorHub _hub;
    private readonly CpuControl _cpu;
    private readonly HeatGuard _guard = new();

    public CpuWatch(
        ILogger log,
        SettingsService settings,
        SensorHub hub,
        CpuControl cpu,
        Microsoft.UI.Dispatching.DispatcherQueue ui)
    {
        _log = log;
        _settings = settings;
        _hub = hub;
        _cpu = cpu;

        Notices.On("cpu-take", () => _cpu.Hold(0, 0));
        Notices.On("cpu-put", () =>
        {
            (int p, int e) = Offer(_cpu.Look().BaseClock);
            _cpu.Hold(p, e);
        });
        Notices.On("cpu-unguard", () =>
        {
            SettingsModel current = _settings.Current;
            _settings.Commit(
                current with { Processor = current.Processor with { HeatGuard = false } },
                WriteReason.UserAction,
                Loc.Tr("UndoCpuGuard", "changing the overheating protection"));
        });

        cpu.Noticed += notice => ui.TryEnqueue(() => Tell(notice));

        // Not in a recording: its temperatures are made up, the power plan is not.
        if (!Mcd.Interop.Demo.On)
        {
            hub.Updated += (_, snapshot) => Look(snapshot);

            // Behind the lock screen as well, while it is plugged in: a
            // computer left to its work is one that nobody is looking at.
            hub.Needed = () => _cpu.Guarding && Power.Read().Plugged;
        }
    }

    /// <summary>The ceilings offered on this computer; no second one with one kind of core.</summary>
    public static (int P, int E) Offer(uint baseClock)
    {
        (int p, int e) = Profiles.Offer(baseClock);
        return (p, Cores.Here.Hybrid ? e : 0);
    }

    /// <summary>"P 3800 / E 3600 MHz", or "3800 MHz" with one kind of core.</summary>
    public static string Limits(int p, int e) => string.Format(
        CultureInfo.CurrentCulture,
        Loc.Tr("CpuMhz", "{0} MHz"),
        !Cores.Here.Hybrid ? p
            : e <= 0 ? $"P {p}"
            : p <= 0 ? $"E {e}"
            : $"P {p} / E {e}");

    private void Look(SensorSnapshot snapshot)
    {
        if (!_cpu.Guarding)
        {
            _guard.Forget();
        }
        else if (ProcessorHeat.Of(_hub.Catalog, snapshot) is { } degrees
            && _guard.TooLong(degrees, TimeSpan.FromMilliseconds(Environment.TickCount64)))
        {
            _log.LogWarning(
                "cpu.heat {Degrees:0} degrees, above {Limit:0} for more than {Seconds:0} s",
                degrees, HeatGuard.Limit, HeatGuard.Patience.TotalSeconds);

            _cpu.Cool();
        }
    }

    private void Tell(CpuNotice notice)
    {
        PlanNow now = _cpu.Look();

        static string Fill(string text, params object[] with) => string.Format(CultureInfo.CurrentCulture, text, with);

        switch (notice)
        {
            case CpuNotice.CeilingKept:
                Notices.Show(
                    "cpu-kept",
                    Loc.Tr("CpuKeptTitle", "The frequency limit stays on"),
                    Fill(
                        Loc.Tr("CpuKeptText", "{0}. Without it the processor can overheat, so it is kept in every profile."),
                        Limits(now.HoldP, now.HoldE)),
                    (Loc.Tr("CpuLimitTake", "Remove the limit"), "cpu-take"));
                break;

            case CpuNotice.NoCeiling:
                (int p, int e) = Offer(now.BaseClock);
                Notices.Show(
                    "cpu-open",
                    Loc.Tr("CpuOpenTitle", "Turbo without a frequency limit"),
                    Loc.Tr("CpuOpenText", "The power plan has no limit. If the processor overheats, the app can keep one."),
                    (Fill(Loc.Tr("CpuOffer", "Set {0}"), Limits(p, e)), "cpu-put"));
                break;

            case CpuNotice.Cooled:
                Notices.Show(
                    "cpu-cooled",
                    Loc.Tr("CpuCooledTitle", "The processor overheated: Quiet is on"),
                    Fill(
                        Loc.Tr("CpuCooledText", "It was above {0} °C for more than {1} seconds. Another profile can be chosen on the Processor page."),
                        HeatGuard.Limit,
                        HeatGuard.Patience.TotalSeconds),
                    (Loc.Tr("CpuGuardStop", "Turn the protection off"), "cpu-unguard"));
                break;
        }
    }
}
