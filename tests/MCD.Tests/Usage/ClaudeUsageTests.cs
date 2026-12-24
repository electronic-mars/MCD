using System.Text.Json;
using Mcd.Core.Usage;
using Shouldly;

namespace Mcd.Tests.Usage;

/// <summary>
/// The Claude app's file, and what can be worked out from it. Every figure
/// here is made up.
/// </summary>
public sealed class ClaudeUsageTests
{
    // A Monday, and a week that renews on Mondays at nine.
    private static readonly DateTimeOffset Monday = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    private static ClaudeUsage? Read(object file, DateTimeOffset? now = null) =>
        ClaudeUsage.Read(JsonSerializer.SerializeToUtf8Bytes(file), now ?? Monday.AddYears(1));

    private static object Sample(DateTimeOffset at, object used, string org = "one") =>
        new { t = at.ToUnixTimeMilliseconds(), org, u = used };

    /// <summary>The limit in a file with a reading every quarter of an hour, the last one at the given moment.</summary>
    private static ClaudeLimit Limit(string id, DateTimeOffset from, DateTimeOffset to, Func<DateTimeOffset, double> used)
    {
        var samples = new List<object>();

        for (DateTimeOffset at = from; at <= to; at += Quarter)
        {
            samples.Add(Sample(at, new Dictionary<string, double> { [id] = used(at) }));
        }

        return Read(new { version = 2, samples })!.Limits.Single();
    }

    /// <summary>A week used evenly up to 84 per cent, that renews on Mondays at nine.</summary>
    private static double Weekly(DateTimeOffset at) =>
        Math.Floor(((at - Monday).TotalHours % 168 + 168) % 168 / 2);

    [Fact]
    public void BothKnownVersionsAreRead()
    {
        long at = Monday.ToUnixTimeMilliseconds();

        foreach (object file in new object[]
        {
            new { version = 1, samples = new[] { new { t = at, fh = 12, sd = 34 } } },
            new { version = 2, samples = new[] { new { t = at, org = "one", u = new { fh = 12, sd = 34 } } } },
        })
        {
            ClaudeUsage read = Read(file)!;

            read.CheckedAt.ShouldBe(Monday);
            read.Limits.Select(l => (l.Id, l.Used)).ShouldBe([(ClaudeUsage.Session, 12), (ClaudeUsage.Week, 34)]);
        }
    }

    [Fact]
    public void AnUnknownFileIsNoDataRatherThanAGuess()
    {
        var samples = new[] { Sample(Monday, new { fh = 12 }) };

        Read(new { version = 3, samples }).ShouldBeNull();
        Read(new { samples }).ShouldBeNull();
        Read(new { version = 2 }).ShouldBeNull();
        Read(new { version = 2, samples = Array.Empty<object>() }).ShouldBeNull();
        Read(new { version = 2, samples = new[] { Sample(Monday, new { other = 12 }) } }).ShouldBeNull();
        Read(new[] { 1, 2 }).ShouldBeNull();
    }

    [Fact]
    public void AFileCaughtHalfWrittenSaysSo() =>
        Should.Throw<JsonException>(() => ClaudeUsage.Read("{\"version\":2,\"samples\":[{\"t\":17"u8.ToArray(), Monday));

    [Fact]
    public void AModelsOwnWeekIsReadWhereThePlanCountsOne() =>
        Read(new { version = 2, samples = new[] { Sample(Monday, new { sn = 5, so = 7, sd = 34, fh = 12 }) } })!
            .Limits.Select(l => l.Id)
            .ShouldBe([ClaudeUsage.Session, ClaudeUsage.Week, ClaudeUsage.Opus, ClaudeUsage.Sonnet]);

    [Fact]
    public void FiguresStayBetweenNothingAndAll() =>
        Read(new { version = 2, samples = new[] { Sample(Monday, new { fh = 112, sd = -3 }) } })!
            .Limits.Select(l => l.Used)
            .ShouldBe([100, 0]);

    [Fact]
    public void OnlyTheAccountSignedInNowCounts()
    {
        ClaudeLimit limit = Read(new
        {
            version = 2,
            samples = new[]
            {
                Sample(Monday, new { fh = 90 }, "another"),
                Sample(Monday + Quarter, new { fh = 3 }),
            },
        })!.Limits.Single();

        limit.History.ShouldBe([new ClaudeReading(Monday + Quarter, 3)]);
    }

    [Fact]
    public void AReadingFromTheFutureIsNotTheLatest() =>
        Read(
            new { version = 2, samples = new[] { Sample(Monday.AddDays(3), new { fh = 90 }), Sample(Monday, new { fh = 3 }) } },
            Monday.AddMinutes(1))!
            .CheckedAt.ShouldBe(Monday);

