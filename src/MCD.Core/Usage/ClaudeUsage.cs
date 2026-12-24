using System.Collections.Immutable;
using System.Text.Json;

namespace Mcd.Core.Usage;

/// <summary>How much of a limit was used, at one check.</summary>
public readonly record struct ClaudeReading(DateTimeOffset At, double Used);

/// <summary>One limit of a Claude plan, as of the last check.</summary>
/// <param name="Id">The file's own name for it: one of the constants of <see cref="ClaudeUsage"/>.</param>
/// <param name="Used">Per cent used at the last check.</param>
/// <param name="Renews">
/// When it starts again from nothing: for the five hours the latest that can
/// be, for a week the hour it does. Null when the readings do not say.
/// </param>
/// <param name="Until">From this moment on the last check says nothing: the limit has renewed since, or may have.</param>
/// <param name="History">Every reading there is, oldest first.</param>
public sealed record ClaudeLimit(
    string Id,
    double Used,
    DateTimeOffset? Renews,
    DateTimeOffset Until,
    ImmutableArray<ClaudeReading> History)
{
    /// <summary>Per cent used, or null once nobody can say.</summary>
    public double? UsedAt(DateTimeOffset now) => now < Until ? Used : null;
}

/// <summary>
/// The limits of a Claude plan, from the file the Claude app keeps on this
/// computer.
/// </summary>
/// <remarks>
/// <para>
/// The app asks for them every quarter of an hour while it is open and keeps a
/// month of percentages. It does not write down when a limit renews; that is
/// worked out here from the readings, and left out where they do not say. The
/// file is the app's own business and may change with any update of the app: a
/// version not known here is no data, never a guess.
/// </para>
/// <para>
/// How a renewal is found follows Vorssaint's AgentClaudeAppUsage.swift
/// (https://github.com/vorssaint/vorssaint-utils), copyright 2026 Vorssaint,
/// GPL-3.0-or-later.
/// </para>
/// </remarks>
public sealed record ClaudeUsage(DateTimeOffset CheckedAt, ImmutableArray<ClaudeLimit> Limits)
{
    /// <summary>The five hours that begin with a first message.</summary>
    public const string Session = "fh";

    public const string Week = "sd";

    /// <summary>A week of one model alone, on the plans that count it.</summary>
    public const string Opus = "so";
    public const string Sonnet = "sn";

