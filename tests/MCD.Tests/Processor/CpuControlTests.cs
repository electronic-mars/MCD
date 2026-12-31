using System.Diagnostics;
using Mcd.Core.Processor;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Mcd.Tests.Processor;

/// <summary>
/// The controller over a plan in memory: what it does when the plan, the
/// power source, a program or the heat changes something behind its back.
/// </summary>
public sealed class CpuControlTests : IDisposable
{
    private static readonly Guid Balanced = FakePlan.Balanced;
    private static readonly Guid HighPerformance = FakePlan.HighPerformance;

    private static readonly CpuProfile Capped = new() { Mode = CpuProfile.Performance, MaxP = 4500, MaxE = 4500 };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mcd-cpu-" + Guid.NewGuid().ToString("N"));
    private readonly FakePlan _plan = new();
    private readonly SettingsService _settings;
    private readonly Lines _log = new();
    private readonly List<CpuNotice> _notices = [];
    private CpuControl _control;

    public CpuControlTests()
    {
        _settings = new SettingsService(NullLogger<SettingsService>.Instance, _dir);
        _control = Start();
    }

    public void Dispose()
    {
        _control.Dispose();
        _settings.Dispose();

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void APlanSwitchedOnByAnotherProgramGetsTheProfileAtOnce()
    {
        Choose(CpuProfile.Quiet);

        _plan.Switch(HighPerformance);
        _control.Pump();

        _plan.Of(HighPerformance).Boost.ShouldBe(0u);
        _plan.Of(Balanced).Boost.ShouldBe(0u);

        Choose(CpuProfile.Normal);

        _plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        _plan.Of(Balanced).ShouldBe((4u, 3800u, 3600u));
    }

    [Fact]
    public void ASwitchOfPlansWakesItByItself()
    {
        _control.Dispose();
        Change(p => p with { Profile = CpuProfile.Quiet });

        // Applied is the last thing it does to a plan: nothing else of it may
        // be read here before that, from another thread.
        using var control = new CpuControl(_log, _settings, _plan, hybrid: true);
        control.Start();
        SpinWait.SpinUntil(() => Volatile.Read(ref _plan.Applied) == 1, TimeSpan.FromSeconds(20)).ShouldBeTrue();

        // Nothing here makes it look every two seconds.
        _plan.Switch(HighPerformance);
        SpinWait.SpinUntil(() => Volatile.Read(ref _plan.Applied) == 2, TimeSpan.FromSeconds(20)).ShouldBeTrue();

        _plan.Of(HighPerformance).Boost.ShouldBe(0u);
    }

    [Fact]
    public async Task ARoundTakesNothingBackThatTheWindowWroteMeanwhile()
    {
        using var enough = new CancellationTokenSource();

        // Another plan every time, so that each round writes its record.
        Task rounds = Task.Run(() =>
        {
            for (int i = 0; !enough.IsCancellationRequested; i++)
            {
                _plan.Scheme = i % 2 == 0 ? HighPerformance : Balanced;
                _control.Pump();
            }
        });

        try
        {
            // Often enough, and never in step, to meet a round at its write.
            for (int i = 1; i <= 5000; i++)
            {
                SettingsModel now = _settings.Current;
                _settings.Commit(now with { App = now.App with { Language = $"{i}" } }, WriteReason.UserAction);
                Thread.SpinWait(i % 1000);

                _settings.Current.App.Language.ShouldBe($"{i}");
            }
        }
        finally
        {
            await enough.CancelAsync();
            await rounds;
        }

        _settings.Current.App.Language.ShouldBe("5000");
    }

    [Fact]
    public void WhatTheFirstRoundHasToSayIsHeard()
    {
        // Quiet when the program was last here, Normal by the time it starts:
        // the first thing it does is to switch the turbo back on.
        _plan.Scheme = HighPerformance;
        Choose(CpuProfile.Quiet);
        _control.Dispose();
        Change(p => p with { Profile = CpuProfile.Normal });

        using var control = new CpuControl(_log, _settings, _plan, hybrid: true);
        Thread.Sleep(200);

        using var heard = new ManualResetEventSlim();
        control.Noticed += _ => heard.Set();
        control.Start();

        heard.Wait(TimeSpan.FromSeconds(20)).ShouldBeTrue();
    }

    [Fact]
    public void ThePlanInForcePutInForceAgainIsLeftAlone()
    {
        Choose(CpuProfile.Quiet);
        _plan.Written.Clear();

        // A batch file: its own values, and the same plan applied again.
        _plan.Set(Balanced, boost: 2, maxP: 4200, maxE: 3600);
        _plan.Switch(Balanced);
        _control.Pump();

        _plan.Written.ShouldBeEmpty();
        _plan.Of(Balanced).ShouldBe((2u, 4200u, 3600u));
    }

    [Fact]
    public void ACeilingChangedInItsProfileIsStillKnownAsThisProgramsOwn()
    {
        _plan.Scheme = HighPerformance;
        Change(p => p with { Profile = CpuProfile.Max, Max = Capped });
        Change(p => p with { Max = Capped with { MaxP = 4000, MaxE = 4000 } });
        Choose(CpuProfile.Normal);

        _plan.Of(HighPerformance).ShouldBe((2u, 4000u, 4000u));
        _notices.ShouldBe([CpuNotice.CeilingKept]);

        _control.Hold(0, 0);
        _control.Pump();

        _plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        _settings.Current.PlanBefore.Values.Keys.ShouldNotContain(k => k != "mode");
    }

    [Fact]
    public void TheCeilingKeptOutlivesTheProgramAndGoesIntoTheNextPlan()
    {
        _plan.Scheme = HighPerformance;
        Change(p => p with { Profile = CpuProfile.Max, Max = Capped });
        Choose(CpuProfile.Normal);

        // Another program puts the plan back to how Windows ships it, and
        // this one starts again.
        _control.Dispose();
        _plan.Set(HighPerformance, boost: 2, maxP: 0, maxE: 0);
        _control = Start();

        _plan.Of(HighPerformance).ShouldBe((2u, 4500u, 4500u));
    }

    [Fact]
    public void ACeilingLetGoStaysGoneWithNothingElseRecorded()
    {
        _plan.Scheme = HighPerformance;
        _control.Hold(3800, 3600);
        _control.Pump();
        _plan.Of(HighPerformance).ShouldBe((2u, 3800u, 3600u));

        _control.Hold(0, 0);
        _control.Pump();
        _control.Dispose();
        _control = Start();

        _plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        _settings.Current.PlanBefore.HoldP.ShouldBe(0);

        // Nobody is told what they have just decided themselves.
        _notices.ShouldBeEmpty();
    }

    [Fact]
    public void ACeilingAskedForTakesThePlaceOfTheProfilesNoLimit()
    {
        _plan.Scheme = HighPerformance;
        Change(p => p with { Profile = CpuProfile.Max, Max = new CpuProfile { MaxP = 0, MaxE = 0 } });

        _control.Hold(3800, 3600);
        _control.Pump();

        _plan.Of(HighPerformance).ShouldBe((2u, 3800u, 3600u));

        // And only there: a limit the profile has of its own stays.
        Change(p => p with { Max = new CpuProfile { MaxP = 4600, MaxE = 0 } });
        _control.Hold(3800, 3600);
        _control.Pump();

        _plan.Of(HighPerformance).ShouldBe((2u, 4600u, 3600u));
    }

    [Fact]
    public void LettingTheCeilingGoLeavesTheProfileAsItIs()
    {
        var open = new CpuProfile { MaxP = 0, MaxE = 0 };
        Change(p => p with { Profile = CpuProfile.Max, Max = open });

        _control.Hold(0, 0);
        _control.Pump();

        _settings.Current.Processor.Max.ShouldBe(open);
    }

    [Fact]
    public void ACeilingKeptOnAnotherComputerIsNotTakenForOneHere()
    {
        _settings.Commit(
            now => now with { PlanBefore = new PlanBackup { Machine = "another", HoldP = 3800, HoldE = 3600 } },
            WriteReason.UserAction,
            "a settings file brought over");

        _control.Look().Held.ShouldBeFalse();
    }

    [Fact]
    public void WhatIsShownIsWhatThePlanInForceSaysOnTheSideInUse()
    {
        _plan.Values[(Balanced, PowerPlan.Boost, false)] = 0;
        _plan.Values[(Balanced, PowerPlan.MaxFrequencyFast, false)] = 2000;
        _plan.Values[(Balanced, PowerPlan.MaxFrequency, false)] = 0;

        _control.Look().ShouldBe(new PlanNow("Balanced", true, 4, 3800, 3600, 2200, -1, -1));
        _control.Look().Open.ShouldBeFalse();

        _plan.Plugged = false;
        _control.Look().ShouldBe(new PlanNow("Balanced", false, 0, 2000, 0, 2200, -1, -1));
        _control.Look().Open.ShouldBeTrue();

        // Another program's doing, seen without anything having happened here.
        _plan.Scheme = HighPerformance;
        _control.Look().Plan.ShouldBe("High performance");

        _control.Hold(3800, 3600);
        _control.Pump();
        _control.Look().ShouldBe(new PlanNow("High performance", false, 2, 3800, 3600, 2200, 3800, 3600));
        _control.Look().Held.ShouldBeTrue();
    }

    [Fact]
    public void WithOneKindOfCoreTheOnlyCeilingShownIsThePlansOrdinaryOne()
    {
        _control.Dispose();
        _plan.Set(Balanced, maxP: 0, maxE: 3000);
        _control = new CpuControl(_log, _settings, _plan, hybrid: false, pumpItself: false);

        _control.Look().ShouldBe(new PlanNow("Balanced", true, 4, 3000, null, 2200, -1, -1));
        _control.Look().Open.ShouldBeFalse();
    }

    [Fact]
    public void TheTurboWithoutACeilingIsMentionedOnceOnAComputer()
    {
        _plan.Scheme = HighPerformance;

        Choose(CpuProfile.Quiet);
        _notices.ShouldBeEmpty();

        Choose(CpuProfile.Normal);
        _notices.ShouldBe([CpuNotice.NoCeiling]);

        Choose(CpuProfile.Quiet);
        Choose(CpuProfile.Normal);
        _control.Dispose();
        _control = Start();
        Choose(CpuProfile.Quiet);
        Choose(CpuProfile.Normal);

        _notices.ShouldBe([CpuNotice.NoCeiling]);
    }

    [Fact]
    public void TooHotForTooLongPutsQuietInForceUntilThePersonChooses()
    {
        Change(p => p with
        {
            Profile = CpuProfile.Max,
            Max = p.Max with { Boost = 1 },
            OnBattery = CpuProfile.Max,
            OnMains = CpuProfile.Max,
        });
        _control.Guarding.ShouldBeTrue();

        _control.Cool();
        _control.Pump();

        _control.InForce.ShouldBe(CpuProfile.Quiet);
        _plan.Of(Balanced).Boost.ShouldBe(0u);
        _notices.ShouldBe([CpuNotice.Cooled]);
        _control.Guarding.ShouldBeFalse();

        // Neither the power source nor a start brings the heat back.
        _plan.Plugged = false;
        _control.Pump();
        _plan.Plugged = true;
        _control.Pump();
        _control.Dispose();
        _control = Start();

        _control.InForce.ShouldBe(CpuProfile.Quiet);
        _plan.Of(Balanced).Boost.ShouldBe(0u);

        Choose(CpuProfile.Max);

        _control.InForce.ShouldBe(CpuProfile.Max);
        _plan.Of(Balanced).Boost.ShouldBe(1u);
        _control.Guarding.ShouldBeTrue();
    }

    [Fact]
    public void AProgramsProfileDoesNotLiftTheQuietTheHeatBrought()
    {
        // Any program that runs for the length of the test.
        using Process ping = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;

        try
        {
            Change(p => p with { Programs = [new ProgramRule { Program = "ping.exe", Profile = CpuProfile.Max }] });

            _control.InForce.ShouldBe(CpuProfile.Max);
            _control.Because.ShouldBe("ping.exe");

            _control.Cool();
            _control.Pump();

            _control.InForce.ShouldBe(CpuProfile.Quiet);
            _control.Because.ShouldBeNull();

            // Chosen by hand, and the program has its say again.
            Choose(CpuProfile.Normal);
            _control.InForce.ShouldBe(CpuProfile.Max);
        }
        finally
        {
            ping.Kill();
        }
    }

    [Fact]
    public void TheGuardKeepsOutOfAProcessorThisProgramDoesNotRun()
    {
        _control.Guarding.ShouldBeFalse();

        _control.Cool();
        _control.Pump();

        _settings.Current.Processor.Profile.ShouldBe(CpuProfile.Normal);
        _plan.Written.ShouldBeEmpty();
        _notices.ShouldBeEmpty();
    }

    [Fact]
    public void TheGuardCanBeSwitchedOff()
    {
        Change(p => p with { Profile = CpuProfile.Max, HeatGuard = false });

        _control.Guarding.ShouldBeFalse();
    }

    [Fact]
    public void ACeilingThisProgramKeepsIsReasonEnoughForTheGuard()
    {
        _plan.Scheme = HighPerformance;
        _control.Hold(3800, 3600);
        _control.Pump();

        _control.Guarding.ShouldBeTrue();
    }

    [Fact]
    public void EveryChangeOfThePlanIsLoggedWithItsCause()
    {
        Change(p => p with { OnBattery = CpuProfile.Quiet });
        _log.Clear();

        _plan.Plugged = false;
        _control.Pump();

        _log.ShouldContain($"cpu.plan {Balanced} PERFBOOSTMODE AC 4 -> 0: quiet, unplugged");
        _log.ShouldContain($"cpu.plan {Balanced} PERFBOOSTMODE DC 4 -> 0: quiet, unplugged");

        _plan.Set(Balanced, boost: 2);
        _log.Clear();
        Choose(CpuProfile.Normal);

        _log.ShouldContain($"cpu.plan {Balanced} PERFBOOSTMODE AC is 2, not the 0 written here: somebody else's now");

        _log.Clear();
        Choose(CpuProfile.Quiet);

        _log.ShouldContain($"cpu.plan {Balanced} PERFBOOSTMODE AC 2 -> 0: quiet, chosen");

        _log.Clear();
        _plan.Switch(HighPerformance);
        _control.Pump();

        _log.ShouldContain($"cpu.plan {HighPerformance} PERFBOOSTMODE AC 2 -> 0: quiet, another plan switched on");
    }

    [Fact]
    public void ACauseThatChangedNothingIsNotGivenForTheNextChange()
    {
        // Unplugged with Quiet already in force: nothing to write.
        Change(p => p with { Profile = CpuProfile.Quiet, OnBattery = CpuProfile.Normal, OnMains = CpuProfile.Quiet });
        Change(p => p with { Quiet = p.Quiet with { Boost = -1, Mode = string.Empty }, OnBattery = CpuProfile.Max });
        _log.Clear();

        Change(p => p with { Quiet = p.Quiet with { Boost = 0 } });

        _log.ShouldContain($"cpu.plan {Balanced} PERFBOOSTMODE AC 4 -> 0: quiet, changed on the page");
    }

    [Fact]
    public void AnUninstallTakesTheCeilingOutAndAReinstallPutsItBack()
    {
        _plan.Scheme = HighPerformance;
        Change(p => p with { Profile = CpuProfile.Max, Max = Capped });
        Choose(CpuProfile.Normal);
        _control.Dispose();

        CpuControl.PutBack(_settings, _log, _plan).ShouldBeTrue();

        _plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        _settings.Current.PlanBefore.Values.ShouldBeEmpty();

        _control = Start();
        _plan.Of(HighPerformance).ShouldBe((2u, 4500u, 4500u));
    }

    [Fact]
    public void AChoiceCanStillBeUndoneAfterTheHousekeeping()
    {
        _plan.Scheme = HighPerformance;
        Change(p => p with { Profile = CpuProfile.Max, Max = Capped });
        Choose(CpuProfile.Normal);

        _settings.Undo().ShouldBeTrue();
        _control.Pump();

        _control.InForce.ShouldBe(CpuProfile.Max);
        _settings.Current.PlanBefore.HoldP.ShouldBe(4500);
    }

    private CpuControl Start()
    {
        var control = new CpuControl(_log, _settings, _plan, hybrid: true, pumpItself: false);
        control.Noticed += _notices.Add;
        control.Pump();
        return control;
    }

    /// <summary>A profile chosen on the page.</summary>
    private void Choose(string profile) => Change(p => p with { Profile = profile, Guarded = false });

    private void Change(Func<ProcessorSettings, ProcessorSettings> change)
    {
        SettingsModel now = _settings.Current;
        _settings.Commit(now with { Processor = change(now.Processor) }, WriteReason.UserAction, "a test");
        _control.Pump();
    }

    /// <summary>What was logged, line by line.</summary>
    private sealed class Lines : List<string>, ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Add(formatter(state, exception) + exception);
    }
}
