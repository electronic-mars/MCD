using System.Diagnostics;
using Mcd.Interop.Machine;
using Shouldly;

namespace Mcd.Tests.Machine;

public sealed class ProgramLoadTests
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const long Megabyte = 1024 * 1024;

    private static ProcessSnapshot At(double seconds, params ProcessSample[] all) =>
        new((long)(seconds * Stopwatch.Frequency), [.. all]);

    private static string Plain(ProcessSample process) => process.File.ToLowerInvariant();

    private static ProcessSample One(uint id, string file, long busy = 0, long memory = 0, long started = 1) =>
        new(id, started, file, busy, memory);

    [Fact]
    public void ProcessesOfOneFileAreOneProgram()
    {
        var found = ProgramLoads.ByMemory(
            At(
                0,
                One(10, "chrome.exe", memory: 100 * Megabyte),
                One(11, "editor.exe", memory: 250 * Megabyte),
                One(12, "Chrome.exe", memory: 200 * Megabyte)),
            Plain, most: 5);

        found.Select(p => p.Name.ToLowerInvariant()).ShouldBe(["chrome.exe", "editor.exe"]);
        found[0].Value.ShouldBe(300 * Megabyte);

        // The one that takes most first: its file gives the name and the icon.
        found[0].Processes.ShouldBe([12u, 10u]);
    }

    [Fact]
    public void TwoProgramsThatShareAFileNameStayApart()
    {
        ProgramLoads.ByMemory(
            At(0, One(1, "claude.exe", memory: 3), One(2, "claude.exe", memory: 2), One(3, "claude.exe", memory: 2)),
            p => p.Id == 1 ? "Claude" : "Claude Code",
            most: 5)
            .Select(p => (p.Name, p.Value)).ShouldBe([("Claude Code", 4), ("Claude", 3)]);
    }

    [Fact]
    public void AFileThatFallsApartLetsTheNextOneIn()
    {
        // "both.exe" is the first by file; split, its halves are second and third.
        ProgramLoads.ByMemory(
            At(0, One(1, "both.exe", memory: 5), One(2, "both.exe", memory: 4), One(3, "one.exe", memory: 8), One(4, "two.exe", memory: 3)),
            p => p.File + p.Id,
            most: 2)
            .Select(p => p.Name).ShouldBe(["one.exe3", "both.exe1"]);
    }

    [Fact]
    public void NamesAreAskedOnlyOfWhatCanBeShown()
    {
        var asked = new List<string>();

        ProgramLoads.ByMemory(
            At(0, [.. Enumerable.Range(1, 200).Select(i => One((uint)i, $"p{i}.exe", memory: i))]),
            p =>
            {
                asked.Add(p.File);
                return p.File;
            },
            most: 5);

        asked.Count.ShouldBe(5);
    }

    [Fact]
    public void TwoProgramsThatShareTheirFrameworksNameStayApart()
    {
        ProgramLoads.ByMemory(
            At(0, One(1, "notes.exe", memory: 3), One(2, "mail.exe", memory: 2)), _ => "Electron", most: 5)
            .Length.ShouldBe(2);
    }

    [Fact]
    public void AShareIsOfTheWholeProcessorOverTheTimeThatReallyPassed()
    {
        // Three seconds, not the two that were meant, on four processors:
        // twelve seconds of work to be had, and three of them used.
        var found = ProgramLoads.ByProcessor(
            At(10, One(10, "busy.exe", busy: 50 * Second)),
            At(13, One(10, "busy.exe", busy: 53 * Second)),
            processors: 4,
            Plain, most: 5);

        found.ShouldHaveSingleItem().Value.ShouldBe(25, tolerance: 0.001);
    }

    [Fact]
    public void AProgramStartedInBetweenCountsWithAllItHasUsed()
    {
        var found = ProgramLoads.ByProcessor(
            At(0),
            At(1, One(10, "new.exe", busy: Second / 2)),
            processors: 1,
            Plain, most: 5);

        found.ShouldHaveSingleItem().Value.ShouldBe(50, tolerance: 0.001);
    }

    [Fact]
    public void ANumberGivenToAnotherProcessIsNotTheSameProcess()
    {
        // The first number 10 had used an hour; the second has used a tenth of
        // a second, and must not come out at less than nothing.
        var found = ProgramLoads.ByProcessor(
            At(0, One(10, "old.exe", busy: 3600 * Second, started: 1)),
            At(1, One(10, "new.exe", busy: Second / 10, started: 2)),
            processors: 1,
            Plain, most: 5);

        found.ShouldHaveSingleItem().Value.ShouldBe(10, tolerance: 0.001);
    }

    [Fact]
    public void WhatWouldBeWrittenAsZeroIsLeftOut()
    {
        var found = ProgramLoads.ByProcessor(
            At(0),
            At(
                1,
                One(10, "still.exe"),
                One(11, "barely.exe", busy: Second * 4 / 10000),
                One(12, "little.exe", busy: Second * 6 / 10000)),
            processors: 1,
            Plain, most: 5);

        found.Select(p => p.Name).ShouldBe(["little.exe"]);
    }

    [Fact]
    public void ManyProcessesTooSmallToShowAreShownTogether()
    {
        ProcessSample[] tabs = [.. Enumerable.Range(1, 40).Select(i => One((uint)i, "browser.exe", busy: Second * 4 / 10000))];

        ProgramLoads.ByProcessor(At(0), At(1, tabs), processors: 1, Plain, most: 5)
            .ShouldHaveSingleItem().Value.ShouldBe(1.6, tolerance: 0.001);
    }

    [Fact]
    public void TimeNobodyUsedIsNotAProgram() =>
        ProgramLoads.ByProcessor(At(0), At(1, One(0, "", busy: Second)), processors: 1, Plain, most: 5).ShouldBeEmpty();

    [Fact]
    public void OnlyTheFirstFewAreGivenMostFirst() =>
        ProgramLoads.ByMemory(At(0, [.. Enumerable.Range(1, 9).Select(i => One((uint)i, $"p{i}.exe", memory: i))]), Plain, most: 5)
            .Select(p => p.Name).ShouldBe(["p9.exe", "p8.exe", "p7.exe", "p6.exe", "p5.exe"]);

    [Fact]
    public void TwoReadingsAtOneMomentSayNothing() =>
        ProgramLoads.ByProcessor(At(1), At(1, One(1, "a.exe", busy: 1)), processors: 1, Plain, most: 5).ShouldBeEmpty();

    /// <summary>The layout of what Windows answers, held against what .NET knows of this very process.</summary>
    [Fact]
    public void ThisProcessIsReadAsItIs()
    {
        var list = new ProcessList();
        using var me = Process.GetCurrentProcess();
        TimeSpan before = me.TotalProcessorTime;
        ProcessSnapshot read = list.Read().ShouldNotBeNull();
        me.Refresh();

        ProcessSample found = read.All.Single(p => p.Id == (uint)me.Id);

        found.File.ShouldBe(Path.GetFileName(Environment.ProcessPath), StringCompareShould.IgnoreCase);
        DateTime.FromFileTimeUtc(found.Started).ShouldBe(me.StartTime.ToUniversalTime());
        found.Busy.ShouldBeInRange(before.Ticks, me.TotalProcessorTime.Ticks);
        found.Memory.ShouldBeInRange(Megabyte, me.PeakWorkingSet64);

        list.PathOf(found.Id).ShouldBe(Environment.ProcessPath, StringCompareShould.IgnoreCase);
    }

    /// <summary>A service of the system's refuses to be opened, and is there all the same.</summary>
    [Fact]
    public void ProcessesOfTheSystemAreInTheListWithTheirFiles()
    {
        var list = new ProcessList();
        ProcessSample services = list.Read().ShouldNotBeNull().All
            .Single(p => p.File.Equals("services.exe", StringComparison.OrdinalIgnoreCase));

        services.Busy.ShouldBeGreaterThan(0);
        services.Memory.ShouldBeGreaterThan(0);
        list.PathOf(services.Id).ShouldNotBeNull().ShouldEndWith(@"\System32\services.exe", Case.Insensitive);
        list.NameOf(services).ShouldNotBeNullOrWhiteSpace();
    }
}
