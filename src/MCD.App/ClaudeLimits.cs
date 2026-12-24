using System.Collections.Immutable;
using System.Text.Json;
using Mcd.Core.Usage;
using Mcd.Sensors.Contracts;
using Microsoft.Extensions.Logging;

namespace Mcd.App;

/// <summary>
/// The limits of the Claude plan as last checked, shared by the widgets on
/// every bar and by the notice.
/// </summary>
/// <remarks>
/// Read from the file the Claude app keeps on this computer, and only while a
/// bar has the widget: see <see cref="LimitWatch"/>. Claude itself is asked
/// nothing, and nothing goes anywhere.
/// </remarks>
internal static class ClaudeLimits
{
    /// <summary>Two of the app's checks missed: the figures are shown as old ones.</summary>
    public static readonly TimeSpan Old = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Where the file can be: in the roaming folder, or in the app's own
    /// package, where Windows puts what a packaged program writes there.
    /// MCD_CLAUDE_USAGE names another one, for checking the widget; a
    /// recording reads that one or none, never the owner's figures.
    /// </summary>
    private static readonly string[] Places =
        Environment.GetEnvironmentVariable("MCD_CLAUDE_USAGE") is { Length: > 0 } other ? [other]
        : Mcd.Interop.Demo.On ? []
        :
        [
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Claude\plan-usage-history.json"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude\plan-usage-history.json"),
        ];

    private static DateTime _written;

    /// <summary>Whether the Claude app has kept a file here at all.</summary>
    public static bool Here => Places.Any(File.Exists);

    /// <summary>What the file says, or null while there is none this program can read.</summary>
    public static ClaudeUsage? Now { get; private set; }

    /// <summary>The same as readings, for the figures on the bar.</summary>
    public static SensorSnapshot Readings { get; private set; } = SensorSnapshot.Empty;

    /// <summary>The reading of one limit: what is used of it, or what is left.</summary>
    public static SensorKey Key(string limit, bool left) =>
        SensorKey.Make("claude", "plan", SensorKind.Load, left ? limit + "-left" : limit);

    /// <summary>Reads the file again if it has changed, and ages what was read before.</summary>
    public static void Look(ILogger log)
    {
        try
        {
            FileInfo? file = Places.Select(p => new FileInfo(p)).Where(f => f.Exists).MaxBy(f => f.LastWriteTimeUtc);

            if (file is not null && file.LastWriteTimeUtc != _written)
            {
                DateTime written = file.LastWriteTimeUtc;

                // Shared with everything: this must never be why Claude could
                // not write its own file.
                using var stream = new FileStream(
                    file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] json = new byte[stream.Length];
                stream.ReadExactly(json);

                Now = ClaudeUsage.Read(json, DateTimeOffset.UtcNow);
                _written = written;

                if (Now is null)
                {
                    log.LogWarning("claude.usage is empty or in a form this version does not know");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Being written this very moment. What was read before stands.
            log.LogDebug(e, "claude.usage could not be read");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        ImmutableDictionary<SensorKey, SensorReading>.Builder readings =
            ImmutableDictionary.CreateBuilder<SensorKey, SensorReading>();

        foreach (ClaudeLimit limit in Now?.Limits ?? [])
        {
            if (limit.UsedAt(now) is { } used)
            {
                Quality quality = now - Now!.CheckedAt > Old ? Quality.Stale : Quality.Fresh;

                readings[Key(limit.Id, left: false)] = new SensorReading(used, quality);
                readings[Key(limit.Id, left: true)] = new SensorReading(100 - used, quality);
            }
        }

        Readings = SensorSnapshot.Empty with { Readings = readings.ToImmutable(), TakenAt = now };
    }
}
