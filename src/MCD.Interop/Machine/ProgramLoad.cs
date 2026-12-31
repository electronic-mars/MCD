using System.Collections.Immutable;
using System.Diagnostics;

namespace Mcd.Interop.Machine;

/// <summary>What one program takes, all of its processes together.</summary>
/// <param name="Name">What it is called.</param>
/// <param name="Value">Per cent of the whole processor, or bytes of memory.</param>
/// <param name="Processes">Its processes, the one that takes most first.</param>
public sealed record ProgramLoad(string Name, double Value, ImmutableArray<uint> Processes);

/// <summary>
/// Which programs load the machine most.
/// </summary>
/// <remarks>
/// A program is a file and the name it gives itself: a browser is forty
/// processes of one file, and forty lines of one per cent would hide the one
/// line of forty. The file alone will not do, because two programs can share
/// one - an assistant's window and its command line are both "claude.exe" - and
/// the name alone will not either, because many leave the one their framework
/// came with.
/// </remarks>
public static class ProgramLoads
{
    /// <summary>
    /// The least a share of the processor may be to be shown: anything smaller
    /// is written "0 %", which is a line with nothing to say.
    /// </summary>
    public const double LeastPercent = 0.05;

    /// <summary>Memory now, most first.</summary>
    public static ImmutableArray<ProgramLoad> ByMemory(
        ProcessSnapshot now, Func<ProcessSample, string> name, int most) =>
        Rank(now.All.Select(p => (p, (double)p.Memory)), name, least: 1, most);

    /// <summary>
    /// The share of the whole processor each program had between two moments,
    /// most first.
    /// </summary>
    /// <param name="processors">How many logical processors make the whole.</param>
    /// <remarks>
    /// Over the time that really passed between the two, not the time that was
    /// meant to: a machine busy enough to be looked at is one whose timers are late.
    /// </remarks>
    public static ImmutableArray<ProgramLoad> ByProcessor(
        ProcessSnapshot before, ProcessSnapshot now, int processors, Func<ProcessSample, string> name, int most)
    {
        double whole = Stopwatch.GetElapsedTime(before.At, now.At).Ticks * (double)processors;

        if (whole <= 0)
        {
            return [];
        }

        Dictionary<(uint, long), long> then = before.All.ToDictionary(p => (p.Id, p.Started), p => p.Busy);

        // A process the earlier list does not have started after it, so all
        // the time it has ever used falls between the two.
        return Rank(
            now.All.Select(p => (p, (p.Busy - then.GetValueOrDefault((p.Id, p.Started))) * 100 / whole)),
            name,
            LeastPercent,
            most);
    }

    /// <remarks>
    /// By file first, and names are asked only of the files that can still make
    /// the list. A name is read out of the program's file: for every process of
    /// the machine that took two seconds, with the antivirus looking over each
    /// file - and the antivirus then stood first in the list.
    /// </remarks>
    private static ImmutableArray<ProgramLoad> Rank(
        IEnumerable<(ProcessSample Process, double Value)> all,
        Func<ProcessSample, string> name,
        double least,
        int most)
    {
        // Number 0 is not a program: it is the time nobody used.
        var files = all
            .Where(p => p.Process.Id != 0)
            .GroupBy(p => p.Process.File, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Value: g.Sum(p => p.Value), Processes: g.OrderByDescending(p => p.Value).ToList()))
            .Where(f => f.Value >= least)
            .OrderByDescending(f => f.Value);

        List<ProgramLoad> found = [];

        foreach (var file in files)
        {
            // A program never takes more than its whole file does, so nothing
            // from here on can come before the last one kept.
            if (found.Count == most && found[^1].Value >= file.Value)
            {
                break;
            }

            found =
            [
                .. found
                    .Concat(file.Processes
                        .GroupBy(p => name(p.Process))
                        .Select(g => new ProgramLoad(
                            g.Key, g.Sum(p => p.Value), [.. g.Select(p => p.Process.Id)])))
                    .Where(p => p.Value >= least)
                    .OrderByDescending(p => p.Value)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(most),
            ];
        }

        return [.. found];
    }
}