    [Fact]
    public void FiveHoursEndNoLaterThanFiveHoursAfterTheyWereFirstSeen()
    {
        ClaudeLimit limit = Limit(ClaudeUsage.Session, Monday.AddHours(-3), Monday.AddHours(2), at => at < Monday ? 0 : 5 + (at - Monday).TotalHours);

        limit.Renews.ShouldBe(Monday.AddHours(5));
        limit.UsedAt(Monday.AddHours(4)).ShouldBe(7);
        limit.UsedAt(Monday.AddHours(5)).ShouldBeNull();
    }

    [Fact]
    public void WorkThatGoesOnAcrossARenewalStartsTheNextFiveHours() =>
        Limit(ClaudeUsage.Session, Monday.AddHours(-3), Monday.AddHours(1), at => at < Monday ? 60 : 4)
            .Renews.ShouldBe(Monday.AddHours(5));

    [Fact]
    public void AFigureThatRoundsDownByOneIsNotARenewal() =>
        Limit(ClaudeUsage.Session, Monday, Monday.AddHours(2), at => at == Monday.AddHours(1) ? 41 : 42)
            .Renews.ShouldBe(Monday.AddHours(5));

    [Fact]
    public void NothingUsedHasNoEnd()
    {
        ClaudeLimit limit = Limit(ClaudeUsage.Session, Monday, Monday.AddHours(1), _ => 0);

        limit.Renews.ShouldBeNull();
        limit.UsedAt(Monday.AddHours(2)).ShouldBe(0);
        limit.UsedAt(Monday.AddHours(6)).ShouldBeNull();
    }

    [Fact]
    public void MoreThanFiveHoursWithoutARenewalAreNotOneSession() =>
        Limit(ClaudeUsage.Session, Monday, Monday.AddHours(7), _ => 3).Renews.ShouldBeNull();

    [Fact]
    public void AWeekRenewsAtTheHourItsDropsAgreeOn() =>
        Limit(ClaudeUsage.Week, Monday.AddMinutes(-20), Monday.AddDays(10), Weekly)
            .Renews.ShouldBe(Monday.AddDays(14));

    [Fact]
    public void AnEmptyingInTheMiddleOfAWeekDoesNotMoveTheSchedule()
    {
        DateTimeOffset emptied = Monday.AddDays(12).AddHours(3.5);

        double Used(DateTimeOffset at) => Weekly(at) - (at >= emptied && at < Monday.AddDays(14) ? Weekly(emptied) : 0);

        // Before the week it happened in is over, and after.
        Limit(ClaudeUsage.Week, Monday.AddMinutes(-20), Monday.AddDays(13), Used).Renews.ShouldBe(Monday.AddDays(14));
        Limit(ClaudeUsage.Week, Monday.AddMinutes(-20), Monday.AddDays(15), Used).Renews.ShouldBe(Monday.AddDays(21));
    }

    [Fact]
    public void OneDropAloneSaysNothingAboutTheNext()
    {
        ClaudeLimit limit = Limit(ClaudeUsage.Week, Monday.AddMinutes(-20), Monday.AddDays(3), Weekly);

        limit.Renews.ShouldBeNull();
        limit.UsedAt(Monday.AddDays(3.9)).ShouldBe(35);
        limit.UsedAt(Monday.AddDays(4)).ShouldBeNull();
    }

    [Fact]
    public void AScheduleThatWasNotKeptIsForgotten()
    {
        // Two Mondays agree, and on the third the figure goes on rising.
        double Used(DateTimeOffset at) => at < Monday.AddDays(14) ? Weekly(at) : 84 + Math.Floor((at - Monday.AddDays(14)).TotalHours / 12);

        Limit(ClaudeUsage.Week, Monday.AddMinutes(-20), Monday.AddDays(16), Used).Renews.ShouldBeNull();
    }

    [Fact]
    public void ARenewalNobodySawStillCounts()
    {
        // The app was closed over the weekend and past the renewal.
        var samples = new List<object>();

        for (DateTimeOffset at = Monday.AddMinutes(-20); at <= Monday.AddDays(16); at += Quarter)
        {
            if (at < Monday.AddDays(12) || at > Monday.AddDays(15))
            {
                samples.Add(Sample(at, new { sd = Weekly(at) }));
            }
        }

        Read(new { version = 2, samples })!.Limits.Single().Renews.ShouldBe(Monday.AddDays(21));
    }
}
