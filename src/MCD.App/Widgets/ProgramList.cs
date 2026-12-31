using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Mcd.Interop.Machine;
using Mcd.Interop.Shell;
using Mcd.Interop.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Mcd.App.Widgets;

/// <summary>
/// Under the hour of the processor or the memory: the five programs that take
/// most of it now.
/// </summary>
/// <remarks>
/// <para>
/// Counted only while it is on screen: from the moment the panel is shown to
/// the moment it is put away, every two seconds, and never otherwise. The
/// counting is off the interface thread.
/// </para>
/// <para>
/// The processor's shares are of time, the way Task Manager counts them, while
/// the figure on the bar also weighs how fast the cores are running. So the
/// lines of a processor above its rated speed add up to less than the bar says.
/// </para>
/// <para>
/// There is no way to end a program here, on purpose: a press meant for one
/// line would cost somebody their work in another.
/// </para>
/// </remarks>
public sealed class ProgramList
{
    private const int Most = 5;
    private const double LineHeight = 28;
    private const double IconSize = 16;

    private static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>A share of time needs two looks; the first two are closer together, so there is less to wait.</summary>
    private static readonly TimeSpan First = TimeSpan.FromSeconds(1);

    /// <summary>The programs' icons, by file.</summary>
    private static readonly ConcurrentDictionary<string, IconPixels?> Icons = new(StringComparer.OrdinalIgnoreCase);

    private readonly bool _processor;
    private readonly StackPanel _root = new() { Spacing = 6 };
    private readonly Line[] _lines = [.. Enumerable.Range(0, Most).Select(_ => new Line())];
    private readonly TextBlock _note = new() { FontSize = 12, Opacity = 0.6, Margin = new Thickness(0, 5, 0, 0) };
    private readonly TextBlock _uptime = new() { FontSize = 12, Opacity = 0.8 };

    private CancellationTokenSource? _shown;

    private sealed record Entry(string Name, IconPixels? Icon, double Value, nint Window);

