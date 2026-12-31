using Mcd.Interop.Machine;
using Shouldly;

namespace Mcd.Tests.Machine;

public sealed class AwakeRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 14, 20, 0, TimeSpan.FromHours(3));

    private static readonly AwakeRules Render = new() { Programs = ["blender.exe"] };

    private static AwakeFacts Seen(
        string? running = null, int screens = 1, int percent = 80, bool plugged = true, bool battery = true) =>
        new(running, screens, battery ? new BatteryState(true, percent, false, plugged, -1) : BatteryState.None);

    [Fact]
    public void WithNoSettingsTheCupIsWhatItAlwaysWas()
    {
        AwakeRules rules = AwakeRules.Together([new AwakeRules(), new AwakeRules()]);

        rules.ScreenMayRest.ShouldBeFalse();
        rules.Watches.ShouldBeFalse();

        // Fills itself at the start, with no end; stays through anything the
        // machine does; empties on a press and stays empty.
        AwakeState state = new AwakeState().Fill(null, byItself: true, rules);
        state = state.Next(rules, Seen("blender.exe", 3, percent: 1, plugged: false), Now);
        state.On.ShouldBeTrue();
        state.Until.ShouldBeNull();
        state.Because.ShouldBe(AwakeReasons.None);

        state = state.Empty().Next(rules, Seen("blender.exe", 3), Now);
        state.On.ShouldBeFalse();
    }

    [Fact]
    public void ATimedCupEmptiesItselfAtItsTime()
    {
        AwakeState state = new AwakeState().Fill(Now.AddMinutes(15), false, new AwakeRules());

        state.Next(new AwakeRules(), Seen(), Now.AddMinutes(14)).On.ShouldBeTrue();
        state.Next(new AwakeRules(), Seen(), Now.AddMinutes(15)).On.ShouldBeFalse();
    }

    [Fact]
    public void AConditionHoldsOnlyWhileItIsTrue()
    {
        var state = new AwakeState();

        state = state.Next(Render, Seen("blender.exe"), Now);
        state.On.ShouldBeTrue();
        state.Because.ShouldBe(AwakeReasons.Program);

        state.Next(Render, Seen(), Now).On.ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void ASecondScreenIsMoreThanOne(int screens, bool on) =>
        new AwakeState().Next(new AwakeRules(SecondScreen: true), Seen(screens: screens), Now).On.ShouldBe(on);

    [Fact]
    public void MainsPowerIsTheChargerIn()
    {
        var rules = new AwakeRules(Mains: true);

        new AwakeState().Next(rules, Seen(plugged: true), Now).Because.ShouldBe(AwakeReasons.Mains);
        new AwakeState().Next(rules, Seen(plugged: false), Now).On.ShouldBeFalse();
    }

    [Fact]
    public void EmptiedByHandStaysEmptyUntilTheConditionBeginsAgain()
    {
        AwakeState state = new AwakeState().Next(Render, Seen("blender.exe"), Now).Empty();
        state.On.ShouldBeFalse();

        state = state.Next(Render, Seen("blender.exe"), Now);
        state.On.ShouldBeFalse();
        state.Paused.ShouldBe(AwakeReasons.Program);

        state = state.Next(Render, Seen(), Now).Next(Render, Seen("blender.exe"), Now);
        state.On.ShouldBeTrue();
    }

    [Fact]
    public void AnotherConditionStillFillsACupEmptiedDuringTheFirst()
    {
        AwakeRules rules = Render with { SecondScreen = true };

        AwakeState state = new AwakeState().Next(rules, Seen("blender.exe"), Now).Empty()
            .Next(rules, Seen("blender.exe", screens: 2), Now);

        state.Because.ShouldBe(AwakeReasons.SecondScreen);
    }

    [Fact]
    public void ACupDoesNotFillItselfOverACondition()
    {
        new AwakeState().Fill(null, byItself: true, Render).On.ShouldBeFalse();

        // Nor stays full of itself once a condition is set.
        new AwakeState().Fill(null, byItself: true, new AwakeRules()).Next(Render, Seen(), Now).On.ShouldBeFalse();

        // Filled by hand, it does.
        new AwakeState().Fill(null, byItself: false, Render).Next(Render, Seen(), Now).On.ShouldBeTrue();
    }

    [Theory]
    [InlineData(21, false, true)]
    [InlineData(20, false, false)]
    [InlineData(5, true, true)]
    [InlineData(-1, false, true)]
    public void ALowChargeEmptiesTheCupOnlyOnTheBattery(int percent, bool plugged, bool on)
    {
        var rules = new AwakeRules(LowBattery: 20);

        new AwakeState().Fill(null, false, rules)
            .Next(rules, Seen(percent: percent, plugged: plugged), Now).On.ShouldBe(on);
    }

    [Fact]
    public void ALowChargeOverrulesAConditionAndTheChargerGivesItBack()
    {
        AwakeRules rules = Render with { LowBattery = 20 };

        AwakeState state = new AwakeState().Next(rules, Seen("blender.exe", percent: 10, plugged: false), Now);
        state.On.ShouldBeFalse();
        state.Low.ShouldBeTrue();

        state.Next(rules, Seen("blender.exe", percent: 10, plugged: true), Now).On.ShouldBeTrue();
    }

    [Fact]
    public void APressAtALowChargeIsObeyed()
    {
        var rules = new AwakeRules(LowBattery: 20);
        AwakeFacts low = Seen(percent: 15, plugged: false);

        AwakeState state = new AwakeState().Next(rules, low, Now).Fill(null, false, rules);
        state = state.Next(rules, low, Now).Next(rules, Seen(percent: 14, plugged: false), Now);
        state.On.ShouldBeTrue();

        // Charged and run down again, the limit counts once more.
        state = state.Next(rules, Seen(percent: 60), Now);
        state.Next(rules, low, Now).On.ShouldBeFalse();
    }

    [Fact]
    public void WhatAnyCupAsksForCounts()
    {
        AwakeRules rules = AwakeRules.Together(
        [
            new AwakeRules(LowBattery: 10) { Programs = ["a.exe"] },
            new AwakeRules(ScreenMayRest: true, LowBattery: 30, Mains: true) { Programs = ["A.exe", "b.exe"] },
        ]);

        rules.ScreenMayRest.ShouldBeTrue();
        rules.LowBattery.ShouldBe(30);
        rules.Mains.ShouldBeTrue();
        rules.SecondScreen.ShouldBeFalse();
        rules.Programs.ShouldBe(["a.exe", "b.exe"]);
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(1, "0:01")]
    [InlineData(61, "0:02")]
    [InlineData(3600, "1:00")]
    [InlineData(12 * 3600, "12:00")]
    public void TheFigureOnTheBar(int seconds, string said)
    {
        AwakeTimes.Figure(TimeSpan.FromSeconds(seconds)).ShouldBe(said);
        said.Length.ShouldBeLessThanOrEqualTo(AwakeTimes.Widest.Length);
    }

    [Fact]
    public void RoundHoursStartAtTheNextOneWorthOffering()
    {
        TimeZoneInfo zone = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(3), "t", "t");

        AwakeTimes.RoundHours(Now, zone, 3).Select(t => t.ToString("HH:mm"))
            .ShouldBe(["15:00", "16:00", "17:00"]);

        // Ten minutes to the hour is not a time to keep a machine awake for.
        AwakeTimes.RoundHours(Now.AddMinutes(30), zone, 1).Single().ToString("HH:mm:ss.fffffff")
            .ShouldBe("16:00:00.0000000");
    }

    [Fact]
    public void ARunningProgramIsFoundByItsFile()
    {
        Programs.IsRunning(Path.GetFileName(Environment.ProcessPath!)).ShouldBeTrue();
        Programs.IsRunning("no such program.exe").ShouldBeFalse();
    }
}