    private static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);
    private static readonly TimeSpan SevenDays = TimeSpan.FromDays(7);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>Reads the file, or null when it is not one this knows.</summary>
    /// <exception cref="JsonException">The file is not whole: the app may be writing it.</exception>
    public static ClaudeUsage? Read(ReadOnlyMemory<byte> json, DateTimeOffset now)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        double? version = Number(root, "version");

        if (version is not (1 or 2)
            || !root.TryGetProperty("samples", out JsonElement samples)
            || samples.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var read = new List<(DateTimeOffset At, string? Org, JsonElement Used)>();

        foreach (JsonElement sample in samples.EnumerateArray())
        {
            // A clock that was wrong for a while leaves readings from the
            // future, and the newest of them would stand for good.
            if (Number(sample, "t") is not { } at || at <= 0 || at > now.AddMinutes(5).ToUnixTimeMilliseconds())
            {
                continue;
            }

            string? org = sample.TryGetProperty("org", out JsonElement o) && o.ValueKind == JsonValueKind.String
                ? o.GetString()
                : null;

            // The first version kept the percentages beside the time.
            JsonElement used = version is 1 ? sample : sample.TryGetProperty("u", out JsonElement u) ? u : default;

            read.Add((DateTimeOffset.FromUnixTimeMilliseconds((long)at), org, used));
        }

        if (read.Count == 0)
        {
            return null;
        }

        read.Sort((a, b) => a.At.CompareTo(b.At));

        // Only the account signed in now: another one's limits are not its.
        (DateTimeOffset checkedAt, string? account, JsonElement latest) = read[^1];
        ImmutableArray<ClaudeLimit>.Builder limits = ImmutableArray.CreateBuilder<ClaudeLimit>();

        foreach (string id in new[] { Session, Week, Opus, Sonnet })
        {
            if (Number(latest, id) is null)
            {
                continue;
            }

            ImmutableArray<ClaudeReading> history =
            [
                .. read
                    .Where(r => r.Org == account)
                    .Select(r => (r.At, Used: Number(r.Used, id)))
                    .Where(r => r.Used is not null)
                    .Select(r => new ClaudeReading(r.At, Math.Clamp(r.Used!.Value, 0, 100))),
            ];

            DateTimeOffset? renews = id == Session ? SessionEnd(history) : WeekEnd(history);

            limits.Add(new ClaudeLimit(
                id,
                history[^1].Used,
                renews,
                renews ?? checkedAt + (id == Session ? FiveHours : TimeSpan.FromDays(1)),
                history));
        }

        return limits.Count > 0 ? new ClaudeUsage(checkedAt, limits.ToImmutable()) : null;
    }

    private static double? Number(JsonElement from, string name) =>
        from.ValueKind == JsonValueKind.Object
        && from.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    /// <summary>
    /// The latest the five hours can end: five hours after the first reading
    /// that saw them begun.
    /// </summary>
    /// <remarks>
    /// The percentages are whole, so a session begun with small messages reads
    /// 0 for a while - most of an hour has been seen - and ends that much
    /// before this. Later than this it cannot end.
    /// </remarks>
    private static DateTimeOffset? SessionEnd(ImmutableArray<ClaudeReading> history)
    {
        int first = history.Length - 1;

        if (history[first].Used == 0)
        {
            return null;
        }

        // Back through the readings above zero. A drop is a renewal too: work
        // that goes on across one never reads zero.
        while (first > 0
            && history[first - 1].Used > 0
            && history[first - 1].Used <= history[first].Used + 1
            && history[first].At - history[first - 1].At < FiveHours)
        {
            first--;
        }

        DateTimeOffset end = history[first].At + FiveHours;

        // Longer than one session, so a renewal went by unseen in there: a
        // session that used next to nothing, and one that began at a run.
        return end > history[^1].At ? end : null;
    }

    /// <summary>
    /// When the week renews next: seven days apart, on a schedule its own
    /// drops give away.
    /// </summary>
    /// <remarks>
    /// Anthropic also empties the limits now and then in the middle of a week,
    /// and that does not move the schedule. So a drop counts only when another
    /// one, whole weeks away from it, agrees.
    /// </remarks>
    private static DateTimeOffset? WeekEnd(ImmutableArray<ClaudeReading> history)
    {
        List<Drop> drops =
        [
            .. history.Zip(history.Skip(1))
                .Where(pair => pair.Second.Used + 1 < pair.First.Used)
                .Select(pair => new Drop(pair.First.At, pair.Second.At)),
        ];

        for (int i = drops.Count - 1; i >= 0; i--)
        {
            Drop drop = drops[i];
            Drop[] agreed = [.. drops.Select(drop.Agreed).OfType<Drop>()];

            if (agreed.Length == 0)
            {
                continue;
            }

            // Within what all of them allow; if they do not allow the same, the newest speaks.
            DateTimeOffset moment = (agreed.Aggregate((Drop?)drop, (left, next) => left?.Shared(next)) ?? agreed[^1]).Moment;

            if (Missed(moment, history, drops))
            {
                return null;
            }

            while (moment <= history[^1].At)
            {
                moment += SevenDays;
            }

            return moment;
        }

        return null;
    }

    /// <summary>
    /// Whether the schedule put a renewal where the readings plainly show
    /// none, as after a change of plan: there was enough used for one to show,
    /// and within an hour on both sides nothing dropped.
    /// </summary>
    private static bool Missed(DateTimeOffset moment, ImmutableArray<ClaudeReading> history, List<Drop> drops)
    {
        for (moment += SevenDays; moment <= history[^1].At; moment += SevenDays)
        {
            DateTimeOffset from = moment - Hour, to = moment + Hour;
            ClaudeReading before = history.LastOrDefault(r => r.At >= from && r.At < moment);
            ClaudeReading after = history.FirstOrDefault(r => r.At > moment && r.At <= to);

            if (before.Used >= 10 && after.Used + 1 >= before.Used && !drops.Any(d => d.By >= from && d.After <= to))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A renewal seen from both sides: after the reading that still had the old figure, by the one that had the new.</summary>
    private readonly record struct Drop(DateTimeOffset After, DateTimeOffset By)
    {
        /// <summary>Limits renew on the hour, where there is one in between.</summary>
        public DateTimeOffset Moment
        {
            get
            {
                var hour = new DateTimeOffset((After.UtcTicks / TimeSpan.TicksPerHour + 1) * TimeSpan.TicksPerHour, TimeSpan.Zero);
                return hour <= By ? hour : By;
            }
        }

        public Drop? Shared(Drop other)
        {
            var both = new Drop(After > other.After ? After : other.After, By < other.By ? By : other.By);
            return both.After < both.By ? both : null;
        }

        /// <summary>
        /// Where this renewal lies if the other one, whole weeks away, is of
        /// the same schedule; null when it cannot be. A drop first seen after a
        /// day without readings would agree with almost anything.
        /// </summary>
        public Drop? Agreed(Drop other)
        {
            double weeks = Math.Round((Moment - other.Moment) / SevenDays);

            return weeks == 0 || By - After >= TimeSpan.FromDays(1) || other.By - other.After >= TimeSpan.FromDays(1)
                ? null
                : Shared(new Drop(other.After + (weeks * SevenDays), other.By + (weeks * SevenDays)));
        }
    }
}
