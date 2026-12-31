using Mcd.Core.Processor;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Mcd.Tests.Processor;

/// <summary>
/// A profile goes into the power plan and comes out again leaving the plan
/// exactly as it was found - the one promise that matters, because the plan
/// outlives the program.
/// </summary>
public sealed class ProfilesTests
{
    private const string Here = "THIS-PC";

    private static readonly Guid Balanced = FakePlan.Balanced;
    private static readonly Guid HighPerformance = FakePlan.HighPerformance;

    private static readonly CpuProfile Quiet = new ProcessorSettings().Quiet;
    private static readonly CpuProfile Max = new ProcessorSettings().Max;

    /// <summary>A profile with every value set, the ceilings lifted: the hardest one to take out again.</summary>
    private static readonly CpuProfile Hot = new() { Mode = CpuProfile.Performance, Boost = 2, MaxP = 0, MaxE = 0 };

    [Fact]
    public void NormalAfterQuietPutsEveryValueBackAndForgetsThem()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        ProfileResult quiet = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here);

        quiet.Done.ShouldBeTrue();
        plan.Values[(Balanced, PowerPlan.Boost, true)].ShouldBe(0u);
        plan.Values[(Balanced, PowerPlan.Boost, false)].ShouldBe(0u);
        plan.CurrentMode.ShouldBe(PowerPlan.Efficiency);
        plan.Applied.ShouldBe(1);

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, quiet.Before, Here);

        normal.Done.ShouldBeTrue();
        plan.Values.ShouldBe(original);
        plan.CurrentMode.ShouldBe(PowerPlan.Balanced);
        normal.Before.Values.ShouldBeEmpty();
    }

    [Fact]
    public void GoingFromOneProfileToAnotherKeepsTheFirstOriginalsNotTheFirstProfile()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;
        before = Profiles.Apply(plan, Hot, hybrid: true, before, Here).Before;

        plan.Values[(Balanced, PowerPlan.Boost, true)].ShouldBe(2u);
        plan.Values[(Balanced, PowerPlan.MaxFrequencyFast, true)].ShouldBe(0u);
        plan.Values[(Balanced, PowerPlan.MaxFrequency, false)].ShouldBe(0u);

        Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Values.ShouldBe(original);
        plan.CurrentMode.ShouldBe(PowerPlan.Balanced);
    }

    [Fact]
    public void WhatTheNextProfileLeavesAloneGoesBackAtOnce()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        PlanBackup before = Profiles.Apply(plan, Hot, hybrid: true, new PlanBackup(), Here).Before;

        // Quiet sets no ceilings, so the lifted ones are taken out on the way in.
        Profiles.Apply(plan, Quiet, hybrid: true, before, Here);

        plan.Values[(Balanced, PowerPlan.MaxFrequencyFast, true)].ShouldBe(original[(Balanced, PowerPlan.MaxFrequencyFast, true)]);
        plan.Values[(Balanced, PowerPlan.MaxFrequency, false)].ShouldBe(original[(Balanced, PowerPlan.MaxFrequency, false)]);
    }

    [Fact]
    public void WithOneKindOfCoreThePerformanceCeilingIsThePlansOnlyOne()
    {
        var plan = new FakePlan();
        CpuProfile capped = Quiet with { MaxP = 2500, MaxE = 1000 };

        Profiles.Apply(plan, capped, hybrid: false, new PlanBackup(), Here);

        plan.Values[(Balanced, PowerPlan.MaxFrequency, true)].ShouldBe(2500u);
        plan.Values[(Balanced, PowerPlan.MaxFrequencyFast, true)].ShouldBe(3800u);
    }

    [Fact]
    public void ARecordFromAnotherComputerIsNeverPutBack()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        var carried = new PlanBackup
        {
            Machine = "OTHER-PC",
            Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                .Add($"{Balanced:D}/{PowerPlan.MaxFrequencyFast:D}/ac", "1200"),
        };

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, carried, Here);

        plan.Values.ShouldBe(original);
        normal.Before.Values.ShouldBeEmpty();
    }

    [Fact]
    public void APlanSwitchedInBetweenGetsItsOwnValuesBack()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        // Somebody chose another plan in the Control Panel meanwhile.
        plan.Scheme = HighPerformance;
        Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Values.ShouldBe(original);
    }

    [Fact]
    public void ALockedPlanIsReportedAndItsOriginalsAreKeptForLater()
    {
        var plan = new FakePlan();
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        plan.Locked = true;
        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        normal.Done.ShouldBeFalse();
        normal.Before.Values.Count.ShouldBe(before.Values.Count - 1);
        normal.Before.Values.ShouldNotContainKey("mode");
    }

    [Fact]
    public void NoPowerModesIsNotAFailureOfThePlan()
    {
        var plan = new FakePlan { Modes = false };

        ProfileResult quiet = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here);

        quiet.Done.ShouldBeTrue();
        quiet.ModeRefused.ShouldBeTrue();
        quiet.Before.Values.ShouldNotContainKey("mode");
    }

    [Fact]
    public void MaximumOnlyChoosesThePowerModeAndLeavesTheLimitsAsTheyAre()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        ProfileResult max = Profiles.Apply(plan, Max, hybrid: true, new PlanBackup(), Here);

        max.Done.ShouldBeTrue();
        plan.Values.ShouldBe(original);
        plan.Applied.ShouldBe(0);
        plan.CurrentMode.ShouldBe(PowerPlan.Performance);
    }

    [Fact]
    public void TheSoftMaximumAfterTheHotOnePutsTheLimitsBackAndKeepsOnlyTheMode()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        // A plan left as 0.1.24's Maximum left it, then the soft one.
        PlanBackup before = Profiles.Apply(plan, Hot, hybrid: true, new PlanBackup(), Here).Before;
        before = Profiles.Apply(plan, Max, hybrid: true, before, Here).Before;

        plan.Values.ShouldBe(original);
        plan.CurrentMode.ShouldBe(PowerPlan.Performance);
        before.Values.Keys.ShouldBe(["mode"]);

        Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.CurrentMode.ShouldBe(PowerPlan.Balanced);
    }

    [Fact]
    public void AValueSomebodyElseHasChangedIsLeftAsItIs()
    {
        var plan = new FakePlan();
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        // A batch file, while Quiet holds the turbo off.
        plan.Set(Balanced, boost: 2);

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Of(Balanced).Boost.ShouldBe(2u);
        normal.Before.Values.ShouldBeEmpty();
    }

    [Fact]
    public void AValueSomebodyElseHasChangedIsWhatTheNextProfileComesBackTo()
    {
        var plan = new FakePlan();
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        plan.Set(Balanced, boost: 2);

        before = Profiles.Apply(plan, new CpuProfile { Boost = 1 }, hybrid: true, before, Here).Before;
        plan.Of(Balanced).Boost.ShouldBe(1u);

        Profiles.Apply(plan, null, hybrid: true, before, Here);
        plan.Of(Balanced).Boost.ShouldBe(2u);
    }

    [Fact]
    public void ARecordFromBeforeItSaidWhatWasWrittenIsCheckedAgainstTheProfile()
    {
        // The home computer's: "it was 2", from Maximum with the turbo off.
        PlanBackup old = new()
        {
            Machine = Here,
            Values = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                .Add($"{Balanced:D}/{PowerPlan.Boost:D}/ac", "2")
                .Add($"{Balanced:D}/{PowerPlan.Boost:D}/dc", "2"),
        };

        CpuProfile off = Max with { Boost = 0 };

        var plan = new FakePlan();
        plan.Set(Balanced, boost: 0);

        ProfileResult again = Profiles.Apply(plan, off, hybrid: true, old, Here);
        again.Written.ShouldBeEmpty();
        Profiles.Apply(plan, null, hybrid: true, again.Before, Here);
        plan.Of(Balanced).Boost.ShouldBe(2u);

        // The same record, and a plan somebody has rewritten since.
        plan.Set(Balanced, boost: 4);

        again = Profiles.Apply(plan, off, hybrid: true, old, Here);
        plan.Of(Balanced).Boost.ShouldBe(0u);
        Profiles.Apply(plan, null, hybrid: true, again.Before, Here);
        plan.Of(Balanced).Boost.ShouldBe(4u);
    }

    [Fact]
    public void AnotherPlanInForceGetsTheProfileAndTheFirstOneKeepsIt()
    {
        var plan = new FakePlan();
        var original = plan.Copy();
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        plan.Scheme = HighPerformance;
        before = Profiles.Apply(plan, Quiet, hybrid: true, before, Here).Before;

        plan.Of(HighPerformance).Boost.ShouldBe(0u);
        plan.Of(Balanced).Boost.ShouldBe(0u);

        Profiles.Apply(plan, null, hybrid: true, before, Here);
        plan.Values.ShouldBe(original);
    }

    [Fact]
    public void TheSameProfileAgainWritesNothing()
    {
        var plan = new FakePlan();
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;
        plan.Written.Clear();
        plan.Applied = 0;

        ProfileResult again = Profiles.Apply(plan, Quiet, hybrid: true, before, Here);

        plan.Written.ShouldBeEmpty();
        plan.Applied.ShouldBe(0);
        again.Before.Values.Count.ShouldBe(before.Values.Count);
    }

    [Fact]
    public void APlanThatIsGoneIsForgotten()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        plan.Scheme = Balanced;

        foreach (var key in plan.Values.Keys.Where(k => k.Scheme == HighPerformance).ToList())
        {
            plan.Values.Remove(key);
        }

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        normal.Done.ShouldBeTrue();
        normal.Before.Values.ShouldBeEmpty();
        normal.Before.Wrote.ShouldBeEmpty();
    }

    [Fact]
    public void EveryChangeIsListedForTheLog()
    {
        var plan = new FakePlan();
        ProfileResult quiet = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here);

        quiet.Written.ShouldBe(
        [
            new PlanChange(Balanced, PowerPlan.Boost, Mains: true, Was: 4, Now: 0),
            new PlanChange(Balanced, PowerPlan.Boost, Mains: false, Was: 4, Now: 0),
        ]);
        quiet.Foreign.ShouldBeEmpty();

        plan.Values[(Balanced, PowerPlan.Boost, false)] = 2;
        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, quiet.Before, Here);

        normal.Written.ShouldBe([new PlanChange(Balanced, PowerPlan.Boost, Mains: true, Was: 0, Now: 4)]);
        normal.Foreign.ShouldBe([new PlanChange(Balanced, PowerPlan.Boost, Mains: false, Was: 0, Now: 2)]);
    }

    [Fact]
    public void NormalWithNothingRecordedTouchesNothing()
    {
        var plan = new FakePlan();
        var original = plan.Copy();

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, new PlanBackup(), Here);

        normal.Done.ShouldBeTrue();
        plan.Values.ShouldBe(original);
        plan.Applied.ShouldBe(0);
    }

    [Fact]
    public void TheUninstallersPutBackLeavesThePlanAsFoundAndTheRecordEmpty()
    {
        var plan = new FakePlan();
        Dictionary<(Guid, Guid, bool), uint> original = plan.Copy();
        string dir = Path.Combine(Path.GetTempPath(), "mcd-putback-" + Guid.NewGuid().ToString("N"));

        try
        {
            using (var settings = new SettingsService(NullLogger<SettingsService>.Instance, dir))
            {
                PlanBackup before = Profiles.Apply(plan, Hot, hybrid: true, new PlanBackup(), Environment.MachineName).Before;
                settings.Commit(settings.Current with { PlanBefore = before }, WriteReason.PowerPlan);

                CpuControl.PutBack(settings, NullLogger.Instance, plan).ShouldBeTrue();
            }

            plan.Values.ShouldBe(original);
            plan.CurrentMode.ShouldBe(PowerPlan.Balanced);

            using var reread = new SettingsService(NullLogger<SettingsService>.Instance, dir);
            reread.Current.PlanBefore.Values.ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
