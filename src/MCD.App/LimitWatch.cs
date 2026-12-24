using System.Globalization;
using Mcd.App.Widgets;
using Mcd.Core.Settings;
using Mcd.Core.Usage;
using Mcd.Sensors;
using Microsoft.Extensions.Logging;

namespace Mcd.App;

/// <summary>
/// Looks at the Claude limits while a bar has the widget for them, and says so
/// once when one of them nears its end.
/// </summary>
/// <remarks>
/// <para>
/// Not left to the widget itself: it is told the time only while its bar is on
/// screen, and the notice is for when somebody is looking at something else.
/// </para>
/// <para>
/// One notification per limit until it renews. A limit already past the level
/// when the program starts was told about before, or is there to be seen in
/// red on the bar.
/// </para>
/// </remarks>
internal sealed class LimitWatch
{
    private const int Every = 30_000;

    /// <summary>Per cent below the level at which the next crossing is news again.</summary>
    private const double Cleared = 5;

    private readonly ILogger _log;
    private readonly SettingsService _settings;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _ui;
    private readonly HashSet<string> _told = [];
    private bool _begun;
    private long _next;

    public LimitWatch(ILogger log, SettingsService settings, SensorHub hub, Microsoft.UI.Dispatching.DispatcherQueue ui)
    {
        _log = log;
        _settings = settings;
        _ui = ui;

        hub.Updated += (_, _) => Beat();
    }

    /// <summary>The settings of every such widget on a bar.</summary>
    private IEnumerable<WidgetConfig> Widgets =>
        _settings.Current.Monitors.Where(m => m.Enabled).SelectMany(m => m.Widgets).Where(w => w.TypeId == ClaudeWidget.Type);

    private void Beat()
    {
        if (Environment.TickCount64 < Volatile.Read(ref _next) || !Widgets.Any())
        {
            return;
        }

        // One look at a time, and not on the hub's thread: the roaming folder
        // may be on a network, and every reading on the bar would wait for it.
        Volatile.Write(ref _next, long.MaxValue);

        _ = Task.Run(() =>
        {
            ClaudeLimits.Look(_log);
            Volatile.Write(ref _next, Environment.TickCount64 + Every);
            _ui.TryEnqueue(Tell);
        });
    }

    private void Tell()
    {
        if (ClaudeLimits.Now is not { } usage)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.Now;

        foreach (ClaudeLimit limit in usage.Limits)
        {
            int? level = Widgets
                .Where(w => ClaudeWidget.Notifies(w.Config) && ClaudeWidget.Shows(w.Config, limit.Id))
                .Min(w => (int?)ClaudeWidget.Critical(w.Config));

            if (level is null || limit.UsedAt(now) is not { } used || used < level - Cleared)
            {
                _told.Remove(limit.Id);
            }
            else if (used >= level && _told.Add(limit.Id) && _begun)
            {
                _log.LogInformation("claude.told {Limit}", limit.Id);

                Notices.Show(
                    "claude-" + limit.Id,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Loc.Tr("ClaudeNotice", "Claude · {0}: {1:0} % used"),
                        ClaudeWidget.NameOf(limit.Id),
                        used),
                    ClaudeWidget.Renewal(limit, now));
            }
        }

        _begun = true;
    }
}