    private ProgramList(bool processor)
    {
        _processor = processor;
        _root.Tag = this;

        _root.Children.Add(new TextBlock
        {
            Text = processor
                ? Loc.Tr("ProgramsProcessor", "Using the processor most")
                : Loc.Tr("ProgramsMemory", "Using the most memory"),
            FontSize = 13,
        });

        // Room for all five from the start: lines come and go every two
        // seconds, and a panel that grew and shrank with them would move under
        // the pointer.
        var lines = new StackPanel();

        foreach (Line line in _lines)
        {
            lines.Children.Add(line.Root);
        }

        _root.Children.Add(new Grid { Height = Most * LineHeight, Children = { lines, _note } });

        if (processor)
        {
            _root.Children.Add(_uptime);
        }

        var manager = new Button
        {
            Content = Loc.Tr("ProgTaskManager", "Task Manager"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        manager.Click += (_, _) => OpenTaskManager();
        _root.Children.Add(manager);

        _root.Loaded += (_, _) =>
        {
            _shown?.Cancel();
            _shown = new CancellationTokenSource();
            Watch(_shown.Token);
        };
        _root.Unloaded += (_, _) => _shown?.Cancel();
    }

    /// <summary>
    /// The list for a gauge's reading, or null for the readings that have none:
    /// what a program takes of the graphics or the network, Windows does not
    /// say honestly.
    /// </summary>
    public static FrameworkElement? For(string reading) =>

        // A recording must not show what runs on the machine it was made on.
        Mcd.Interop.Demo.On ? null : reading switch
        {
            "cpu" => new ProgramList(processor: true)._root,
            "ram" => new ProgramList(processor: false)._root,
            _ => null,
        };

    /// <summary>Whether a panel opened from the bar has a list of programs in it.</summary>
    public static bool In(UIElement panel) =>
        panel is Panel { Children: var parts } && parts.Any(p => p is FrameworkElement { Tag: ProgramList });

    private async void Watch(CancellationToken gone)
    {
        var reader = new ProcessList();
        ProcessSnapshot? before = null;

        _note.Text = Loc.Tr("ProgramsCounting", "Counting…");

        try
        {
            // A bar rebuilt under its open panel takes the panel with it
            // without a word; the root is what tells.
            while (_root.XamlRoot is not null)
            {
                (ProcessSnapshot? now, List<Entry>? found) = await Task.Run(() => Look(reader, before), gone);

                gone.ThrowIfCancellationRequested();
                Show(now, found);

                await Task.Delay(found is null ? First : Every, gone);
                before = now;
            }
        }
        catch (OperationCanceledException)
        {
            // Put away.
        }
    }

    /// <summary>One look at the machine. No entries at all while a share of time has only one look to go by.</summary>
    private (ProcessSnapshot? Now, List<Entry>? Found) Look(ProcessList reader, ProcessSnapshot? before)
    {
        ProcessSnapshot? now = reader.Read();

        if (now is null || (_processor && before is null))
        {
            return (now, null);
        }

        var programs = _processor
            ? ProgramLoads.ByProcessor(before!, now, Cores.Here.All.Length, reader.NameOf, Most)
            : ProgramLoads.ByMemory(now, reader.NameOf, Most);

        List<(nint Window, uint Process)> windows = ProgramWindows.Open();

        return (now,
        [
            .. programs.Select(p => new Entry(
                p.Name,

                // The system itself has no file, and so no picture either.
                reader.PathOf(p.Processes[0]) is { } path ? Icons.GetOrAdd(path, ShellIcon.For) : null,
                p.Value,
                windows.FirstOrDefault(w => p.Processes.Contains(w.Process)).Window)),
        ]);
    }

    private void Show(ProcessSnapshot? now, List<Entry>? found)
    {
        if (now is null)
        {
            _note.Text = Loc.Tr("HistoryNothing", "No data yet.");
        }
        else if (found is not null)
        {
            _note.Text = found.Count == 0 ? Loc.Tr("ProgramsIdle", "Nothing is using the processor.") : string.Empty;
        }

        for (int i = 0; i < Most; i++)
        {
            _lines[i].Show(found?.ElementAtOrDefault(i), _processor);
        }

        _uptime.Text = string.Format(
            CultureInfo.CurrentCulture,
            Loc.Tr("Uptime", "Computer running: {0}"),
            Lasted(TimeSpan.FromMilliseconds(Environment.TickCount64)));
    }

    private static string Lasted(TimeSpan time) => time switch
    {
        { TotalDays: >= 1 } => string.Format(
            CultureInfo.CurrentCulture, Loc.Tr("UptimeDays", "{0} d {1} h"), time.Days, time.Hours),
        { TotalHours: >= 1 } => string.Format(
            CultureInfo.CurrentCulture, Loc.Tr("AwakeHours", "{0} h {1} min"), time.Hours, time.Minutes),
        _ => string.Format(CultureInfo.CurrentCulture, Loc.Tr("AwakeMinutes", "{0} min"), time.Minutes),
    };

    private static void OpenTaskManager()
    {
        try
        {
            Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // Windows asked for a yes and got a no, or the administrator has
            // switched it off: Windows has said so itself.
        }

        Dock.FlyoutDismissal.CloseAll();
    }

    /// <summary>One line: the icon, the name, the figure. Kept, and told what to say each time.</summary>
    private sealed class Line
    {
        private readonly Image _icon = new() { Width = IconSize, Height = IconSize };
        private readonly TextBlock _name = new()
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly TextBlock _figure = new()
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private IconPixels? _drawn;
        private nint _window;

        public Line()
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconSize) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_name, 1);
            Grid.SetColumn(_figure, 2);
            row.Children.Add(_icon);
            row.Children.Add(_name);
            row.Children.Add(_figure);

            // Out by its own padding, so that the text stands in line with
            // everything above and only the light under the pointer is wider.
            Root = new Button
            {
                Content = row,
                Height = LineHeight,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(-6, 0, -6, 0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed,
            };

            Root.Click += (_, _) =>
            {
                nint window = _window;

                // Not on this thread: a program that loads the machine may well
                // have stopped answering, and moving its window waits for it.
                Task.Run(() => WindowFrame.BringToFront(window));
                Dock.FlyoutDismissal.CloseAll();
            };
        }

        public Button Root { get; }

        public void Show(Entry? entry, bool processor)
        {
            Root.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;

            if (entry is null)
            {
                return;
            }

            _name.Text = entry.Name;
            _figure.Text = processor
                ? entry.Value.ToString("0.0", CultureInfo.InvariantCulture) + "\u00A0%"
                : Readable.Size(entry.Value).Replace(' ', '\u00A0');
            AutomationProperties.SetName(Root, $"{_name.Text}, {_figure.Text}");

            // A program without a window has nothing to bring forward, and its
            // line does not answer the pointer as if it had.
            _window = entry.Window;
            Root.IsHitTestVisible = Root.IsTabStop = _window != 0;

            if (!ReferenceEquals(_drawn, entry.Icon))
            {
                _drawn = entry.Icon;
                _icon.Source = _drawn is null ? null : Picture(_drawn);
            }
        }

        private static WriteableBitmap Picture(IconPixels pixels)
        {
            var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);

            using (Stream target = bitmap.PixelBuffer.AsStream())
            {
                target.Write(pixels.Bgra, 0, pixels.Bgra.Length);
            }

            bitmap.Invalidate();
            return bitmap;
        }
    }
}
