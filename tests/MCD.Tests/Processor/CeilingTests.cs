using Mcd.Core.Processor;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Shouldly;

namespace Mcd.Tests.Processor;

/// <summary>
/// The turbo never comes on over a ceiling that has just gone: an i9-14900HX
/// in a laptop ran at 96 to 100 °C without one.
/// </summary>
public sealed class CeilingTests
{
    private const string Here = "THIS-PC";

    private static readonly Guid Balanced = FakePlan.Balanced;
    private static readonly Guid HighPerformance = FakePlan.HighPerformance;

    private static readonly CpuProfile Quiet = new ProcessorSettings().Quiet;

    /// <summary>The Maximum of the computer it went wrong on, before its ceilings were given up.</summary>
    private static readonly CpuProfile Capped = new() { Mode = CpuProfile.Performance, MaxP = 4500, MaxE = 4500 };

    [Fact]
    public void TheCeilingIsWrittenBeforeTheTurboIsSwitchedOn()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        plan.Set(HighPerformance, boost: 0);

        Profiles.Apply(plan, new CpuProfile { Boost = 1, MaxP = 4200, MaxE = 3600 }, hybrid: true, new PlanBackup(), Here);

        plan.Written.Select(w => w.Setting == PowerPlan.Boost).ShouldBe([false, false, false, false, true, true]);
        plan.Of(HighPerformance).ShouldBe((1u, 4200u, 3600u));
        plan.Applied.ShouldBe(1);
    }

    [Fact]
    public void ATurboWhoseCeilingWindowsRefusedStaysOff()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        plan.Set(HighPerformance, boost: 0);
        plan.Refused.Add(PowerPlan.MaxFrequencyFast);

        ProfileResult result = Profiles.Apply(
            plan, new CpuProfile { Boost = 1, MaxP = 4200, MaxE = 3600 }, hybrid: true, new PlanBackup(), Here);

        result.Done.ShouldBeFalse();
        plan.Of(HighPerformance).Boost.ShouldBe(0u);
    }

    [Fact]
    public void ACeilingIsTakenAwayOnlyOnceTheTurboIsOff()
    {
        var plan = new FakePlan();

        Profiles.Apply(plan, new CpuProfile { Boost = 0, MaxP = 0, MaxE = 0 }, hybrid: true, new PlanBackup(), Here);

        plan.Written.Select(w => w.Setting == PowerPlan.Boost).ShouldBe([true, true, false, false, false, false]);
        plan.Of(Balanced).ShouldBe((0u, 0u, 0u));
    }

    [Fact]
    public void GoingBackToNormalKeepsTheCeilingOfAPlanThatHadNone()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;

        Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 4500u, 4500u));
    }

    [Fact]
    public void AsWindowsHasItKeepsTheCeilingOfAPlanThatHadNone()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;

        // -1 for both, chosen on the page: 28.12 to 30.12 on the home computer.
        Profiles.Apply(plan, Capped with { MaxP = -1, MaxE = -1 }, hybrid: true, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 4500u, 4500u));
    }

    [Fact]
    public void ACeilingLowerThanTheOfferedOneIsRaisedToIt()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(
            plan, Quiet with { MaxP = 2500, MaxE = 1500 }, hybrid: true, new PlanBackup(), Here).Before;

        // Quiet's own ceilings are Quiet's: Normal must not stay that slow.
        Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 3800u, 3600u));
    }

    [Fact]
    public void ACeilingThePlanHadItselfComesBackAsItWas()
    {
        var plan = new FakePlan();
        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;

        plan.Of(Balanced).ShouldBe((4u, 4500u, 4500u));
        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Of(Balanced).ShouldBe((4u, 3800u, 3600u));
        normal.Before.Values.ShouldBeEmpty();
    }

    [Fact]
    public void CeilingsPutThereByHandAreNeverTouched()
    {
        // The home computer on 31.12: 4200 and 3600 written into both plans by
        // hand, the turbo switched off by Maximum over a remembered 2.
        var plan = new FakePlan { Scheme = HighPerformance };
        plan.Set(Balanced, boost: 2, maxP: 4200, maxE: 3600);
        plan.Set(HighPerformance, boost: 2, maxP: 4200, maxE: 3600);

        CpuProfile max = new ProcessorSettings().Max with { Boost = 0 };
        var before = new PlanBackup();

        foreach (CpuProfile? next in new[] { max, Quiet, max, null })
        {
            before = Profiles.Apply(plan, next, hybrid: true, before, Here).Before;

            plan.Of(HighPerformance).ShouldBe((next is null ? 2u : 0u, 4200u, 3600u));
            plan.Of(Balanced).ShouldBe((2u, 4200u, 3600u));
        }
    }

    [Fact]
    public void TheCeilingKeptGoesIntoEveryPlanWithoutOneOfItsOwn()
    {
        var ultimate = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
        var plan = new FakePlan { Scheme = HighPerformance };
        plan.Set(ultimate, boost: 2, maxP: 0, maxE: 0);

        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;
        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        normal.Kept.ShouldBeTrue();
        normal.Bare.ShouldBeFalse();

        plan.Scheme = ultimate;
        before = Profiles.Apply(plan, null, hybrid: true, normal.Before, Here).Before;
        plan.Of(ultimate).ShouldBe((2u, 4500u, 4500u));

        plan.Scheme = Balanced;
        Profiles.Apply(plan, null, hybrid: true, before, Here).Kept.ShouldBeFalse();
        plan.Of(Balanced).ShouldBe((4u, 3800u, 3600u));
    }

    [Fact]
    public void LettingTheCeilingGoTakesItOutAndForgetsIt()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;
        before = Profiles.Apply(plan, null, hybrid: true, before, Here).Before;

        ProfileResult let = Profiles.Apply(plan, null, hybrid: true, before with { HoldP = 0, HoldE = 0 }, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        let.Before.Values.ShouldBeEmpty();
        let.Before.Wrote.ShouldBeEmpty();

        // And it is remembered: the next profile's ceiling goes with the profile.
        before = Profiles.Apply(plan, Capped, hybrid: true, let.Before, Here).Before;
        Profiles.Apply(plan, null, hybrid: true, before, Here).Kept.ShouldBeFalse();
        plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
    }

    [Fact]
    public void ACeilingAskedForIsPutWhereThereIsNone()
    {
        var plan = new FakePlan { Scheme = HighPerformance };

        Profiles.Apply(
            plan, null, hybrid: true, new PlanBackup { Machine = Here, HoldP = 3800, HoldE = 3600 }, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 3800u, 3600u));
    }

    [Fact]
    public void AProfileThatSaysNoLimitGetsNone()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        PlanBackup before = Profiles.Apply(plan, Capped, hybrid: true, new PlanBackup(), Here).Before;

        ProfileResult free = Profiles.Apply(plan, Capped with { MaxP = 0, MaxE = 0 }, hybrid: true, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        free.Kept.ShouldBeFalse();
        free.Bare.ShouldBeTrue();
    }

    [Fact]
    public void WithOneKindOfCoreTheCeilingKeptIsThePlansOnlyOneAndNotBelowTheBaseClock()
    {
        // A desktop processor that does 4500 without any turbo.
        var plan = new FakePlan { Scheme = HighPerformance, Base = 4500 };
        PlanBackup before = Profiles.Apply(
            plan, Quiet with { MaxP = 2500 }, hybrid: false, new PlanBackup(), Here).Before;

        ProfileResult normal = Profiles.Apply(plan, null, hybrid: false, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 0u, 4500u));
        normal.Before.HoldP.ShouldBe(4500);
        normal.Before.HoldE.ShouldBe(-1);
        normal.Bare.ShouldBeFalse();
    }

    [Fact]
    public void TheTurboBackOnWithoutACeilingIsReportedAndRemembered()
    {
        var plan = new FakePlan { Scheme = HighPerformance };

        // As Windows ships it: nobody's doing, nothing to say.
        ProfileResult untouched = Profiles.Apply(plan, null, hybrid: true, new PlanBackup(), Here);
        untouched.Bare.ShouldBeFalse();
        untouched.Before.ShouldBe(new PlanBackup());

        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, untouched.Before, Here).Before;
        ProfileResult normal = Profiles.Apply(plan, null, hybrid: true, before, Here);

        plan.Of(HighPerformance).ShouldBe((2u, 0u, 0u));
        normal.Bare.ShouldBeTrue();
        normal.Before.Told.ShouldBeTrue();
        normal.Before.Machine.ShouldBe(Here);
    }

    [Fact]
    public void OneKindOfCoreWithoutACeilingIsEnoughToReport()
    {
        var plan = new FakePlan { Scheme = HighPerformance };
        plan.Set(HighPerformance, boost: 2, maxP: 4200, maxE: 0);

        PlanBackup before = Profiles.Apply(plan, Quiet, hybrid: true, new PlanBackup(), Here).Before;

        Profiles.Apply(plan, null, hybrid: true, before, Here).Bare.ShouldBeTrue();
    }
}
