using Mcd.Core.Processor;
using Shouldly;

namespace Mcd.Tests.Processor;

/// <summary>Too hot for too long, and nothing less than that.</summary>
public sealed class HeatGuardTests
{
    private readonly HeatGuard _guard = new();

    [Fact]
    public void ItFiresAfterMoreThanTenSecondsAboveTheLimit()
    {
        Run(0, 10, 96).ShouldBeEmpty();
        Run(11, 11, 96).ShouldBe([11]);
    }

    [Fact]
    public void ExactlyTheLimitIsNotTooHot() => Run(0, 60, HeatGuard.Limit).ShouldBeEmpty();

    [Fact]
    public void OneCoolerReadingStartsTheCountAgain()
    {
        Run(0, 9, 99).ShouldBeEmpty();
        Run(10, 10, 95).ShouldBeEmpty();
        Run(11, 21, 99).ShouldBeEmpty();
        Run(22, 22, 99).ShouldBe([22]);
    }

    [Fact]
    public void NothingIsAssumedAboutTheTimeNobodyWasReading()
    {
        // Asleep, or behind the lock screen, for a minute between two hot readings.
        Run(0, 5, 97).ShouldBeEmpty();
        Run(65, 75, 97).ShouldBeEmpty();
        Run(76, 76, 97).ShouldBe([76]);
    }

    [Fact]
    public void AReadingMissedNowAndThenDoesNotStartItAgain()
    {
        // A source that answers every other second.
        _guard.TooLong(97, TimeSpan.Zero).ShouldBeFalse();

        for (int second = 2; second <= 10; second += 2)
        {
            _guard.TooLong(97, TimeSpan.FromSeconds(second)).ShouldBeFalse();
        }

        _guard.TooLong(97, TimeSpan.FromSeconds(12)).ShouldBeTrue();
    }

    [Fact]
    public void ForgettingStartsTheCountAgain()
    {
        Run(0, 9, 97).ShouldBeEmpty();
        _guard.Forget();
        Run(10, 20, 97).ShouldBeEmpty();
        Run(21, 21, 97).ShouldBe([21]);
    }

    [Fact]
    public void ItIsReadyAgainAfterCoolingDown()
    {
        Run(0, 11, 97).ShouldBe([11]);
        Run(12, 12, 70).ShouldBeEmpty();
        Run(13, 24, 97).ShouldBe([24]);
    }

    /// <summary>The seconds, of these, at which the guard fired.</summary>
    private int[] Run(int from, int to, double degrees) =>
        [.. Enumerable.Range(from, to - from + 1).Where(s => _guard.TooLong(degrees, TimeSpan.FromSeconds(s)))];
}
