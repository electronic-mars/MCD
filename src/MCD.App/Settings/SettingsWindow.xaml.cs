using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Mcd.App.Dock;
using Mcd.App.Widgets;
using Mcd.Core.Infrastructure;
using Mcd.Core.Monitors;
using Mcd.Core.Settings;
using Mcd.Sensors;
using Mcd.Sensors.Contracts;
using Mcd.Sensors.Host;
using Mcd.Sensors.Providers;
using Microsoft.Extensions.Logging;
using Mcd.Interop.AppBar;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Mcd.Interop.Display;
using Mcd.Interop.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.Win32.Foundation;

namespace Mcd.App.Settings;

/// <summary>
/// The program's only ordinary window.
/// </summary>
/// <remarks>
/// It opens from a right-click on an empty part of a dock, and from starting the
/// program again while it is already running. There is deliberately no icon in
/// the notification area: a program whose whole purpose is a bar of visible
/// controls should not hide its own controls behind a chevron in someone else's
/// bar.
/// </remarks>
public sealed partial class SettingsWindow : Window
{
    private readonly ILogger _log;
    private readonly SettingsService _settings;
    private readonly DockWindowManager _docks;
    private readonly SensorHub _sensors;
    private readonly Mcd.Sensors.Host.HostClient _host;
    private readonly Action _onExit;
    /// <summary>The widget the bar sent here to be set up.</summary>
    private string? _selectedId;
    private WidgetViewModel? _inspected;

    /// <summary>The dock being edited, by its monitor's stable id.</summary>
    private string? _editing;

    /// <summary>True while controls are being filled in, so their events mean nothing.</summary>
    private bool _filling;

    /// <summary>
    /// Layouts as they were before each change, most recent first.
    /// </summary>
    /// <remarks>
    /// There is no Save button and nothing to discard: what the settings say and
    /// what the bar does are never allowed to differ. This is what makes that
    /// safe - a mistake is one keystroke back rather than a form to abandon.
    /// </remarks>
    /// <remarks>
    /// A list used as a stack, because a stack cannot drop its oldest entry
    /// and this one has to. What was here before capped nothing: TrimExcess
    /// reduces capacity, not count, so the "no more than twenty-five" the
    /// comment promised was twenty-five hundred if somebody worked that long.
    /// </remarks>
    private readonly ObservableCollection<SensorRow> _readings = [];
    private readonly DispatcherQueueTimer _refresh;

    public SettingsWindow(
        ILogger log,
        SettingsService settings,
        DockWindowManager docks,
        SensorHub sensors,
        Mcd.Sensors.Host.HostClient host,
        Action onExit)
    {

        _log = log;
        _settings = settings;
        _docks = docks;
        _sensors = sensors;
        _host = host;
        _onExit = onExit;

        InitializeComponent();
        Pages.ViewChanged += (_, _) => _follow?.Invoke();

        SystemBackdrop = null;

        // The Braun body, painted from code: a ThemeResource on the root
        // element cannot see the root's own dictionary during the parse.
        PaintBody();
        Root.ActualThemeChanged += (_, _) => Repaint();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        // The taskbar's own theme picks which of the two drawings the window wears.
        AppWindow.SetIcon(Path.Combine(
            AppContext.BaseDirectory, "Assets", TaskbarIsLight() ? "icon-light.ico" : "icon.ico"));

        SizeAndCentre(screen: null);

        // Moved to a screen of another scale: the floor and the ceiling are
        // in pixels, and are set again for it (see Limit).
        Root.Loaded += (_, _) =>
        {
            double seen = Root.XamlRoot.RasterizationScale;

            Root.XamlRoot.Changed += (root, _) =>
            {
                if (root.RasterizationScale != seen)
                {
                    seen = root.RasterizationScale;
                    Limit(seen, Displays.BoundsFor(WinRT.Interop.WindowNative.GetWindowHandle(this)));
                }
            };
        };

        SensorList.ItemsSource = _readings;
        BuildSensorTools();
        _version = string.Format(
            CultureInfo.CurrentCulture, Loc.Tr("VersionFormat", "Version {0}"), AppInfo.Version);


        // Only while the sensors page is on screen. A window sitting behind
        // everything else has no business waking the machine once a second.
        _refresh = DispatcherQueue.CreateTimer();
        _refresh.Interval = TimeSpan.FromSeconds(1);
        _refresh.Tick += (_, _) => Tick();
        Closed += (_, _) => _refresh.Stop();
        Closed += (_, _) => _picture?.Dispose();
        Closed += (_, _) =>
        {
            _gone = true;
            _toast?.Stop();
            _flash?.Stop();
        };

        _toast = DispatcherQueue.CreateTimer();
        _toast.Interval = TimeSpan.FromSeconds(5);
        _toast.IsRepeating = false;
        _toast.Tick += (_, _) => Toast.Visibility = Visibility.Collapsed;

        _flash = DispatcherQueue.CreateTimer();
        _flash.Interval = TimeSpan.FromMilliseconds(1600);
        _flash.IsRepeating = false;
        _flash.Tick += (_, _) => _docks.Point(string.Empty, null);

        // What happens on a bar is a change to the same settings this window
        // is showing, and until now the window never heard about it: the chip
        // counts, the undo label and the chosen widget all went stale the
        // moment somebody dragged something. Worse, a widget dragged off a
        // bar - the way the bar's own help text tells people to remove one -
        // could not be undone from anywhere.
        _seen = _settings.Current;
        _settings.Changed += OnSettingsChanged;
        Closed += (_, _) => _settings.Changed -= OnSettingsChanged;

        // A program Windows would not move, or a profile it would not take,
        // is said on the page while the page is open.
        if (Mcd.Core.Processor.CpuControl.Current is { } cpu)
        {
            cpu.Changed += OnCpuChanged;
            Closed += (_, _) => cpu.Changed -= OnCpuChanged;
        }

        // A line left round a widget because the window shut while the pointer
        // was over its row would stay there until something else redrew the
        // bar - a mark nobody made and nobody can clear.
        Closed += (_, _) => _docks.Point(string.Empty, null);

        // The switch at the foot of the pane is worded for what it will do.
        BarsShown(_docks.Visible);
        _docks.VisibleChanged += OnBarsVisible;
        Closed += (_, _) => _docks.VisibleChanged -= OnBarsVisible;

        // The undo rows are gone from the pages - they were furniture - but
        // the promise in the hints ("Ctrl+Z brings it back") has to be kept
        // by an actual key.
        var undoKey = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.Z,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };

        undoKey.Invoked += (_, e) =>
        {
            e.Handled = true;
            DoUndo();
        };

        Root.KeyboardAccelerators.Add(undoKey);

        Reload();
        // Their own titles and screen switchers are the widgets page's now.
        foreach (StackPanel part in new[] { PinsSection, PresetsSection })
        {
            part.Children[0].Visibility = Visibility.Collapsed;
            part.Children[1].Visibility = Visibility.Collapsed;
        }

        PinsTabs.Visibility = Visibility.Collapsed;
        PresetsTabs.Visibility = Visibility.Collapsed;

        Nav.SelectedItem = Nav.MenuItems[0];
    }

    private bool _gone;

    /// <summary>
    /// Does something on the next turn, unless the window has closed by then.
    /// </summary>
    /// <remarks>
    /// Touching the pages of a closed window is an access violation inside the
    /// framework, which ends the program with nothing in the log: a bar that
    /// changed just before the window closed did exactly that.
    /// </remarks>
    private bool Soon(Action work, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal) =>
        DispatcherQueue.TryEnqueue(priority, () =>
        {
            if (!_gone)
            {
                work();
            }
        });

    private void OnBarsVisible(object? sender, bool visible) =>
        Soon(() => BarsShown(visible));

    private void BarsShown(bool visible) =>
        HideText.Text = visible
            ? Loc.Tr("BarMenuHideAll", "Hide bars")
            : Loc.Tr("BarsShow", "Show bars");

    /// <summary>The footer switch: hides every bar, or brings them back.</summary>
    private void OnItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if ((args.InvokedItemContainer as NavigationViewItem)?.Tag as string == "hide")
        {
            _docks.Visible = !_docks.Visible;
        }
    }

    /// <summary>The settings as this window last acted on them.</summary>
    private SettingsModel _seen;

    /// <summary>
    /// The last settings this window committed, by identity.
    /// </summary>
    /// <remarks>
    /// A flag raised around the call did not work: the change comes back
    /// through the watcher on the same turn, but the work of looking at it is
    /// put off to the next one, by which time the flag is down again. So every
    /// change made here was written to the undo stack twice - once with its
    /// real name and once as "on the bar" - and the button never emptied,
    /// because undoing also wrote. The model itself is the mark: it is the
    /// same object coming back, whenever it comes back.
    /// </remarks>
    private SettingsModel? _mine;

    /// <summary>
    /// Takes note of a change this window did not make.
    /// </summary>
    /// <remarks>
    /// Which in practice means a bar: a widget moved, dropped or dragged off
    /// on the screen itself. Each of those is a change to one monitor's
    /// layout, so each goes on the undo stack the same way a change made
    /// here would - and then the page is rebuilt, because everything on it
    /// describing that bar is now a sentence about the past.
    /// </remarks>
    private void OnSettingsChanged(object? sender, SettingsModel now)
    {
        if (!Soon(() => Noticed(now)))
        {
            _seen = now;
        }
    }

    private void Noticed(SettingsModel now)
    {
        _seen = now;

        if (ReferenceEquals(now, _mine))
        {
            return;
        }

        ReloadDocks();

        // A change made on the bar itself is announced here too - the bar
        // has no room for a sentence, and this window is open.
        if (_settings.UndoWhat is { } what && !ReferenceEquals(what, _said))
        {
            Say(what);
        }
    }

    /// <summary>
    /// Puts the window in the middle of a given screen, sized for that screen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// AppWindow works in physical pixels. A fixed number gives a window that is
    /// right at 100% and cramped at 125%, which is what the laptop this was
    /// built on runs at.
    /// </para>
    /// <para>
    /// The screen comes from whichever dock was right-clicked. Opening on the
    /// primary monitor when the click happened on the third one means the window
    /// appears somewhere the user is not looking.
    /// </para>
    /// </remarks>
    /// <summary>The narrowest this window is allowed to be, in effective pixels.</summary>
    /// <remarks>
    /// The navigation pane folds to icons below 980 and to a hamburger below
    /// 820; this is under both, so the pane is a single column of icons and
    /// the content still has room for a settings row and its explanation.
    /// </remarks>
    /// <remarks>
    /// <para>
    /// The floor: the pane at its open width, the page's own padding either
    /// side, and enough left for a settings row to keep its words beside its
    /// control. Measured rather than guessed - below this the explanations
    /// start wrapping every other word, which the unattended check looks for.
    /// </para>
    /// <para>
    /// And a ceiling, which matters as much. A settings page is a column of
    /// rows; dragged to two thousand points wide it becomes a column of rows
    /// with a field of empty panel beside it, and dragged short at the same
    /// time it becomes a letterbox. Neither is a window anybody wanted, and
    /// the way to not have them is to not offer them.
    /// </para>
    /// <para>
    /// 920 rather than 820: the narrowest window that still holds three
    /// widget cards a row on the Widgets page. At 820 it fell to two.
    /// </para>
    /// </remarks>
    private const double MinimumWide = 920;

    private const double MinimumTall = 660;

    private const double MaximumWide = 1500;

    private const double MaximumTall = 1200;

    /// <summary>
    /// Room left round the window on a screen that has none to spare.
    /// </summary>
    /// <remarks>
    /// Enough for the taskbar and for the window's own shadow, so that the
    /// bar this window is meant to be dragged onto is still reachable behind
    /// it. The screen rectangle is the whole display rather than the working
    /// area, because that is what the monitor list hands over.
    /// </remarks>
    private const double Spare = 80;

    /// <summary>
    /// Sets the floor and the ceiling of the window's size for a screen of this
    /// scale and size, and says what they came to in points.
    /// </summary>
    /// <remarks>
    /// In the physical pixels AppWindow works in, so they are set again when
    /// the window moves to a screen of another scale: a floor of 820 points
    /// set on a 125 % screen is 1025 pixels, and taken along to a 100 % screen
    /// it held the window at 1025 points there.
    /// </remarks>
    private (double Widest, double Tallest) Limit(double scale, RECT bounds)
    {
        // What the screen has, in the same units the sizes are written in.
        // Without this the window asked for 780 points of height whatever it
        // was opening on: on a 1920 by 1080 screen at 150 per cent that is a
        // window taller than the display it is centred on, with its foot off
        // the bottom - and the bar it is meant to be dragged onto underneath
        // it. The commonest laptop screen there is.
        double roomWide = (bounds.right - bounds.left) / scale;
        double roomTall = (bounds.bottom - bounds.top) / scale;

        double widest = Math.Max(MinimumWide, Math.Min(MaximumWide, roomWide - Spare));
        double tallest = Math.Max(MinimumTall, Math.Min(MaximumTall, roomTall - Spare));

        // A floor under the window. Without one the pane keeps its width
        // while the content column is squeezed to nothing, and an explanation
        // ends up set one word to a line - which is not a thing to notice in
        // a screenshot, it is a thing the window should refuse to do.
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth =
                (int)Math.Round(Math.Min(MinimumWide, widest) * scale);

            presenter.PreferredMinimumHeight =
                (int)Math.Round(Math.Min(MinimumTall, tallest) * scale);

            presenter.PreferredMaximumWidth = (int)Math.Round(widest * scale);
            presenter.PreferredMaximumHeight = (int)Math.Round(tallest * scale);

            // No maximize - not on the caption button and not on a double
            // click of the title bar. The window sizes itself to its content;
            // stretched over a whole display it is mostly margin, and the
            // gesture was being made by accident.
            presenter.IsMaximizable = false;
        }

        return (widest, tallest);
    }

    public void SizeAndCentre(MonitorInfo? screen)
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        double scale = screen?.Scale ?? WindowFrame.GetScale(hwnd);
        RECT bounds = screen?.Bounds ?? Displays.BoundsFor(hwnd);

        (double widest, double tallest) = Limit(scale, bounds);

        var size = new Windows.Graphics.SizeInt32(
            (int)Math.Round(Math.Clamp(956, MinimumWide, widest) * scale),
            (int)Math.Round(Math.Clamp(780, MinimumTall, tallest) * scale));

        AppWindow.Resize(size);

        AppWindow.Move(new Windows.Graphics.PointInt32(
            bounds.left + ((bounds.right - bounds.left) - size.Width) / 2,
            bounds.top + ((bounds.bottom - bounds.top) - size.Height) / 2));
    }

    /// <summary>
    /// Turns to the dock the request came from, and to the widget it named.
    /// </summary>
    /// <remarks>
    /// A widget is pointed at on the bar and set up here; without this the
    /// person is left to find it again in a window that opened on whatever it
    /// was last showing.
    /// </remarks>
    public void Show(MonitorInfo screen, string? widgetId)
    {
        _editing = _docks.Plans
            .FirstOrDefault(p => p.Monitor.Identity.Equals(screen.Identity))?.Config.StableId
            ?? _editing;

        _selectedId = widgetId;

        // A widget was pointed at, so the page that has its settings is the
        // page to open: a pinned icon lives on the pins page, everything else
        // on the widgets page. Pointing at bare bar opens the page about the
        // bar.
        bool pin = widgetId is not null
            && _settings.Current.Monitors.FirstOrDefault(m => m.StableId == _editing)
                ?.Widgets.FirstOrDefault(w => w.InstanceId == widgetId)?.TypeId == IconWidget.Type;

        if (widgetId is not null)
        {
            _widgetsPart = pin ? 2 : 1;
        }

        Nav.SelectedItem = widgetId is null
            ? Nav.MenuItems[0]
            : Nav.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(i => (i.Tag as string) == "widgets")
            ?? Nav.MenuItems[1];

        ReloadDocks();

        // And brought into view. A widget pointed at on the bar used to open
        // this window at the top of a page a screen and a half long, with its
        // own settings below the fold - which reads as the wrong window
        // opening, and the second try is another right click on the same
        // widget.
        if (widgetId is not null)
        {
            Soon(() =>
            {
                // Laid out first: whether the settings stand beside the list
                // or under it is known only then.
                Pages.UpdateLayout();
                (_inspectorAt ?? _chosenLine)?.StartBringIntoView(
                    new BringIntoViewOptions { VerticalAlignmentRatio = 0.15 });
            });
        }
    }

    /// <summary>The chosen widget's own settings, to scroll to while they are under the list.</summary>
    private FrameworkElement? _inspectorAt;

    /// <summary>
    /// Opens one page by its tag, for the unattended visual check. A tag
    /// ending in "!" also scrolls to the foot of the page, so the parts below
    /// the window can be photographed too.
    /// </summary>
    public void GoTo(string tag)
    {
        // "widgets@0.5" scrolls halfway: the middle of a long page is where
        // things go wrong unseen, and the top and the foot miss it.
        double? part = tag.Split('@') is [_, var fraction]
            && double.TryParse(fraction, CultureInfo.InvariantCulture, out double f) ? f : null;
        tag = tag.Split('@')[0];

        bool foot = tag.EndsWith('!');
        string wanted = foot ? tag[..^1] : tag;

        // "widgets#1:7" also chooses the seventh widget of the list.
        if (wanted.Split(':') is [var before, var line] && int.TryParse(line, out int nth) && Dock() is { } dock)
        {
            wanted = before;
            _selectedId = InOrder(dock).ElementAtOrDefault(nth - 1)?.InstanceId;
            ShowWidgets();
        }

        // "widgets#2" opens the widgets page at its third part.
        if (wanted.Split('#') is [var page, var which] && int.TryParse(which, out int index))
        {
            _widgetsPart = index;
            wanted = page;
        }

        foreach (object item in Nav.MenuItems)
        {
            if (item is not NavigationViewItem entry || (entry.Tag as string) != wanted)
            {
                continue;
            }

            Nav.SelectedItem = entry;

            // The same page with another part asked for changes no selection,
            // so nothing else would show it.
            ShowParts();

            // After the pages have been laid out, not before: the page just
            // switched to has no extent yet.
            Soon(() =>
            {
                // Laid out first: a page just switched to reports no extent,
                // and a scroll to "half of nothing" stays at the top.
                Pages.UpdateLayout();
                Pages.ChangeView(
                    null,
                    part is { } share ? Pages.ScrollableHeight * share : foot ? Pages.ScrollableHeight : 0,
                    null,
                    disableAnimation: true);
            });

            return;
        }
    }

    /// <summary>
    /// Squeezes the window to the narrowest it allows and reports the
    /// narrowest wrapping text on each page.
    /// </summary>
    /// <remarks>
    /// For the unattended check. A settings page does not fail at a narrow
    /// width, it degrades: the pane keeps its column, the content gets what
    /// is left, and an explanation ends up set one word to a line. Nothing
    /// throws, no test notices, and it is obvious the moment anybody looks.
    /// So the window is made as small as it is allowed to be and the text is
    /// measured - a wrapping line under a hundred points wide is a page that
    /// has collapsed.
    /// </remarks>
    /// <summary>
    /// Makes the window as small as it is allowed to be.
    /// </summary>
    /// <remarks>
    /// Resizing is a request, not a change: the window is laid out again on a
    /// later turn of the message loop. Measuring in the same breath measures
    /// the size it used to be, which is how this check first came back with
    /// comfortable numbers from a window that had not moved.
    /// </remarks>
    public void SqueezeBegin()
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        double scale = WindowFrame.GetScale(hwnd);

        AppWindow.Resize(new Windows.Graphics.SizeInt32(
            (int)Math.Round(MinimumWide * scale), (int)Math.Round(MinimumTall * scale)));
    }

    /// <summary>Reports the narrowest sentence on each page, as it stands now.</summary>
    public double Squeeze()
    {
        double narrowest = double.MaxValue;
        _clipped = 0;

        // Put back afterwards. Something else is photographing these pages by
        // name, from the log; a measuring pass that leaves the window on a
        // different page than the one announced files the photograph under
        // the wrong name, and a picture of the wrong page looks right.
        object? was = Nav.SelectedItem;

        foreach (object item in Nav.MenuItems)
        {
            if (item is not NavigationViewItem entry || entry.Tag is not string tag)
            {
                continue;
            }

            GoTo(tag);
            Pages.UpdateLayout();

            (double width, string text) = Narrowest(Pages);

            // The offending line is named. A number alone says a page is
            // wrong and leaves whoever reads it to go looking; the first
            // words of the text that got squeezed say where.
            _log.LogInformation(
                "selftest.squeezed page={Page} narrowest={Narrowest} window={Window} text={Text}",
                tag,
                Math.Round(width),
                Math.Round(Root.ActualWidth),
                text.Length > 40 ? text[..40] : text);

            narrowest = Math.Min(narrowest, width);

            // A word with its ends cut off is a different fault from a
            // paragraph squeezed thin, and the measure that catches one is
            // blind to the other. "Полупрозрачный" sat in a key too narrow to
            // hold it for a whole release, through every check there was,
            // because nothing here ever asked whether a word fitted its box.
            (double over, string cut) = Cut(Pages);

            if (over > Tolerance)
            {
                _log.LogWarning(
                    "selftest.clipped page={Page} over={Over} text={Text}",
                    tag,
                    Math.Round(over),
                    cut);

                _clipped = Math.Max(_clipped, over);
            }
        }

        _log.LogInformation("selftest.clipped worst={Worst}", Math.Round(_clipped));

        Nav.SelectedItem = was;
        Pages.UpdateLayout();

        return narrowest;
    }

    /// <summary>
    /// A point and a half, which is rounding rather than clipping.
    /// </summary>
    /// <remarks>
    /// Text is laid out in whole pixels at the screen's scale and measured in
    /// points; the difference is under a point, and a word losing a letter is
    /// over ten. There is no useful fault between the two.
    /// </remarks>
    private const double Tolerance = 1.5;

    private double _clipped;

    /// <summary>
    /// The worst-cut line of text anywhere under this element, and by how much.
    /// </summary>
    /// <remarks>
    /// Only text that neither wraps nor trims: those two have somewhere to put
    /// what will not fit, and are doing what they were told. Anything else with
    /// more text than box is losing letters off both ends, which reads as a
    /// shorter word rather than as a fault - nobody widens a window over a word
    /// that looks like a word.
    /// </remarks>
    private static (double Over, string Text) Cut(DependencyObject root)
    {
        (double Over, string Text) worst = (0, string.Empty);

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);

            if (child is UIElement { Visibility: Visibility.Collapsed })
            {
                continue;
            }

            if (child is TextBlock
                {
                    TextWrapping: TextWrapping.NoWrap,
                    TextTrimming: TextTrimming.None,
                    Visibility: Visibility.Visible,
                } text
                && text.Text.Length > 0
                && text.ActualWidth > 0)
            {
                // Against the box, not against the text's own width. A line
                // too long for the place it was given is arranged at the width
                // it wanted and then clipped by whatever holds it, so its own
                // width says everything fitted right up to the moment the
                // letters disappear.
                double over = Natural(text) - Math.Min(text.ActualWidth, Room(text));

                if (over > worst.Over)
                {
                    worst = (over, text.Text);
                }
            }

            (double Over, string Text) below = Cut(child);

            if (below.Over > worst.Over)
            {
                worst = below;
            }
        }

        return worst;
    }

    /// <summary>How wide this line of text would be if nothing stopped it.</summary>
    private static double Natural(TextBlock text)
    {
        var loose = new TextBlock
        {
            Text = text.Text,
            FontFamily = text.FontFamily,
            FontSize = text.FontSize,
            FontWeight = text.FontWeight,
            FontStyle = text.FontStyle,
            FontStretch = text.FontStretch,
            CharacterSpacing = text.CharacterSpacing,
            TextWrapping = TextWrapping.NoWrap,
        };

        loose.Measure(new Windows.Foundation.Size(
            double.PositiveInfinity, double.PositiveInfinity));

        // Letter spacing is added after the last letter as well as between,
        // and that trailing gap is not part of the word: counting it makes
        // every spaced caption in the program look a point too big for its
        // box, and a check that cries wolf on every line catches nothing.
        double trailing = text.CharacterSpacing / 1000.0 * text.FontSize;

        return loose.DesiredSize.Width - trailing;
    }

    /// <summary>
    /// The narrowest column any paragraph was given, anywhere under this
    /// element.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only wrapping text, and only a sentence of it. A name like "The bar
    /// itself" is legitimately as wide as its own words and no wider, and
    /// counting it finds a narrow thing that is not a fault. What is being
    /// looked for is a paragraph squeezed into a column of single words, and
    /// a paragraph is long.
    /// </para>
    /// <para>
    /// The column, not the text. A wrapping TextBlock ends up as wide as its
    /// longest laid-out line, which is shorter than the room it was given by
    /// however much the last word on that line did not fit - and in a language
    /// of long words that is a lot. Reading the text's own width called a
    /// perfectly wide Russian page collapsed, twice, and each time the fault
    /// was in the ruler.
    /// </para>
    /// </remarks>
    private static (double Width, string Text) Narrowest(DependencyObject root)
    {
        (double Width, string Text) narrowest = (double.MaxValue, string.Empty);

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);

            // A page that is not showing keeps whatever width it was last
            // arranged at, which is nobody's business: all five pages live
            // in the same panel, so measuring the whole subtree measures the
            // four that are hidden as well.
            if (child is UIElement { Visibility: Visibility.Collapsed })
            {
                continue;
            }

            // A paragraph is a long run of text, and a Chinese or Japanese
            // sentence says in twelve characters what takes forty letters
            // elsewhere: each ideograph counts as three.
            if (child is TextBlock { TextWrapping: not TextWrapping.NoWrap } text
                && text.Text.Sum(c => c >= 0x2E80 ? 3 : 1) > 40
                && text.Visibility == Visibility.Visible
                && text.ActualWidth > 0
                && Room(text) < narrowest.Width)
            {
                narrowest = (Room(text), text.Text);
            }

            (double Width, string Text) below = Narrowest(child);

            if (below.Width < narrowest.Width)
            {
                narrowest = below;
            }
        }

        return narrowest;
    }

    /// <summary>How much width this paragraph was given to wrap inside.</summary>
    /// <remarks>
    /// Its parent's, less its own margins. The paragraph is the only thing in
    /// that column, so what the column has is what it was offered, whether the
    /// words happened to fill the last line of it or not.
    /// </remarks>
    private static double Room(TextBlock text) =>
        VisualTreeHelper.GetParent(text) is FrameworkElement parent && parent.ActualWidth > 0
            ? parent.ActualWidth - text.Margin.Left - text.Margin.Right
            : text.ActualWidth;

    /// <summary>Rebuilds both lists from the settings and the live topology.</summary>
    public void Reload()
    {
        AppSettings look = _settings.Current.App;

        _filling = true;
        _filling = false;

        Root.RequestedTheme = Appearance.Of(look.Theme);
        Wear(look.Style);
        RefreshLook();

        ReloadDocks();
    }

    /// <summary>
    /// The appearance page, built the way Master Audio Switcher builds its
    /// settings tab: a heading, then one panel whose rows are divided by
    /// hairlines, each row a name, an explanation and the keys that act.
    /// </summary>
    /// <remarks>
    /// Built in code rather than declared. Three of these choices are three,
    /// five and two keys wide, and a row that puts a control of unknown width
    /// in an <c>Auto</c> column beside a starred one starves the explanation:
    /// the text ends up a column of single letters, which is exactly what
    /// this page did.
    /// </remarks>
    private void RefreshLook()
    {
        AppSettings look = _settings.Current.App;
        Braun.Theme = Root.ActualTheme;

        LookBody.Children.Clear();

        LookBody.Children.Add(Braun.Heading("Brush", Loc.Tr("LookGroupBar", "Bar")));

        // One decision per row, the current answer readable at a glance, the
        // alternatives behind it. This page was a checkerboard of thirteen
        // shouting segment keys for four quiet questions, and finding the one
        // to change meant reading all of them.
        string[] backdrops = ["acrylic", "solid", "colour", "image", "braun"];

        ComboBox Pick(IReadOnlyList<string> labels, int index, Action<int> chosen)
        {
            var box = new ComboBox
            {
                MinWidth = 200,
                ItemsSource = labels.ToList(),
                SelectedIndex = Math.Clamp(index, 0, labels.Count - 1),
            };

            box.SelectionChanged += (_, _) =>
            {
                if (!_filling && box.SelectedIndex >= 0 && box.SelectedIndex != index)
                {
                    chosen(box.SelectedIndex);
                }
            };

            return box;
        }

        // Two or three short answers are shown side by side: a list that has
        // to be opened to learn that "Compact" exists hides the choice.
        Panel Keys(IReadOnlyList<string> labels, int index, Action<int> chosen) =>
            Braun.Segs(
                labels,
                index,
                i =>
                {
                    if (!_filling && i != index)
                    {
                        chosen(i);
                    }
                },
                wide: true);

        LookBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("StyleLabel", "Style"),
                Loc.Tr("StyleHint", "Applies to this window. Classic uses the Windows accent color."),
                Keys(
                    [
                        Loc.Tr("StyleStandard", "Standard"),
                        Loc.Tr("StyleGlass", "Glass"),
                        Loc.Tr("StyleClassic", "Classic"),
                    ],
                    Array.IndexOf(Skin.Names, Skin.Worn),
                    i => ApplyLook(style: Skin.Names[i])),
                stack: true),

            Braun.Row(
                Loc.Tr("ThemeLabel", "Theme"),
                Loc.Tr("ThemeHint", "Applies to the bars and this window."),
                Keys(
                    [
                        Loc.Tr("SegThemeSystem", "Match Windows"),
                        Loc.Tr("SegThemeLight", "Light"),
                        Loc.Tr("SegThemeDark", "Dark"),
                    ],
                    Appearance.Index(look.Theme),
                    i => ApplyLook(theme: Appearance.FromIndex(i))),
                stack: true),

            Braun.Row(
                Loc.Tr("BackgroundLabel", "Background"),
                Loc.Tr(
                    "BackgroundHint",
                    "Translucent shows the desktop through the bar. Solid is easier to read."),
                Pick(
                    [
                        Loc.Tr("SegBackdropTranslucent", "Translucent"),
                        Loc.Tr("SegBackdropSolid", "Solid"),
                        Loc.Tr("SegBackdropColour", "Color"),
                        Loc.Tr("SegBackdropImage", "Image"),
                        Loc.Tr("SegBackdropBraun", "Instrument"),
                    ],
                    Math.Max(0, Array.IndexOf(backdrops, look.Backdrop)),
                    i => ApplyLook(backdrop: backdrops[i]))),

            BackdropExtraRow(look),

            Braun.Row(
                Loc.Tr("AccentLabel", "Reading color"),
                Loc.Tr(
                    "AccentHint",
                    "Uses the Windows accent color. Readings above the warning level stay in the warning color."),
                Keys(
                    [
                        Loc.Tr("SegAccentNeutral", "Neutral"),
                        Loc.Tr("SegAccentWindows", "Windows accent"),
                    ],
                    look.Accent == "windows" ? 1 : 0,
                    i => ApplyLook(accent: i == 1 ? "windows" : "neutral")),
                stack: true)));

        // ------------------------------------------------------------- sample
        // The bar lives on another screen; what these rows do to it is shown
        // here, on a strip that follows them.
        var chosen = new IconChoices(look.Icons);

        LookBody.Children.Add(Braun.Heading("Layout", Loc.Tr("LookSampleGroup", "Preview")));
        LookBody.Children.Add(Sample(look, chosen));

        // -------------------------------------------------------------- icons
        // Which picture a reading wears, on every bar. This used to be a
        // pencil on the gallery chip - a local-looking key with a global
        // effect, which is how a processor came to be a cogwheel everywhere.
        LookBody.Children.Add(Braun.Heading("Star", Loc.Tr("LookIconsGroup", "Reading icons")));

        var iconRows = new List<FrameworkElement?>();

        foreach ((string id, string label, string fallback) in IconChoices.Known)
        {
            string wearing = chosen.For(id, fallback);
            string pick = id;

            Button change = Braun.Action(Loc.Tr("IconChange", "Change..."), () => { }, "Pen");
            change.Click += (_, _) => PickPicture(pick, change);

            var control = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
            };

            control.Children.Add(Braun.Tile(30, Braun.Glyph(wearing, 18, Braun.Tx)));
            control.Children.Add(change);

            iconRows.Add(Braun.Row(label, null, control));
        }

        LookBody.Children.Add(Braun.Group([.. iconRows]));
    }

    /// <summary>A strip of bar as the appearance settings would draw it.</summary>
    private FrameworkElement Sample(AppSettings look, IconChoices chosen)
    {
        double tall = look.Size switch { "small" => 36, "medium" => 42, _ => 48 };
        double font = look.Size switch { "small" => 12, "medium" => 13, _ => 15 };
        double icon = look.Size switch { "small" => 16, "medium" => 18, _ => 20 };

        Windows.UI.Color ground = look.Backdrop switch
        {
            "colour" => Swatch(look.BackdropColour),
            "braun" => Windows.UI.Color.FromArgb(255, 0x1C, 0x1F, 0x24),
            "acrylic" or "image" => Windows.UI.Color.FromArgb(255, 0x24, 0x27, 0x2E),
            _ => Root.ActualTheme == ElementTheme.Light
                ? Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3)
                : Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20),
        };

        bool dark = (ground.R * 299 + ground.G * 587 + ground.B * 114) / 1000 < 128;

        Brush ink = look.Accent == "windows"
            ? Skin.OfWindows(dark)
            : new SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(255, 0xE9, 0xEC, 0xF1)
                : Windows.UI.Color.FromArgb(255, 0x23, 0x26, 0x2B));

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        (string Glyph, string Figure, string Label)[] readings =
        [
            (chosen.For("cpu", "Cpu"), WidgetSample.Figure21("37 %"), Loc.Tr("LabelCpu", "CPU")),
            (chosen.For("temp", "Temperature"), WidgetSample.Figure21("51 \u00b0C"), Loc.Tr("LabelGpu", "GPU")),
            ("Clock", "12:54", string.Empty),
        ];

        foreach ((string glyph, string figure, string label) in readings)
        {
            var cell = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            cell.Children.Add(Braun.Glyph(glyph, icon, ink));

            var words = new StackPanel();
            words.Children.Add(new TextBlock { Text = figure, FontSize = font, Foreground = ink });

            if (label.Length > 0)
            {
                words.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = Math.Max(9, font - 4),
                    Foreground = ink,
                    Opacity = 0.7,
                });
            }

            cell.Children.Add(words);
            row.Children.Add(cell);
        }

        return new Border
        {
            Height = tall,
            Background = new SolidColorBrush(ground),
            BorderBrush = Braun.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = row,
        };
    }

    /// <summary>
    /// One shortcut: what it does, and the keys it answers to.
    /// </summary>
    /// <remarks>
    /// A combination another program already holds is refused by the system,
    /// and the refusal is shown here rather than swallowed. A key somebody
    /// chose that quietly does nothing is the worst of the three outcomes.
    /// </remarks>
    private Grid KeyRow(string what, string name, string hint)
    {
        AppSettings app = _settings.Current.App;

        Chord chord = Chord.Parse(app.Keys.TryGetValue(what, out string? text) ? text : null);
        bool taken = chord.Set && _docks.KeyRefused(chord.ToString());

        var keys = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        keys.Children.Add(Braun.Action(
            chord.Set ? chord.ToString() : Loc.Tr("KeyNone", "Not set"),
            () => _ = CatchKey(what, name),
            "Keyboard"));

        if (chord.Set)
        {
            keys.Children.Add(Braun.Action(
                Loc.Tr("KeyClear", "Clear"),
                () => BindKey(what, Chord.None),
                "Delete"));
        }

        return Braun.Row(
            name,
            taken
                ? Loc.Tr("KeyTaken", "Another app already uses this shortcut. Choose a different one.")
                : hint,
            keys);
    }

    /// <summary>
    /// Waits for a combination to be typed.
    /// </summary>
    /// <remarks>
    /// A dialog rather than a field that listens while the window has focus:
    /// a control that swallows every key it sees is a control somebody gets
    /// stuck in. Escape leaves it, and leaving it changes nothing.
    /// </remarks>
    private async Task CatchKey(string what, string name)
    {
        var shown = new TextBlock
        {
            Text = Loc.Tr("KeyWaiting", "Press a key combination that includes Ctrl, Alt or the Windows key."),
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
        };

        var caught = Chord.None;

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = name,
            Content = shown,
            PrimaryButtonText = Loc.Tr("KeyUse", "Assign"),
            CloseButtonText = Loc.Tr("Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

        void Typed(object sender, KeyRoutedEventArgs e)
        {
            var pressed = new Chord(
                Down(Windows.System.VirtualKey.Control),
                Down(Windows.System.VirtualKey.Menu),
                Down(Windows.System.VirtualKey.Shift),
                Down(Windows.System.VirtualKey.LeftWindows) || Down(Windows.System.VirtualKey.RightWindows),
                (uint)e.Key);

            // The modifiers on their own are not a combination; they are the
            // first half of one, and showing "Ctrl" as though it were finished
            // invites somebody to press the button.
            if (e.Key is Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Menu
                or Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.LeftWindows
                or Windows.System.VirtualKey.RightWindows)
            {
                return;
            }

            e.Handled = true;
            caught = pressed;

            shown.Text = pressed.Sane
                ? pressed.ToString()
                : Loc.Tr("KeyBare", "A single key would stop working in other apps. Add Ctrl, Alt or the Windows key.");

            dialog.IsPrimaryButtonEnabled = pressed.Sane;
        }

        dialog.KeyDown += Typed;

        ContentDialogResult answer = await dialog.ShowAsync();
        dialog.KeyDown -= Typed;

        if (answer == ContentDialogResult.Primary && caught.Sane)
        {
            BindKey(what, caught);
        }
    }

    private static bool Down(Windows.System.VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>Writes a shortcut down, or takes it away.</summary>
    private void BindKey(string what, Chord chord)
    {
        SettingsModel current = _settings.Current;

        ImmutableDictionary<string, string> keys = chord.Sane
            ? current.App.Keys.SetItem(what, chord.ToString())
            : current.App.Keys.Remove(what);

        Write(
            current with { App = current.App with { Keys = keys } },
            WriteReason.UserAction,
            Loc.Tr("UndoKey", "changing a shortcut"));

        _log.LogInformation("settings.key {What} {Chord}", what, chord);

        // The page these rows live on, which is no longer the one they were
        // written for. Refreshing the other page left the button reading "not
        // set" after a key had been set, and the warning about a combination
        // another program holds never appeared at all.
        ShowGeneral();
    }

    /// <summary>
    /// The row under Background that says which colour or which picture, or
    /// what a background named after something rather than described is - and
    /// nothing at all for the ones that need neither.
    /// </summary>
    private FrameworkElement? BackdropExtraRow(AppSettings app)
    {
        // A button with a name on it that only its author knows is a button
        // nobody presses. Every other background says what it does; this one
        // says whose it is, so what it does has to be written underneath.
        if (app.Backdrop == "braun")
        {
            return Braun.Row(
                Loc.Tr("BraunRow", "About this style"),
                Loc.Tr(
                    "BraunHint",
                    "Graphite background with orange readings."),
                null);
        }

        if (app.Backdrop is not ("colour" or "image"))
        {
            return null;
        }

        bool colour = app.Backdrop == "colour";

        var shown = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (colour)
        {
            shown.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                BorderBrush = Braun.LineHi,
                Background = new SolidColorBrush(Swatch(app.BackdropColour)),
            });
        }

        shown.Children.Add(new TextBlock
        {
            Text = colour
                ? app.BackdropColour
                : app.BackdropImage.Length > 0
                    ? Path.GetFileName(app.BackdropImage)
                    : Loc.Tr("NoPictureYet", "No image selected"),
            FontSize = 12,
            Foreground = Braun.Tx2,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        shown.Children.Add(Braun.Action(
            colour ? Loc.Tr("PickColour", "Choose a color") : Loc.Tr("PickPicture", "Choose an image"),
            () => _ = PickBackdrop(),
            "Pen"));

        return Braun.Row(
            colour ? Loc.Tr("ColourRow", "Color") : Loc.Tr("PictureRow", "Image"),
            null,
            shown);
    }

    /// <summary>Writes the chosen language down and offers the restart it needs.</summary>
    private void PickLanguage(string language)
    {
        SettingsModel current = _settings.Current;

        Write(
            current with { App = current.App with { Language = language } },
            WriteReason.UserAction,
            Loc.Tr("UndoLanguage", "changing the language"));

        _log.LogInformation("settings.language {Language}", language);
        _restartOffered = true;
        ShowGeneral();
    }

    /// <summary>True once the language has been changed in this sitting.</summary>
    private bool _restartOffered;

    /// <summary>The one writer of the appearance settings.</summary>
    private static readonly string[] Sizes = ["large", "medium", "small"];

    private void ApplyLook(
        string? theme = null,
        string? backdrop = null,
        string? accent = null,
        string? size = null,
        string? style = null)
    {
        SettingsModel current = _settings.Current;

        // The window this is being set from follows it too, or the person is
        // choosing a theme while looking at the old one. Before the write: the
        // toast it puts up is painted in the theme the window is in.
        Root.RequestedTheme = Appearance.Of(theme ?? current.App.Theme);
        Braun.Theme = Root.ActualTheme;
        Wear(style ?? current.App.Style);

        Write(
            current with
            {
                App = current.App with
                {
                    Theme = theme ?? current.App.Theme,
                    Style = style ?? current.App.Style,
                    Backdrop = backdrop ?? current.App.Backdrop,
                    Accent = accent ?? current.App.Accent,
                    Size = size ?? current.App.Size,
                },
            },
            WriteReason.UserAction,
            Loc.Tr("UndoLook", "changing the appearance"));

        RefreshLook();

        _log.LogInformation(
            "settings.appearance style={Style} theme={Theme} backdrop={Backdrop} accent={Accent}",
            _settings.Current.App.Style,
            _settings.Current.App.Theme,
            _settings.Current.App.Backdrop,
            _settings.Current.App.Accent);
    }

    /// <summary>Rebuilds the display switcher and shows whichever dock was chosen.</summary>
    private void ReloadDocks()
    {
        ImmutableArray<MonitorConfig> monitors = _settings.Current.Monitors;
        Dictionary<string, MonitorInfo> live = _docks.Plans
            .ToDictionary(p => p.Config.StableId, p => p.Monitor);

        int chosen = Math.Max(0, monitors.ToList().FindIndex(m => m.StableId == _editing));
        _editing = monitors.Length > 0 ? monitors[chosen].StableId : null;

        var tabs = new List<(string Glyph, string Label, bool On)>();

        for (int i = 0; i < monitors.Length; i++)
        {
            // A lamp says whether that screen has a bar of its own, so the
            // tile stays the width of the screen's name.
            tabs.Add(("Computer", Label(monitors[i], monitors, live, i), monitors[i].Enabled));
        }

        // The same switcher on every page that acts on one screen. Which
        // screen a page was about used to be a fact kept on another page,
        // and "I pinned it and it is not in the list" was that fact missing.
        foreach (ContentControl slot in new[] { DisplayTabs, WidgetsTabs, PinsTabs, PresetsTabs })
        {
            slot.Content = Braun.Tabs(tabs, chosen, i =>
            {
                _editing = monitors[i].StableId;
                ReloadDocks();
            });
        }

        ShowDock();
        ShowWidgets();
        ShowPins();
        ShowPresets();
    }

    /// <summary>The name one screen goes by in the switcher, by its id.</summary>
    private string ScreenName(string stableId)
    {
        ImmutableArray<MonitorConfig> monitors = _settings.Current.Monitors;
        int at = monitors.ToList().FindIndex(m => m.StableId == stableId);

        if (at < 0)
        {
            return Loc.Tr("ScreenFallback", "Screen");
        }

        return Label(
            monitors[at],
            monitors,
            _docks.Plans.ToDictionary(p => p.Config.StableId, p => p.Monitor),
            at);
    }

    /// <summary>
    /// The number Windows itself shows for the screen: "Display 2", the same
    /// digit as in its own display settings.
    /// </summary>
    /// <remarks>
    /// Not the monitor's EDID name. "RTK 2555" is the model number of the
    /// panel's controller - it tells two identical screens apart and nothing
    /// else, and nobody thinks of their monitor by it.
    /// </remarks>
    private static string Label(
        MonitorConfig config,
        ImmutableArray<MonitorConfig> all,
        Dictionary<string, MonitorInfo> live,
        int index)
    {
        if (live.TryGetValue(config.StableId, out MonitorInfo? screen)
            && new string([.. screen.Identity.GdiName.Where(char.IsDigit)]) is { Length: > 0 } digits)
        {
            // With its size: two screens of one model are otherwise told apart
            // by a number nobody can see on the glass.
            return string.Format(
                CultureInfo.CurrentCulture,
                Loc.Tr("DisplayNumber", "Screen {0}"),
                int.Parse(digits, CultureInfo.InvariantCulture))
                + $" · {screen.Width}×{screen.Height}";
        }

        // An unplugged screen has no Windows number; its model name is all
        // that is left to tell it by.
        string name = config.FriendlyName.Length > 0
            ? config.FriendlyName
            : Loc.Tr("ScreenFallback", "Screen");

        if (all.Count(m => m.FriendlyName == config.FriendlyName) < 2)
        {
            return name;
        }

        string tail = live.TryGetValue(config.StableId, out MonitorInfo? monitor)
            ? new string([.. monitor.Identity.GdiName.Where(char.IsDigit)])
            : (index + 1).ToString(CultureInfo.InvariantCulture);

        return $"{name} #{tail}";
    }

    /// <summary>Builds the whole Docks page from the chosen dock.</summary>
    /// <remarks>
    /// In the order somebody asks the questions in: which screen, where the
    /// bar sits on it, what is on the bar, how it behaves. Each of those is
    /// one panel of hairline-divided rows, so the controls line themselves up
    /// down the right-hand edge with no fixed width anywhere.
    /// </remarks>
    private void ShowDock()
    {
        Braun.Theme = Root.ActualTheme;
        DockBody.Children.Clear();

        MonitorConfig? dock = _settings.Current.Monitors
            .FirstOrDefault(m => m.StableId == _editing);

        DocksSection.Opacity = dock is null ? 0.5 : 1;

        if (dock is null)
        {
            DockBody.Children.Add(Braun.Group(Braun.Row(
                Loc.Tr("DockNoScreen", "No screen has been set up yet."), null, null)));

            return;
        }

        MonitorInfo? live = _docks.Plans
            .FirstOrDefault(p => p.Config.StableId == dock.StableId)?.Monitor;

        _filling = true;

        // ---------------------------------------------------------- the screen
        DockBody.Children.Add(Braun.Heading("Computer", Loc.Tr("DockGroupScreen", "This screen’s bar")));

        // The switch, and beside it the button that says which glass this is:
        // each screen shows its number for a moment.
        var shown = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };

        if (_docks.Plans.Length > 1)
        {
            shown.Children.Add(Braun.Action(
                Loc.Tr("IdentifyButton", "Identify"),
                () => Mcd.App.Dock.IdentifyScreens.Flash(_docks.Plans.Select(p => p.Monitor)),
                "Computer"));
        }

        shown.Children.Add(Braun.Switch(
            dock.Enabled,
            on => SetDock(d => d with { Enabled = on }, Loc.Tr("UndoShown", "showing or hiding the bar"))));

        DockBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("ShowDockLabel", "Show a bar on this display"),
                live is not null
                    ? $"{ScreenName(dock.StableId)} · {live.Dpi * 100 / 96}%"
                    : Loc.Tr("DockNotAttached", "disconnected · bar settings are kept for when it reconnects"),
                shown),

            // Only for a screen that is not there. A list of screens that only
            // ever grows is a list somebody stops reading: every projector,
            // every television, every Win+P arrangement the program has ever
            // seen stays in it. The comment in the reconciler has promised
            // this button since the registry was written.
            live is null
                ? Braun.Row(
                    Loc.Tr("ForgetRow", "Remove this screen"),
                    Loc.Tr(
                        "ForgetRowHint",
                        "Deletes this screen’s bar and its settings. If it reconnects, it is set up as new."),
                    Braun.Action(
                        Loc.Tr("ForgetButton", "Remove screen"), ForgetScreen, "Delete", danger: true))
                : null,

            null));

        // Everything the master switch governs dims with it.
        var gated = new StackPanel
        {
            Opacity = dock.Enabled ? 1 : 0.35,
            IsHitTestVisible = dock.Enabled,
        };

        DockBody.Children.Add(gated);

        // ------------------------------------------------------------- placing
        // The edge as four words, and one size for the whole look of the bar
        // - how thick it is and how large it draws - with the bar itself
        // drawn beside them. The thickness and the size of the readings were
        // two knobs on one wish, "smaller", and some of their six pairings
        // made no sense (large figures on a compact strip).
        bool horizontal = DockMetrics.IsHorizontal(dock.Edge);
        AppBarEdge[] edges = [AppBarEdge.Left, AppBarEdge.Top, AppBarEdge.Right, AppBarEdge.Bottom];
        int step = Step(dock);

        gated.Children.Add(Braun.Heading("Layout", Loc.Tr("PlacementTitle", "Placement and size")));

        var choices = new StackPanel { Spacing = 14 };

        Panel edgeKeys = Braun.Segs(
            [
                Loc.Tr("EdgeLeft", "Left"),
                Loc.Tr("EdgeTop", "Top"),
                Loc.Tr("EdgeRight", "Right"),
                Loc.Tr("EdgeBottom", "Bottom"),
            ],
            Array.IndexOf(edges, dock.Edge),
            // The size goes with it. "Compact" is a thinner bar across the
            // top or bottom and smaller readings down a side; moved from a
            // side to the top, a compact bar kept the side's way of saying it
            // and the choice below lit "Normal" over a bar drawn small.
            i => SetDock(
                d => d with
                {
                    Edge = edges[i],
                    Density = Step(d) == 0 && DockMetrics.IsHorizontal(edges[i]) ? DockDensity.Compact : DockDensity.Default,
                },
                Loc.Tr("UndoEdge", "changing the edge")),
            wide: true);

        Panel sizeKeys = Braun.Segs(
            [
                Loc.Tr("BarSizeCompact", "Compact"),
                Loc.Tr("BarSizeNormal", "Normal"),
                Loc.Tr("BarSizeLarge", "Large"),
            ],
            step,
            i => SetDock(
                d => d with
                {
                    Density = i == 0 && horizontal ? DockDensity.Compact : DockDensity.Default,
                    Size = i switch { 0 => "small", 1 => "medium", _ => "large" },
                },
                Loc.Tr("UndoBarSize", "changing the bar size")),
            wide: true);

        choices.Children.Add(Braun.Field(
            Loc.Tr("EdgeLabel", "Edge"), edgeKeys, Loc.Tr("EdgeHint", "Screen edge where the bar appears.")));

        choices.Children.Add(Braun.Field(
            Loc.Tr("BarSizeLabel", "Bar size"),
            sizeKeys,
            horizontal
                ? Loc.Tr("BarSizeHint", "Sets thickness, icon size and number size together.")
                : Loc.Tr("BarSizeSideHint", "Sets icon and number size. Bars on the left or right have a fixed thickness.")));

        // Across the column, not huddled at its left.
        edgeKeys.HorizontalAlignment = HorizontalAlignment.Stretch;
        sizeKeys.HorizontalAlignment = HorizontalAlignment.Stretch;

        var placing = new Grid { ColumnSpacing = 18 };
        placing.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        placing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        placing.Children.Add(choices);

        FrameworkElement preview = BarPreview(dock.Edge, step);
        Grid.SetColumn(preview, 1);
        placing.Children.Add(preview);

        var placingCard = Braun.Group(placing);
        placing.Margin = new Thickness(16, 14, 16, 14);
        gated.Children.Add(placingCard);

        // ----------------------------------------------------------- behaviour
        gated.Children.Add(Braun.Heading("Gear", Loc.Tr("BehaviourTitle", "Behavior")));

        bool clash = dock.Mode == AppBarMode.AutoHide && AppBarHost.TaskbarAutoHidesOn(dock.Edge);

        AppBarMode[] modes = [AppBarMode.Pinned, AppBarMode.AutoHide, AppBarMode.Desktop];

        gated.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("ModeLabel", "Docking mode"),
                dock.Mode switch
                {
                    AppBarMode.AutoHide => clash
                        ? Loc.Tr("HideNote", "The Windows taskbar hides on this edge, so this bar stays visible.")
                        : Loc.Tr("ModeHideHint", "Hides the bar off screen. Move the pointer to the edge to show it."),
                    AppBarMode.Desktop => Loc.Tr(
                        "ModeDesktopHint",
                        "The bar stays on the desktop and takes no space. Open windows cover it."),
                    _ => Loc.Tr(
                        "ModePinnedHint",
                        "Reserves space on the screen edge. Maximized windows do not cover the bar."),
                },
                Braun.Segs(
                    [
                        Loc.Tr("ModePinned", "Docked"),
                        Loc.Tr("ModeHide", "Auto-hide"),
                        Loc.Tr("ModeDesktop", "On desktop"),
                    ],
                    Math.Max(0, Array.IndexOf(modes, dock.Mode)),
                    i => SetDock(d => d with { Mode = modes[i] }, Loc.Tr("UndoMode", "changing the docking mode")),
                    wide: true),
                stack: true),

            // Not offered on the desktop, where it would contradict the mode
            // rather than qualify it. A setting that cannot act is not shown.
            dock.Mode == AppBarMode.Desktop
                ? null
                : Braun.Row(
                    Loc.Tr("TopmostLabel", "Always on top"),
                    Loc.Tr("TopmostHint", "When off, maximized windows can cover the bar."),
                    Braun.Switch(
                        dock.Topmost,
                        on => SetDock(d => d with { Topmost = on }, Loc.Tr("UndoTopmost", "changing Always on top"))))));

        _filling = false;
    }


    /// <summary>Where a bar stands on the one "size of the bar" choice: compact, normal or large.</summary>
    private int Step(MonitorConfig dock)
    {
        bool across = DockMetrics.IsHorizontal(dock.Edge);

        if (across && dock.Density == DockDensity.Compact)
        {
            return 0;
        }

        return (dock.Size ?? _settings.Current.App.Size) switch
        {
            "large" => 2,
            "small" when !across => 0,
            _ => 1,
        };
    }

    /// <summary>
    /// The bar as it will stand: a screen, and along the chosen edge a bar of
    /// the chosen size with a few ordinary widgets on it.
    /// </summary>
    private static FrameworkElement BarPreview(AppBarEdge edge, int step)
    {
        bool across = DockMetrics.IsHorizontal(edge);
        double thick = step switch { 0 => 15, 1 => 21, _ => 26 };

        var screen = new Grid { Width = 250, Height = 156 };

        screen.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Braun.Sunk,
            BorderBrush = Braun.Line,
            BorderThickness = new Thickness(1),
        });

        var items = new StackPanel
        {
            Orientation = across ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = 4,
        };

        WidgetSample[] samples = across
            ? [WidgetSample.Of("Cpu", "37 %", "CPU"), WidgetSample.Of("Gpu", "51 °C", "GPU"), WidgetSample.Of("Speaker", "42 %"), new WidgetSample([], "12:34")]
            : [WidgetSample.Of("Cpu"), WidgetSample.Of("Gpu"), WidgetSample.Of("Speaker"), WidgetSample.Of("WifiHigh")];

        foreach (WidgetSample sample in samples)
        {
            Border plate = BarSample(sample);
            plate.Background = null;
            plate.MinWidth = 0;
            items.Children.Add(plate);
        }

        var bar = new Border
        {
            Margin = new Thickness(8),
            Padding = new Thickness(across ? 6 : 2, across ? 2 : 6, across ? 6 : 2, across ? 2 : 6),
            CornerRadius = new CornerRadius(6),
            Background = Braun.PanelHi,
            BorderBrush = Braun.LineHi,
            BorderThickness = new Thickness(1),
            Child = new Viewbox
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = across ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                VerticalAlignment = across ? VerticalAlignment.Center : VerticalAlignment.Top,
                Child = items,
            },
        };

        if (across)
        {
            bar.Height = thick;
            bar.VerticalAlignment = edge == AppBarEdge.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        }
        else
        {
            bar.Width = thick + 4;
            bar.HorizontalAlignment = edge == AppBarEdge.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }

        screen.Children.Add(bar);
        return screen;
    }

    /// <summary>Which part of the widgets page shows: the catalogue, the bar, the programs, the layouts.</summary>
    private int _widgetsPart;

    /// <summary>
    /// The rail of the widgets page's four parts, with how many of each there
    /// are, and the one chosen shown.
    /// </summary>
    /// <remarks>
    /// One long page held the catalogue, the bar's list with the chosen
    /// widget's settings, the pinned programs with their editor and the saved
    /// layouts: a scroll past forty cards to reach the thing on the bar.
    /// </remarks>
    private void ShowParts()
    {
        MonitorConfig? dock = Dock();
        bool page = WidgetsSection.Visibility == Visibility.Visible;

        string Counted(string key, string english, int count) =>
            Loc.Tr(key, english) + " · " + count.ToString(CultureInfo.CurrentCulture);

        WidgetsParts.Content = Braun.Strip(
            [
                Loc.Tr("PartCatalog", "Catalog"),
                Counted("PartOnBar", "On the bar", dock?.Widgets.Length ?? 0),
                Counted("PartPrograms", "Apps", dock?.Widgets.Count(w => w.TypeId == IconWidget.Type) ?? 0),
                Counted("PartLayouts", "Layouts", _settings.Current.App.Presets.Length),
            ],
            _widgetsPart,
            i =>
            {
                _widgetsPart = i;
                ShowParts();
            });

        WidgetsBody.Visibility = Show(_widgetsPart == 0);
        OnBarSection.Visibility = Show(page && _widgetsPart == 1);
        PinsSection.Visibility = Show(page && _widgetsPart == 2);
        PresetsSection.Visibility = Show(page && _widgetsPart == 3);
    }

    /// <summary>
    /// Fills the page about what is on the bar.
    /// </summary>
    /// <remarks>
    /// A page of its own because it is the part that grows. Every new kind of
    /// widget lands in this list, and the settings of whichever one is chosen
    /// land beside it; both were sitting in the middle of the page about where
    /// the bar sits, which made that page jump in height whenever somebody
    /// pointed at a widget on the screen.
    /// </remarks>
    private void ShowWidgets()
    {
        // Before anything is taken off the page. Asking the machine what it
        // has lets waiting events in, and a click that builds this page from
        // inside the asking would leave it on the page twice.
        _offers = [.. WidgetCatalog.Offers(_sensors)];

        Braun.Theme = Root.ActualTheme;
        ShowParts();

        // The rows that point at widgets are about to be thrown away, and a
        // row that goes without a farewell leaves its line drawn on the bar.
        _docks.Point(string.Empty, null);
        WidgetsBody.Children.Clear();
        OnBarBody.Children.Clear();

        MonitorConfig? dock = _settings.Current.Monitors
            .FirstOrDefault(m => m.StableId == _editing);

        WidgetsSection.Opacity = dock is null ? 0.5 : 1;
        OnBarSection.Opacity = dock is null ? 0.5 : 1;

        if (dock is null)
        {
            WidgetsBody.Children.Add(Braun.Group(Braun.Row(
                Loc.Tr("DockNoScreen", "No screen has been set up yet."), null, null)));

            return;
        }

        // Said where it is wanted: the temperature of the processor and the
        // memory is not on offer below until it can be read, and nothing else
        // on this page would ever say why.
        if (!_sensors.Catalog.Any(d => d.Kind == SensorKind.Temperature && d.Group == HardwareGroup.Cpu))
        {
            WidgetsBody.Children.Add(Braun.Group(Braun.Row(
                Loc.Tr("TempMissingRow", "CPU and memory temperature"),
                Loc.Tr("TempMissingHint", "Not available yet. Install the driver and the sensor service on the Sensors page."),
                Braun.Action(Loc.Tr("TempMissingButton", "Set up…"), () => GoTo("sensors"), "Gear"))));
        }

        // ---------------------------------------------- what else could be on it
        WidgetsBody.Children.Add(Braun.Heading("Layout", Loc.Tr("GalleryHeading", "Widgets")));

        WidgetsBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("GalleryRow", "All widgets"),
                Loc.Tr(
                    "GalleryRowHint",
                    "Drag a widget onto a bar. You can add the same widget more than once."),
                Gallery(dock),
                stack: true),

            // The ones on the bar with nothing to say: a reading whose part
            // has gone, a battery pulled out. They hold no slot, so without
            // this row the only sign of them is a name in the list above and
            // no chip on the bar - which reads as a widget that broke.
            Quiet(dock) is { Count: > 0 } quiet
                ? Braun.Row(
                    quiet.Count == 1
                        ? Loc.Tr("QuietRowOne", "1 widget is hidden until data is available")
                        : string.Format(
                            CultureInfo.CurrentCulture,
                            Loc.Tr("QuietRow", "{0} widgets are hidden until data is available"),
                            quiet.Count),
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Loc.Tr(
                            "QuietRowHint",
                            "{0}: kept on the bar, taking no space until there is data."),
                        Named(quiet)),
                    Braun.Action(
                        quiet.Count == 1
                            ? Loc.Tr("QuietButtonOne", "Remove")
                            : Loc.Tr("QuietButton", "Remove"),
                        () => Shed(dock, quiet, Loc.Tr("UndoQuiet", "removing hidden widgets")),
                        "Delete"))
                : null,

            // Only when there are any. A row that says "nothing is missing"
            // on every ordinary day is a row nobody reads on the day
            // something is.
            Crowded(dock) is { Count: > 0 } stranded
                ? Braun.Row(
                    stranded.Count == 1
                        ? Loc.Tr("CrowdedRowOne", "1 widget does not fit")
                        : string.Format(
                            CultureInfo.CurrentCulture,
                            Loc.Tr("CrowdedRow", "{0} widgets do not fit"),
                            stranded.Count),
                    Loc.Tr(
                        "CrowdedRowHint",
                        "The bar is full. These widgets are kept and return when there is room, for example on another edge or at a smaller bar size."),
                    Braun.Action(
                        stranded.Count == 1
                            ? Loc.Tr("CrowdedButtonOne", "Remove")
                            : Loc.Tr("CrowdedButton", "Remove"),
                        () => Shed(dock, stranded, Loc.Tr("UndoCrowded", "removing widgets that did not fit")),
                        "Delete",
                        danger: false))
                : null,


            // Only where there is somewhere to copy to.
            _settings.Current.Monitors.Length > 1
                ? Braun.Row(
                    Loc.Tr("CopyRow", "Other screens"),
                    Loc.Tr(
                        "CopyRowHint",
                        "Copies this bar’s widgets to all other screens, adjusted to fit. Press Ctrl+Z to undo."),
                    Braun.Action(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            Loc.Tr("CopyButtonCount", "Copy to other screens ({0})"),
                            _settings.Current.Monitors.Length - 1),
                        CopyToOthers,
                        "Layout"))
                : null,

            Braun.Row(
                Loc.Tr("ResetRow", "Default widgets"),
                Loc.Tr(
                    "ResetRowHint",
                    "Restores the default widgets. Press Ctrl+Z to undo."),
                // Dressed as what it is. It throws away the whole
                // arrangement of this screen - every pinned program, every
                // widget's own settings - and it was wearing a quieter coat
                // than the button that takes off a single widget.
                Braun.Action(
                    Loc.Tr("ResetButton", "Restore default bar"),
                    ResetDock,
                    "Undo",
                    danger: false))));

        // ------------------------------------------------------------- the bar
        // The gestures, as a line rather than as a settings row with nothing
        // to set: a row in a card promises a control.
        OnBarBody.Children.Add(new TextBlock
        {
            Text = Loc.Tr(
                "BarGestures",
                "Drag to move · Drag off the bar to remove · Right-click for the menu"),
            FontSize = 12,
            Foreground = Braun.Tx3,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });

        // ------------------------------------------------------------ contents
        // One is always chosen, the first until somebody chooses another: the
        // right-hand column is where a widget's picture and settings are, and
        // it is there from the start rather than appearing under a press.
        if (dock.Widgets.All(w => w.InstanceId != _selectedId))
        {
            _selectedId = InOrder(dock).FirstOrDefault()?.InstanceId;
        }

        _barList = new Border { Child = BarList(dock) };

        var left = new StackPanel();
        left.Children.Add(Braun.Heading("List", Loc.Tr("GalleryTitle", "On the bar")));
        left.Children.Add(_barList);

        OnBarBody.Children.Add(Inspector(dock) is { } inspector ? Beside(left, inspector) : left);
    }

    /// <summary>
    /// The list of a bar's widgets and the settings of the chosen one: side by
    /// side, or one under the other where there is no width for two.
    /// </summary>
    /// <remarks>
    /// The right-hand column comes along as the page is scrolled. A bar holds
    /// twenty widgets, and the settings of one chosen at the foot of the list
    /// would otherwise change out of sight, above the top of the window.
    /// </remarks>
    private Grid Beside(FrameworkElement list, FrameworkElement chosen)
    {
        const double Both = 560;

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var slide = new TranslateTransform();
        chosen.RenderTransform = slide;
        chosen.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(list);
        grid.Children.Add(chosen);

        bool both = true;

        void Follow()
        {
            if (!grid.IsLoaded || !both)
            {
                slide.Y = 0;
                return;
            }

            double above = Pages.Padding.Top - grid.TransformToVisual(Pages).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            slide.Y = Math.Clamp(above, 0, Math.Max(0, grid.ActualHeight - chosen.ActualHeight));
        }

        void Lay()
        {
            both = grid.ActualWidth >= Both;
            Grid.SetColumnSpan(list, both ? 1 : 2);
            Grid.SetColumnSpan(chosen, both ? 1 : 2);
            Grid.SetColumn(chosen, both ? 1 : 0);
            Grid.SetRow(chosen, both ? 0 : 1);
            _inspectorAt = both ? null : chosen;
            Follow();
        }

        grid.Loaded += (_, _) => Follow();
        grid.SizeChanged += (_, _) => Lay();
        chosen.SizeChanged += (_, _) => Follow();
        _follow = Follow;

        return grid;
    }

    /// <summary>Keeps the chosen widget's settings in sight as the page is scrolled.</summary>
    private Action? _follow;

    /// <summary>What can be put on a bar, as it stood when the page was built.</summary>
    private IReadOnlyList<WidgetOffer> _offers = [];

    /// <summary>What holds the list of the bar's widgets, to put a fresh list in.</summary>
    private Border _barList = new();

    /// <summary>The line of the chosen widget, to scroll to.</summary>
    private FrameworkElement? _chosenLine;

    /// <summary>A bar's widgets as they stand on it, near end first.</summary>
    private static List<WidgetConfig> InOrder(MonitorConfig dock) =>
    [
        .. dock.Widgets
            .Select((w, i) => (Widget: w, Index: i))
            .OrderBy(x => x.Widget.Cell < 0 ? int.MaxValue : x.Widget.Cell)
            .ThenBy(x => x.Index)
            .Select(x => x.Widget)
    ];

    /// <summary>
    /// Fills the page about the programs pinned to the chosen bar.
    /// </summary>
    /// <remarks>
    /// A page of its own so a pinned program has somewhere to be seen the
    /// moment it is pinned. On the widgets page a fresh pin landed as the last
    /// row of a long list, below the fold - present, and invisible.
    /// </remarks>
    private void ShowPins()
    {
        Braun.Theme = Root.ActualTheme;
        ShowParts();
        _docks.Point(string.Empty, null);
        PinsBody.Children.Clear();

        MonitorConfig? dock = _settings.Current.Monitors
            .FirstOrDefault(m => m.StableId == _editing);

        PinsSection.Opacity = dock is null ? 0.5 : 1;

        if (dock is null)
        {
            PinsBody.Children.Add(Braun.Group(Braun.Row(
                Loc.Tr("DockNoScreen", "No screen has been set up yet."), null, null)));

            return;
        }

        PinsBody.Children.Add(Braun.Group(Braun.Row(
            Loc.Tr("PinRow", "Pin an app"),
            Loc.Tr(
                "PinRowHint",
                "Pinned apps appear on the bar as icons. You can also drop a file onto the bar to pin it."),
            Braun.Action(
                Loc.Tr("PinProgramButton", "Pin an app…"), () => _ = PinDialog(), "Plus"))));

        PinsBody.Children.Add(Braun.Heading(
            "Rocket", Loc.Tr("PinnedListTitle", "Pinned to this bar")));

        List<WidgetConfig> pins =
        [
            .. dock.Widgets
                .Where(w => w.TypeId == IconWidget.Type)
                .OrderBy(w => w.Cell < 0 ? int.MaxValue : w.Cell)
        ];

        if (pins.Count == 0)
        {
            PinsBody.Children.Add(Braun.Group(Braun.Row(
                Loc.Tr(
                    "PinsEmpty",
                    "Nothing is pinned yet. Drop a file onto the bar, or pin one above."),
                null,
                null)));

            return;
        }

        var rows = new List<FrameworkElement?>();

        foreach (WidgetConfig entry in pins)
        {
            string name = _docks.Called(dock.StableId, entry.InstanceId) ?? NameOf(entry);
            string target = WidgetOptions.Text(entry.Config, "target") ?? string.Empty;

            var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

            // The folder, for a file - what the taskbar offers on the same
            // gesture. An address has no folder.
            if (Path.IsPathRooted(target))
            {
                keys.Children.Add(Braun.Action(
                    Loc.Tr("PinOpenFolder", "Open folder"), () => Reveal(target), "Folder"));
            }

            keys.Children.Add(Braun.Action(
                Loc.Tr("ListRemove", "Remove from bar"),
                () => TakeOff(entry, Removing(name)),
                "Delete"));

            Grid row = Braun.Row(name, Middle(target, 56), keys);
            ToolTipService.SetToolTip(row, target);

            // The same gestures the widget list answers: the line chooses it,
            // and the bar itself says which icon the line is about.
            row.Background = entry.InstanceId == _selectedId
                ? Braun.PanelHi
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            row.PointerReleased += (_, _) =>
            {
                _selectedId = entry.InstanceId;
                ShowPins();
            };

            row.PointerEntered += (_, _) => _docks.Point(dock.StableId, entry.InstanceId);
            row.PointerExited += (_, _) => _docks.Point(dock.StableId, null);

            rows.Add(row);
        }

        PinsBody.Children.Add(Braun.Group([.. rows]));

        // The chosen pin's name and icon, edited right here - the pin lives on
        // this page, so its settings do too.
        if (pins.FirstOrDefault(p => p.InstanceId == _selectedId) is { } chosen)
        {
            _pinShown?.Dispose();
            _pinShown = Build(chosen);

            string id = chosen.InstanceId;

            if (_pinShown?.CreateEditor(options => OnInspectorConfigured(id, options)) is { } editor)
            {
                PinsBody.Children.Add(Braun.Heading(
                    "Sliders", Loc.Tr("PinsEditorTitle", "Name and icon")));

                PinsBody.Children.Add(Braun.Group(Braun.Row(
                    _docks.Called(dock.StableId, id) ?? NameOf(chosen), null, editor, stack: true)));
            }
        }
    }

    /// <summary>The pin whose editor is on the pins page, kept to be disposed.</summary>
    private WidgetViewModel? _pinShown;

    /// <summary>Shows a file in its folder, the way the shell does.</summary>
    private void Reveal(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "settings.pin could not show {Target}", target);
        }
    }

    /// <summary>
    /// A path shortened in the middle, where paths carry the least.
    /// </summary>
    /// <remarks>
    /// Cut at the end, a path loses the file; cut at the start, the drive.
    /// The framework only cuts at the end.
    /// </remarks>
    private static string Middle(string text, int most)
    {
        if (text.Length <= most)
        {
            return text;
        }

        int head = (most - 1) * 2 / 5;
        int tail = most - 1 - head;

        return text[..head] + "\u2026" + text[^tail..];
    }

    /// <summary>Fills the page of saved arrangements.</summary>
    private void ShowPresets()
    {
        Braun.Theme = Root.ActualTheme;
        ShowParts();
        PresetsBody.Children.Clear();

        var rows = new List<FrameworkElement?>
        {
            Braun.Row(
                Loc.Tr("PresetSaveRow", "Save current layout"),
                Loc.Tr(
                    "PresetSaveRowHint",
                    "Saves this bar’s widgets as a named layout you can apply to any bar."),
                Braun.Action(Loc.Tr("PresetSaveButton", "Save layout"), SavePreset, "Plus")),
        };

        foreach (BarPreset preset in _settings.Current.App.Presets)
        {
            string id = preset.Id;

            var apply = Braun.Action(
                Loc.Tr("PresetApply", "Apply to this bar"), () => ApplyPreset(id), "ArrowDown");

            var drop = Braun.Action(
                Loc.Tr("PresetDelete", "Delete"), () => DeletePreset(id), "Delete", danger: false);

            // Automatically when this many screens are connected.
            var desk = new ComboBox
            {
                MinWidth = 190,
                ItemsSource = new[]
                {
                    Loc.Tr("DeskOff", "Never apply automatically"),
                    Loc.Tr("DeskOne", "Automatic: 1 screen"),
                    string.Format(CultureInfo.CurrentCulture, Loc.Tr("DeskMany", "Automatic: {0} screens"), 2),
                    string.Format(CultureInfo.CurrentCulture, Loc.Tr("DeskMany", "Automatic: {0} screens"), 3),
                    string.Format(CultureInfo.CurrentCulture, Loc.Tr("DeskMany", "Automatic: {0} screens"), 4),
                },
                SelectedIndex = Math.Clamp(preset.Screens, 0, 4),
            };

            ToolTipService.SetToolTip(desk, Loc.Tr("DeskTip", "Applies this layout to the main screen’s bar automatically when this many screens are connected"));

            desk.SelectionChanged += (_, _) =>
            {
                if (desk.SelectedIndex == Math.Clamp(preset.Screens, 0, 4))
                {
                    return;
                }

                int screens = desk.SelectedIndex;

                SettingsModel current = _settings.Current;
                Write(
                    current with
                    {
                        App = current.App with
                        {
                            // One layout per screen count: choosing a count another
                            // layout holds takes it from that one.
                            Presets =
                            [
                                .. current.App.Presets.Select(p => p.Id == id
                                    ? p with { Screens = screens }
                                    : screens > 0 && p.Screens == screens ? p with { Screens = 0 } : p)
                            ],
                        },
                    },
                    WriteReason.UserAction,
                    Loc.Tr("UndoPresetDesk", "changing automatic layout"));
                ShowPresets();
            };

            rows.Add(Braun.Row(
                preset.Name,
                string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("PresetHint", "{0} widgets"),
                    preset.Widgets.Length),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { desk, apply, drop },
                }));
        }

        if (!_settings.Current.App.Presets.Any())
        {
            rows.Add(Braun.Row(
                Loc.Tr(
                    "PresetsEmpty",
                    "No saved layouts yet."),
                null,
                null));
        }

        PresetsBody.Children.Add(Braun.Group([.. rows]));
    }

    /// <summary>Asks for a name and keeps this bar's arrangement under it.</summary>
    private async void SavePreset()
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        // From the bar when it is up, or from what it last wrote down when it
        // is not - switched off, hidden, or its screen unplugged. The button
        // is offered for those too, and did nothing for them.
        int slots = _docks.Slots(dock.StableId) ?? dock.Slots;

        var box = new TextBox
        {
            Header = Loc.Tr("PresetNameHeader", "Name"),
            Text = ScreenName(dock.StableId),
        };

        box.SelectionLength = box.Text.Length;

        var dialog = new ContentDialog
        {
            Title = Loc.Tr("PresetSaveTitle", "Save layout"),
            PrimaryButtonText = Loc.Tr("PresetSaveGo", "Save"),
            CloseButtonText = Loc.Tr("Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            Content = new StackPanel { MinWidth = 320, Children = { box } },
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || box.Text.Trim().Length == 0)
        {
            return;
        }

        SettingsModel current = _settings.Current;

        var preset = new BarPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = box.Text.Trim(),
            Slots = slots,
            Widgets = dock.Widgets,
        };

        Write(
            current with
            {
                App = current.App with { Presets = [.. current.App.Presets, preset] },
            },
            WriteReason.UserAction,
            Loc.Tr("UndoPresetSaved", "saving a layout"));

        _log.LogInformation("settings.preset saved name={Name} widgets={Count}", preset.Name, preset.Widgets.Length);
        ShowPresets();
    }

    /// <summary>
    /// Puts a saved arrangement onto the bar being edited.
    /// </summary>
    /// <remarks>
    /// Fresh instances, scaled slots: the preset remembers how many slots its
    /// bar had, and the numbers are refitted to this one so the shape arrives
    /// rather than the arithmetic. Undo puts back what was there.
    /// </remarks>
    private void ApplyPreset(string id)
    {
        if (Dock() is not { } dock
            || _settings.Current.App.Presets.FirstOrDefault(p => p.Id == id) is not { } preset)
        {
            return;
        }

        ImmutableArray<WidgetConfig> copies = [.. preset.Widgets.Select(w => w.AsNewInstance())];

        _selectedId = null;

        SettingsModel current = _settings.Current;

        // Carried whole - cells, spans and the slot count they were written
        // for. The bar itself refits an arrangement from a different bar,
        // preserving the gaps, because only it knows its own slot count and
        // its widgets' widths at today's sizes.
        Write(
            current with
            {
                Monitors =
                [
                    .. current.Monitors.Select(m => m.StableId == dock.StableId
                        ? m with { Widgets = copies, Slots = preset.Slots }
                        : m)
                ],
            },
            WriteReason.WidgetConfig,
            Loc.Tr("UndoPresetApplied", "applying a layout"),
            dock.StableId);

        _log.LogInformation("settings.preset applied name={Name} monitor={Monitor}", preset.Name, dock.StableId);
        ShowDock();
        ShowWidgets();
        ShowPins();
    }

    /// <summary>Forgets one saved arrangement. Undoable like everything here.</summary>
    private void DeletePreset(string id)
    {
        SettingsModel current = _settings.Current;

        Write(
            current with
            {
                App = current.App with
                {
                    Presets = [.. current.App.Presets.Where(p => p.Id != id)],
                },
            },
            WriteReason.UserAction,
            Loc.Tr("UndoPresetDropped", "deleting a layout"));

        ShowPresets();
    }

    /// <summary>
    /// Takes a widget off the bar, asking first if it is the way back in.
    /// </summary>
    /// <remarks>
    /// One widget on the whole machine is not about a reading: the wheel is
    /// the door. Taking off the last one, with no key bound, leaves the right
    /// click on a bar as the only way into this window - which is fine for
    /// somebody who knows it and a locked door for somebody who does not.
    /// Asked once, in that one case, and never for anything else.
    /// </remarks>
    private async void TakeOff(WidgetConfig entry, string what)
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        if (LastWayIn(entry) && !await Sure())
        {
            return;
        }

        Rearrange(
            dock.StableId,
            widgets => [.. widgets.Where(w => w.InstanceId != entry.InstanceId)],
            what);
    }

    /// <summary>Whether this widget is the last door into the settings.</summary>
    private bool LastWayIn(WidgetConfig entry) =>
        entry.TypeId == SettingsWidget.Type
        && !_settings.Current.App.Keys.ContainsKey(Shortcut.Settings)
        && _settings.Current.Monitors
            .SelectMany(m => m.Widgets)
            .Count(w => w.TypeId == SettingsWidget.Type) == 1;

    /// <summary>Asks before the door is taken away, and says what is left.</summary>
    private async Task<bool> Sure()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Loc.Tr("LastDoorTitle", "This is the last way to open settings"),
            Content = Loc.Tr(
                "LastDoorBody",
                "No key opens this window, and this is the only wheel left on any bar. "
                    + "After this, the way back in is a right click on a bar."),
            PrimaryButtonText = Loc.Tr("LastDoorGo", "Remove anyway"),
            CloseButtonText = Loc.Tr("Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Takes a screen that is not here out of the settings.
    /// </summary>
    /// <remarks>
    /// Only offered for a screen that is not attached, because for one that
    /// is the answer would be undone by the next reconcile. Undoable like
    /// anything else, so a wrong press costs one click rather than a layout.
    /// </remarks>
    private void ForgetScreen()
    {
        if (_editing is not { } stableId)
        {
            return;
        }

        SettingsModel current = _settings.Current;

        Write(
            current with
            {
                Monitors = [.. current.Monitors.Where(m => m.StableId != stableId)],
            },
            WriteReason.UserAction,
            Loc.Tr("UndoForgot", "removing a screen"));

        _log.LogInformation("settings.forgot monitor={Monitor}", stableId);

        _editing = null;
        ReloadDocks();
    }

    /// <summary>Changes one thing about the dock being edited, and redraws.</summary>
    private void SetDock(Func<MonitorConfig, MonitorConfig> change, string what)
    {
        if (_filling)
        {
            return;
        }

        EditDock(change, what);

        // The screen tabs too: their lamps say which screens have a bar, and
        // switching one off left its lamp lit.
        ReloadDocks();
    }

    /// <summary>What this screen's bar is holding but has no room to show.</summary>
    private IReadOnlyList<WidgetConfig> Crowded(MonitorConfig dock) =>
        _docks.Unplaced(dock.StableId);

    /// <summary>What it is holding that is about nothing on this machine today.</summary>
    private IReadOnlyList<WidgetConfig> Quiet(MonitorConfig dock) =>
        _docks.Quiet(dock.StableId);

    /// <summary>
    /// What they are called, for a line that has to name them.
    /// </summary>
    /// <remarks>
    /// "2 are waiting" is a count; "Battery, Wi-Fi" is an answer. The same
    /// kind twice is listed once - two clocks are still "Clock".
    /// </remarks>
    private static string Named(IReadOnlyList<WidgetConfig> widgets) =>
        string.Join(
            ", ",
            widgets
                .Select(w => WidgetCatalog.Find(w.TypeId)?.Name ?? w.TypeId)
                .Distinct(StringComparer.CurrentCulture));

    /// <summary>Takes off the ones named.</summary>
    private void Shed(MonitorConfig dock, IReadOnlyList<WidgetConfig> stranded, string what)
    {
        var gone = stranded.Select(w => w.InstanceId).ToHashSet(StringComparer.Ordinal);

        Rearrange(
            dock.StableId,
            widgets => [.. widgets.Where(w => !gone.Contains(w.InstanceId))],
            what);
    }

    /// <summary>
    /// Puts the bar back to what a new installation gives it.
    /// </summary>
    /// <remarks>
    /// Every widget is made afresh, so nothing carries over from the
    /// arrangement being replaced. It goes on the undo stack like any other
    /// change - this is the largest edit the page offers, and a large edit is
    /// exactly the one people want back.
    /// </remarks>

    /// <summary>
    /// What is on this bar, in the order it stands there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bar itself is the better place to arrange things, and it stays the
    /// better place. But it is not always a reachable place: a bar that hides
    /// has to be held open with the pointer that is doing the dragging, a bar
    /// on the third screen is a long way from this window, a bar 86 points
    /// wide is a small target, and a widget that did not fit is not drawn at
    /// all - so the one gesture that reaches its settings cannot reach it.
    /// </para>
    /// <para>
    /// So the same widgets are also a list. Choosing one here is the same as
    /// right-clicking it there, and the two arrows and the cross do what a
    /// drag and a drag off the bar do.
    /// </para>
    /// </remarks>
    private FrameworkElement BarList(MonitorConfig dock)
    {
        List<WidgetConfig> order = InOrder(dock);

        var rows = new List<FrameworkElement?>();

        // Twins get numbers. Two widgets of one kind are allowed and common,
        // and two rows saying "CPU" leave the arrows aimed by guesswork.
        var seen = new Dictionary<string, int>(StringComparer.CurrentCulture);
        var counts = new Dictionary<string, int>(StringComparer.CurrentCulture);

        List<string> names =
        [
            .. order.Select(w => _docks.Called(dock.StableId, w.InstanceId) ?? NameOf(w))
        ];

        foreach (string n in names)
        {
            counts[n] = counts.TryGetValue(n, out int c) ? c + 1 : 1;
        }

        for (int i = 0; i < order.Count; i++)
        {
            WidgetConfig entry = order[i];
            int at = i;

            string called = names[i];

            if (counts[called] > 1)
            {
                seen[called] = seen.TryGetValue(called, out int nth) ? nth + 1 : 1;
                called = $"{called} \u00b7 {seen[called]}";
            }

            var line = new Grid { ColumnSpacing = 10, Padding = new Thickness(13, 7, 13, 7), MinHeight = 40 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Brush ink = entry.Hidden ? Braun.Tx3 : Braun.Tx;
            line.Children.Add(Braun.Glyph(IconOf(entry), 16, ink));

            var name = new TextBlock
            {
                // The widget standing on the bar, asked by name: the copy
                // built here has never met a sensor, so it would call the
                // roving thermometer "the hottest" while the bar's own says
                // "GPU" - and a person comparing the two counts a widget
                // missing.
                Text = called,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ink,
                TextWrapping = TextWrapping.Wrap,
            };

            Grid.SetColumn(name, 1);
            line.Children.Add(name);

            // Seen without pointing at the row: this one is not on the bar.
            if (entry.Hidden)
            {
                Viewbox mark = Braun.Glyph("ViewOff", 15, Braun.Tx3);
                ToolTipService.SetToolTip(mark, Loc.Tr("ListHidden", "Hidden"));
                Grid.SetColumn(mark, 2);
                line.Children.Add(mark);
            }

            Button Small(string glyph, string tip, Action click, bool danger = false)
            {
                var button = new Button
                {
                    Width = 30,
                    Height = 26,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    Background = Braun.PanelHi,
                    BorderBrush = Braun.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Content = Braun.Glyph(glyph, 13, danger ? Braun.Danger : Braun.Tx2),
                };

                ToolTipService.SetToolTip(button, tip);
                AutomationProperties.SetName(button, tip);
                button.Click += (_, _) => click();

                return button;
            }

            string where = dock.StableId;

            Button up = Small(
                "ArrowUp", Loc.Tr("ListEarlier", "Move up"), () => Shift(where, at, -1));

            Button down = Small(
                "ArrowDown", Loc.Tr("ListLater", "Move down"), () => Shift(where, at, 1));

            // Not offered where it would do nothing: a widget with no slot of
            // its own cannot trade places with one that has.
            up.IsEnabled = at > 0 && entry.Cell >= 0 && order[at - 1].Cell >= 0;
            down.IsEnabled = at < order.Count - 1 && entry.Cell >= 0 && order[at + 1].Cell >= 0;

            Button off = Small(
                "Delete",
                Loc.Tr("ListRemove", "Remove from bar"),
                () => TakeOff(entry, Removing(called)),
                danger: false);

            Button eye = Small(
                entry.Hidden ? "ViewOff" : "View",
                entry.Hidden ? Loc.Tr("ListShow", "Show on the bar") : Loc.Tr("ListHide", "Hide, keeping its place and settings"),
                () => Hide(where, entry, called));

            // The buttons appear when the row is pointed at or when the
            // keyboard reaches them - twelve rows of always-lit keys was the
            // noisiest thing in the window. They lie over the end of the name
            // rather than beside it, so a long name has the whole row, and
            // stay in the tree and tabbable, so nothing is lost to a keyboard.
            var keys = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Padding = new Thickness(8, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = entry.InstanceId == _selectedId ? Braun.Chosen : Braun.CardHi,
                Opacity = 0,
            };

            foreach (Button key in new[] { eye, up, down, off })
            {
                keys.Children.Add(key);
                key.GotFocus += (_, _) => keys.Opacity = 1;
                key.LostFocus += (_, _) => keys.Opacity = 0;
            }

            Grid.SetColumnSpan(keys, 3);
            line.Children.Add(keys);

            if (entry.InstanceId == _selectedId)
            {
                _chosenLine = line;
            }

            // The whole line chooses it, so its own settings appear beside it
            // without anybody having to find it on the screen. Chosen is a
            // filled container, not a text colour: accent-blue text read as a
            // hyperlink, and colour alone is invisible to half the eyes.
            line.Background = entry.InstanceId == _selectedId
                ? Braun.Chosen
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            line.PointerReleased += (_, _) =>
            {
                _selectedId = entry.InstanceId;
                ShowWidgets();
            };

            // And the bar itself says which one this line is about, while
            // the row's own keys light up.
            line.PointerEntered += (_, _) =>
            {
                if (entry.InstanceId != _selectedId)
                {
                    line.Background = Braun.CardHi;
                }

                _docks.Point(dock.StableId, entry.InstanceId);
                keys.Opacity = 1;
            };

            line.PointerExited += (_, _) =>
            {
                if (entry.InstanceId != _selectedId)
                {
                    line.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }

                _docks.Point(dock.StableId, null);
                keys.Opacity = 0;
            };

            rows.Add(line);
        }

        return rows.Count > 0
            ? Braun.Group([.. rows])
            : Braun.Group(Braun.Row(
                Loc.Tr("ListEmpty", "This bar has no widgets."), null, null));
    }

    /// <summary>Takes a widget off the bar's face, or puts it back, leaving its place and settings alone.</summary>
    private void Hide(string stableId, WidgetConfig entry, string name) => Rearrange(
        stableId,
        widgets => [.. widgets.Select(w => w.InstanceId == entry.InstanceId ? w with { Hidden = !entry.Hidden } : w)],
        string.Format(
            CultureInfo.CurrentCulture,
            entry.Hidden ? Loc.Tr("UndoWidgetShown", "showing {0}") : Loc.Tr("UndoWidgetHidden", "hiding {0}"),
            name));

    /// <summary>The offer this widget came from, or null for one the gallery does not list.</summary>
    private WidgetOffer? OfferOf(WidgetConfig entry) => _offers.FirstOrDefault(o => o.Matches(entry));

    /// <summary>The drawing at the head of a widget's line: the one it wears on the bar.</summary>
    private string IconOf(WidgetConfig entry)
    {
        if (entry.TypeId == IconWidget.Type
            && WidgetOptions.Text(entry.Config, "icon") is { } picked
            && IconLibrary.Paths.ContainsKey(picked))
        {
            return picked;
        }

        if (entry.TypeId == ReadingWidget.Type
            && _sensors.Catalog.FirstOrDefault(d => d.Key.Value == WidgetOptions.Text(entry.Config, "sensor")) is { } sensor)
        {
            return ReadingWidget.IconFor(sensor);
        }

        WidgetOffer? offer = OfferOf(entry);
        string icon = offer?.Icon ?? WidgetCatalog.Find(entry.TypeId)?.Icon ?? "Activity";

        // "cpu+temp" wears the icon chosen for "cpu".
        return offer?.Chooses is { } id ? Chosen(id.Split('+')[0], icon) : icon;
    }

    /// <summary>What to call a widget in the list, without drawing it.</summary>
    private string NameOf(WidgetConfig entry)
    {
        WidgetViewModel? widget = Build(entry);

        try
        {
            string said = widget?.Called ?? string.Empty;

            return said.Length > 0
                ? said
                : WidgetCatalog.Find(entry.TypeId)?.Name ?? entry.TypeId;
        }
        finally
        {
            widget?.Dispose();
        }
    }

    /// <summary>
    /// Moves one widget past its neighbour, by trading places.
    /// </summary>
    /// <remarks>
    /// The slots are swapped rather than the order rewritten, so a bar with
    /// deliberate gaps in it keeps them: the two widgets change places and
    /// everything else stays where it was put.
    /// </remarks>
    private void Shift(string stableId, int at, int by)
    {
        // Read now, not from the list the button was built with: the button
        // outlives its page, and a stale copy made the second press compute
        // the same swap again and write it as a fresh change.
        if (_settings.Current.Monitors.FirstOrDefault(m => m.StableId == stableId) is not { } dock)
        {
            return;
        }

        List<WidgetConfig> order = InOrder(dock);

        int to = at + by;

        if (at < 0 || to < 0 || at >= order.Count || to >= order.Count)
        {
            return;
        }

        string moved = order[at].InstanceId;
        string other = order[to].InstanceId;
        int here = order[at].Cell;
        int there = order[to].Cell;

        // One of them has never been placed - a widget added while it had
        // nothing to say, and still waiting for its moment. Trading slots with
        // it would hand a real slot to something invisible and send its
        // neighbour to the end of the bar.
        if (here < 0 || there < 0)
        {
            return;
        }

        Rearrange(
            dock.StableId,
            widgets =>
            [
                .. widgets.Select(w =>
                    w.InstanceId == moved ? w with { Cell = there }
                    : w.InstanceId == other ? w with { Cell = here }
                    : w)
            ],
            Loc.Tr("UndoMoved", "moving a widget"));
    }

    /// <summary>
    /// Gives every other screen the same widgets as this one.
    /// </summary>
    /// <remarks>
    /// The program's first sentence is that each screen has its own bar, and
    /// the price of that was setting each of them up by hand - thirty drags
    /// for three screens, because a widget is put on a bar by dragging it
    /// onto that bar. Copies rather than the same widgets: each bar owns its
    /// own, so taking one off one screen does not take it off the others.
    /// The slots are kept, so a bar arranged in groups arrives in groups; a
    /// narrower screen shuffles them along as it always does.
    /// </remarks>
    private void CopyToOthers()
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        SettingsModel current = _settings.Current;

        var others = current.Monitors
            .Where(m => m.StableId != dock.StableId)
            .ToList();

        if (others.Count == 0)
        {
            return;
        }

        // Carried whole - cells, spans, and the slot count they were written
        // for - and refitted by each receiving bar itself, which is the only
        // party that knows its own slot count and its widgets' widths at its
        // own density. Scaled here by position alone, the copy arrived with
        // gaps where the widths differed.
        Write(
            current with
            {
                Monitors =
                [
                    .. current.Monitors.Select(m => m.StableId == dock.StableId
                        ? m
                        : m with
                        {
                            Widgets = [.. dock.Widgets.Select(w => w.AsNewInstance())],
                            Slots = dock.Slots,
                        })
                ],
            },
            WriteReason.WidgetConfig,
            Loc.Tr("UndoCopied", "copying widgets to other screens"));

        _log.LogInformation(
            "settings.copied from={Monitor} to={Count}", dock.StableId, others.Count);

        ReloadDocks();
    }

    private void ResetDock()
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        _selectedId = null;

        Rearrange(
            dock.StableId,
            _ => DockContents.Default,
            Loc.Tr("UndoReset", "restoring the default bar"));
    }

    /// <summary>
    /// The undo button now on the page, so its label can be changed without
    /// building the page again.
    /// </summary>
    /// <remarks>
    /// A reference to something already in the tree, never something to put
    /// into a new one. Everything this page draws is built fresh with the
    /// page: an element that outlives a rebuild has to be taken off its old
    /// parent before it can be given a new one, and that is a rule easy to
    /// keep and easy to forget - forgetting it once ended the program on
    /// every right-click.
    /// </remarks>
    /// <summary>
    /// One chip per thing that can go on the bar: its icon, its name, and how
    /// many of it the chosen dock already has.
    /// </summary>
    /// <remarks>
    /// A press puts one on the first free slot of that dock's bar - the bar
    /// itself decides which, because only it knows how many slots the screen
    /// has. Nothing is ever refused here: a second temperature, a third copy
    /// of a reading somewhere else along the bar, are all ordinary things to
    /// want. Taking one off is done on the bar, by dragging it off or by its
    /// own right-click menu.
    /// </remarks>
    // How far the gallery's own edge sits inside the frame round it, and the
    // least space left between two cards.
    private const double FrameInset = 13.6;
    private const double MinGap = 16;

    private FrameworkElement Gallery(MonitorConfig dock)
    {
        // One wrap of chips under each part of the machine. Twenty chips in
        // one heap, three of them called "Memory", was the disorder this
        // heading answers; under a heading a chip needs only its own word.
        var shelves = new Dictionary<string, VariableSizedWrapGrid>(StringComparer.Ordinal);

        VariableSizedWrapGrid Shelf(string category)
        {
            if (!shelves.TryGetValue(category, out VariableSizedWrapGrid? shelf))
            {
                shelf = new VariableSizedWrapGrid
                {
                    ItemHeight = 88,
                    ItemWidth = 200,
                    Orientation = Orientation.Horizontal,
                };

                shelves[category] = shelf;
            }

            return shelf;
        }

        var chips = new List<(Border Chip, string Category, string Words)>();
        double widest = 0;

        foreach (WidgetOffer offer in _offers)
        {
            VariableSizedWrapGrid gallery = Shelf(offer.Category);
            int already = dock.Widgets.Count(offer.Matches);

            // What it will look like on the bar, in a small dark plate: the
            // same icon, small name and figure, with an ordinary figure in
            // place of the live one. The name is a caption beside it.
            Border picture = BarSample(offer.Sample ?? WidgetSample.Of(offer.Icon));
            picture.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, picture.DesiredSize.Width);

            // Two lines rather than an ellipsis: "Temperature - the h..."
            // was cut exactly where the meaning began.
            var name = new TextBlock
            {
                Text = offer.Short ?? offer.Name,
                FontSize = 11,
                Foreground = Braun.Tx2,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            };

            // Two rows: the widget as it looks, with the plus beside it at the
            // top right, and under them the name with the count.
            var row = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetRow(name, 1);

            // How many are on this bar already, rather than a tick that only
            // says "yes": two of a thing is allowed, and the number is the
            // only honest way to show it.
            var count = new TextBlock
            {
                Text = already > 0 ? already.ToString(CultureInfo.CurrentCulture) : string.Empty,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Braun.Acc,
            };

            Grid.SetRow(count, 1);
            Grid.SetColumn(count, 1);

            // A plus puts one on the chosen bar and has the bar point at it.
            // A press used to do nothing, on purpose - its result landed on
            // another screen with nothing to watch - and the drag it left as
            // the only way in is a drag between windows, across monitors,
            // sometimes holding a hiding bar open with the same hand. The
            // pointing is what makes the press honest.
            var plus = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Braun.PanelHi,
                BorderBrush = Braun.Acc,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Content = Braun.Glyph("Plus", 12, Braun.Acc),
            };

            ToolTipService.SetToolTip(plus, Loc.Tr("GalleryRow", "All widgets"));

            Grid.SetColumn(plus, 1);
            row.Children.Add(plus);

            WidgetOffer adding = offer;
            plus.Click += (_, _) => AddOffer(adding);

            row.Children.Add(picture);
            row.Children.Add(name);
            row.Children.Add(count);

            // A chip is dragged onto a bar to put one there, and pressed to
            // change the picture it wears. It is not pressed to add one: a
            // press that silently puts a thing on a screen somewhere else is
            // an action with no visible result, and the bar is the place the
            // thing is going, so the bar is where the gesture should end.
            var chip = new Border
            {
                Margin = new Thickness(0, 0, MinGap, 6),
                Padding = new Thickness(8, 8, 8, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Braun.Line,
                Background = Braun.Card,
                Child = row,
                AllowDrop = false,
            };

            // What is picked up is the widget's own picture, not the whole
            // card with its caption, count and plus.
            Carryable(picture, offer);

            ToolTipService.SetToolTip(
                chip,
                offer.Description + "\n" + Loc.Tr(
                    "ChipHint", "Drag a widget onto a bar, or select + to add it to the selected bar."));

            gallery.Children.Add(chip);
            chips.Add((chip, offer.Category, (offer.Name + " " + (offer.Short ?? string.Empty) + " " + offer.Description).ToLowerInvariant()));
        }

        var stack = new StackPanel { Spacing = 0 };
        var headings = new Dictionary<string, TextBlock>(StringComparer.Ordinal);

        // A card is as wide as the widest widget's plate needs, with the plus
        // beside it, and no wider. The cards are then spread so that the space
        // between them and the space at either edge of the frame they sit in
        // are the same; as many go in a row as fit, never fewer than two.
        double card = Math.Ceiling(widest) + 8 + 28 + 18;

        stack.SizeChanged += (_, size) =>
        {
            double room = size.NewSize.Width + 2 * FrameInset;
            int columns = Math.Max(2, (int)((room - MinGap) / (card + MinGap)));

            // Whole points, and a point to spare on the shelf: the wrap grid
            // fits as many cells as its width holds after rounding, and three
            // cells of 214.5 rounded to 215 did not fit in 643.5 - the third
            // card went to the next row on a window just as wide as needed.
            double gap = Math.Floor((room - columns * card) / (columns + 1));
            double spare = room - columns * card - (columns + 1) * gap;

            foreach (VariableSizedWrapGrid shelf in shelves.Values)
            {
                shelf.ItemWidth = card + gap;
                shelf.Margin = new Thickness(gap + Math.Floor(spare / 2) - FrameInset, 0, 0, 0);
                shelf.Width = columns * (card + gap) + 1;
            }

            foreach (var entry in chips)
            {
                entry.Chip.Margin = new Thickness(0, 0, gap, 6);
            }
        };

        foreach ((string id, string heading) in WidgetCatalog.Categories)
        {
            if (!shelves.TryGetValue(id, out VariableSizedWrapGrid? shelf))
            {
                continue;
            }

            TextBlock caption = Braun.Micro(heading + "  " + shelf.Children.Count.ToString(CultureInfo.CurrentCulture));
            caption.Margin = new Thickness(2, 6, 0, 4);
            stack.Children.Add(caption);
            stack.Children.Add(shelf);
            headings[id] = caption;
        }

        // A search through the whole catalogue: what matches stays, every shelf
        // with nothing left under it goes with its heading. It looks at the
        // name, the short caption and the description, in any case.
        var search = new TextBox
        {
            PlaceholderText = Loc.Tr("GallerySearch", "Search widgets"),
            Margin = new Thickness(0, 0, 8, 4),
        };

        search.TextChanged += (_, _) =>
        {
            string wanted = search.Text.Trim().ToLowerInvariant();

            foreach ((Border chip, string category, string words) in chips)
            {
                chip.Visibility = wanted.Length == 0 || words.Contains(wanted, StringComparison.Ordinal)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            foreach ((string category, VariableSizedWrapGrid shelf) in shelves)
            {
                bool any = chips.Any(c => c.Category == category && c.Chip.Visibility == Visibility.Visible);
                shelf.Visibility = any ? Visibility.Visible : Visibility.Collapsed;

                if (headings.TryGetValue(category, out TextBlock? caption))
                {
                    caption.Visibility = shelf.Visibility;
                }
            }
        };

        var whole = new StackPanel { Spacing = 2 };
        whole.Children.Add(search);
        whole.Children.Add(stack);

        return whole;
    }

    /// <summary>
    /// A widget as it looks on the bar: a small dark plate with its icons, and
    /// the small name over the figure the way a full-size bar writes them.
    /// </summary>
    private static Border BarSample(WidgetSample sample)
    {
        var line = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };

        foreach (string icon in sample.Icons)
        {
            var path = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = IconRow.Draw(icon),
                Stroke = Braun.Tx,
                StrokeThickness = 1.7,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };

            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(path);
            line.Children.Add(new Viewbox { Width = 18, Height = 18, Child = canvas });
        }

        if (sample.Figure.Length > 0)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            if (sample.Label.Length > 0)
            {
                text.Children.Add(new TextBlock { Text = sample.Label, FontSize = 9, Foreground = Braun.Tx3, LineHeight = 10 });
            }

            text.Children.Add(new TextBlock { Text = sample.Figure, FontSize = 13, Foreground = Braun.Tx, LineHeight = 15 });
            line.Children.Add(text);
        }

        return new Border
        {
            Height = 38,
            MinWidth = 56,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            // Darker than the chip it sits on, the way the bar is darker than
            // the desktop round it.
            Background = new SolidColorBrush(Braun.Theme != ElementTheme.Light
                ? Windows.UI.Color.FromArgb(0x70, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0x1A, 0x00, 0x00, 0x00)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = line,
        };
    }

    /// <summary>
    /// A widget's picture in the gallery, carried to a bar with the pointer
    /// held: the bar under the pointer lights the slots it would take, and
    /// letting go there puts it on them.
    /// </summary>
    /// <remarks>
    /// Carried by hand rather than through Windows' drag and drop. That one
    /// draws a "will not go here" sign beside the pointer over everything
    /// that refuses the drop - the desktop between this window and the bar -
    /// and the sign sat over the very bar somebody was aiming at. Held, the
    /// pointer still reports where it is when it leaves this window. The
    /// widget's picture goes with it, as it did under Windows' drag; over a
    /// bar it steps aside for the slots it would take, which are the answer
    /// to "here?".
    /// </remarks>
    private void Carryable(UIElement picture, WidgetOffer offer)
    {
        WidgetConfig? carried = null;
        (int X, int Y) from = default;
        bool held = false;
        int presses = 0;
        Mcd.Interop.Windowing.Ghost? ghost = null;

        void Drop()
        {
            ghost?.Dispose();
            ghost = null;
        }

        // Taken at the press, so it is ready by the time the hand moves.
        async void Photograph(Windows.Foundation.Point at, int press)
        {
            try
            {
                var shot = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await shot.RenderAsync(picture);
                byte[] pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions
                    .ToArray(await shot.GetPixelsAsync());

                // Only for the press it was taken for, while it is still held:
                // two quick presses gave two pictures, and the first was left
                // on the screen for good.
                if (!held || press != presses)
                {
                    return;
                }

                double scale = picture.XamlRoot.RasterizationScale;
                ghost?.Dispose();
                ghost = new Mcd.Interop.Windowing.Ghost(
                    pixels, shot.PixelWidth, shot.PixelHeight, (int)(at.X * scale), (int)(at.Y * scale));
            }
            catch (Exception e)
            {
                // Carried without its picture, which still works.
                _log.LogWarning(e, "settings.carry picture not taken");
            }
        }

        picture.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(picture).Properties.IsLeftButtonPressed)
            {
                return;
            }

            held = picture.CapturePointer(e.Pointer);
            from = Mcd.Interop.Windowing.WindowFrame.CursorAt();
            carried = null;
            e.Handled = true;

            if (held)
            {
                Photograph(e.GetCurrentPoint(picture).Position, ++presses);
            }
        };

        picture.PointerMoved += (_, _) =>
        {
            if (!held)
            {
                return;
            }

            (int x, int y) = Mcd.Interop.Windowing.WindowFrame.CursorAt();

            // A few pixels of a shaking hand are not a journey.
            if (carried is null)
            {
                if (Math.Abs(x - from.X) + Math.Abs(y - from.Y) < 8)
                {
                    return;
                }

                carried = offer.Make();
            }

            if (_docks.Carry(x, y, carried))
            {
                ghost?.Hide();
            }
            else
            {
                ghost?.MoveTo(x, y);
            }
        };

        picture.PointerReleased += (_, e) =>
        {
            if (!held)
            {
                return;
            }

            held = false;
            Drop();

            if (carried is { } entry)
            {
                (int x, int y) = Mcd.Interop.Windowing.WindowFrame.CursorAt();
                bool placed = _docks.Deliver(x, y, entry);
                _log.LogInformation("settings.carried {Widget} placed={Placed}", entry.TypeId, placed);
            }

            carried = null;
            picture.ReleasePointerCapture(e.Pointer);
        };

        // Taken away - another window, Escape, the system - mid-journey.
        picture.PointerCaptureLost += (_, _) =>
        {
            if (held)
            {
                held = false;
                carried = null;
                Drop();
                _docks.EndCarry();
            }
        };
    }

    /// <summary>Puts one of these on the chosen bar, and has the bar point at it.</summary>
    private void AddOffer(WidgetOffer offer)
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        WidgetConfig made = offer.Make();

        Rearrange(
            dock.StableId,
            widgets => [.. widgets, made],
            string.Format(CultureInfo.CurrentCulture, Loc.Tr("UndoAdded", "adding {0}"), offer.Name));

        Flash(dock.StableId, made.InstanceId);
    }

    /// <summary>
    /// Offers the pictures this reading can be drawn with.
    /// </summary>
    /// <remarks>
    /// The picture belongs to the reading rather than to one widget: every
    /// processor gauge on every bar wears the same one. That is why this is
    /// reached from the thing being drawn rather than from a page of its own.
    /// </remarks>
    private void PickPicture(string id, FrameworkElement at)
    {
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(4) };

        var flyout = new Flyout { Content = panel, XamlRoot = Content.XamlRoot };

        string wearing = _settings.Current.App.Icons.TryGetValue(id, out string? worn)
            ? worn
            : Mcd.App.Widgets.IconChoices.Known.FirstOrDefault(k => k.Id == id).Fallback ?? string.Empty;

        panel.Children.Insert(0, Mcd.App.Widgets.IconPicker.Build(wearing, picked =>
        {
            ChoosePicture(id, picked);
            flyout.Hide();
        }));

        // And a way back. A picture chosen by accident could not be
        // un-chosen: the list offers two thousand drawings and none of them
        // is "the one it came with".
        if (_settings.Current.App.Icons.ContainsKey(id))
        {
            panel.Children.Add(Braun.Action(
                Loc.Tr("IconDefault", "Default icon"),
                () =>
                {
                    ForgetPicture(id);
                    flyout.Hide();
                },
                "Undo"));
        }

        flyout.ShowAt(at);
    }

    /// <summary>Forgets a chosen picture, so the reading wears its own again.</summary>
    private void ForgetPicture(string id)
    {
        SettingsModel current = _settings.Current;

        Write(
            current with
            {
                App = current.App with { Icons = current.App.Icons.Remove(id) },
            },
            WriteReason.UserAction,
            Loc.Tr("UndoIcon", "changing an icon"));

        _log.LogInformation("settings.icon {Id} default", id);
        ReloadDocks();
        RefreshLook();
    }

    /// <summary>Writes down which picture a reading is drawn with.</summary>
    private void ChoosePicture(string id, string icon)
    {
        SettingsModel current = _settings.Current;

        Write(
            current with
            {
                App = current.App with { Icons = current.App.Icons.SetItem(id, icon) },
            },
            WriteReason.UserAction,
            Loc.Tr("UndoIcon", "changing an icon"));

        _log.LogInformation("settings.icon {Id} {Icon}", id, icon);
        ReloadDocks();
        RefreshLook();
    }

    /// <summary>The controls of the chosen widget's own settings, and whose they are.</summary>
    private FrameworkElement? _inspectorEditor;

    private string _inspectorFor = string.Empty;

    /// <summary>
    /// Chooses a widget on the widgets page and presses a switch in its own
    /// settings, the way a person does. For the unattended check: a switch
    /// that wrote to the widget chosen before this one changed a chip nobody
    /// was looking at.
    /// </summary>
    /// <summary>
    /// Chooses the first pinned program on the widgets page and opens the
    /// list of icons to change its picture to, as pressing "Change" does.
    /// For the unattended check.
    /// </summary>
    /// <param name="search">Typed into the search box once it is open, or empty.</param>
    private Microsoft.UI.Xaml.Controls.VariableSizedWrapGrid? _pickerGrid;

    private TextBox? _pickerBox;

    /// <summary>Types into the open picker's search box, as a person does. For the unattended check.</summary>
    public void TypeInPicker(string text)
    {
        if (_pickerBox is not null)
        {
            _pickerBox.Text = text;
        }
    }

    /// <summary>How many icons the open picker is showing. For the unattended check.</summary>
    public int PickerShows() => _pickerGrid?.Children.Count ?? -1;

    public string OpenIconPicker(string search)
    {
        if (Dock() is not { } dock
            || dock.Widgets.FirstOrDefault(w => w.TypeId == Mcd.App.Widgets.IconWidget.Type) is not { } pinned)
        {
            return "no pinned program";
        }

        // The button on the page in front of the person, not in an editor
        // that was built and never shown: a flyout opened from the second
        // has nowhere to appear.
        static Button? FindChange(DependencyObject at)
        {
            for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(at); i++)
            {
                DependencyObject child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(at, i);

                if (child is Button { Flyout: not null, ActualWidth: > 0 } found)
                {
                    return found;
                }

                if (FindChange(child) is { } deeper)
                {
                    return deeper;
                }
            }

            return null;
        }

        Button? change = FindChange(Content);

        if (change is null)
        {
            return "no Change button";
        }

        change.Flyout.ShowAt(change);

        if (search.Length > 0
            && change.Flyout is Flyout { Content: StackPanel content }
            && content.Children.Count > 0
            && content.Children[0] is StackPanel picker
            && picker.Children[0] is Grid header
            && header.Children[1] is TextBox box)
        {
            _pickerGrid = (picker.Children[1] as ScrollViewer)?.Content as Microsoft.UI.Xaml.Controls.VariableSizedWrapGrid;
            _pickerBox = box;
        }

        return $"opened for {pinned.InstanceId[..8]}, open={change.Flyout.IsOpen}, at {change.ActualWidth}x{change.ActualHeight}, root={change.XamlRoot is not null}";
    }

    /// <summary>
    /// The first gauge of the bar hidden, or brought back, by the page's own
    /// key, for the unattended check.
    /// </summary>
    public string RehearseHide()
    {
        if (Dock() is not { } dock
            || dock.Widgets.FirstOrDefault(w => w.TypeId == GaugeWidget.Type) is not { } entry)
        {
            return "no gauge";
        }

        Hide(dock.StableId, entry, GaugeWidget.Known[0].Label);

        WidgetConfig now = Dock()!.Widgets.First(w => w.InstanceId == entry.InstanceId);
        return $"hidden={now.Hidden} cell={now.Cell} unplaced={_docks.Unplaced(dock.StableId).Count}";
    }

    /// <summary>The last change taken back by the window's own key, for the same check.</summary>
    public void RehearseUndo() => DoUndo();

    /// <summary>The style or the theme changed by the page's own key, for the unattended check.</summary>
    public void RehearseLook(string? style = null, string? theme = null) => ApplyLook(theme, style: style);

    public string RehearseSwitch(string reading, int pill)
    {
        if (Dock() is not { } dock)
        {
            return "no dock";
        }

        WidgetConfig[] gauges =
        [
            .. dock.Widgets.Where(w => w.TypeId == Mcd.App.Widgets.GaugeWidget.Type
                && (Mcd.App.Widgets.WidgetOptions.Text(w.Config, "reading") ?? "cpu") == reading)
        ];

        if (gauges.Length == 0)
        {
            return $"no {reading} gauge";
        }

        _selectedId = gauges[0].InstanceId;
        ShowWidgets();

        var pills = new List<Button>();

        void Find(DependencyObject at)
        {
            if (at is not Panel panel)
            {
                return;
            }

            foreach (UIElement child in panel.Children)
            {
                if (child is Button found)
                {
                    pills.Add(found);
                }

                Find(child);
            }
        }

        Find(_inspectorEditor!);

        if (pill >= pills.Count)
        {
            return $"editor for {Short(_inspectorFor)} has {pills.Count} switches";
        }

        if (pill >= 0)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(pills[pill]);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
        }

        return $"chose {Short(_selectedId!)}, editor for {Short(_inspectorFor)}, pressed {pill} of {pills.Count}: "
            + string.Join(
                " ",
                Dock()!.Widgets
                    .Where(w => w.TypeId == Mcd.App.Widgets.GaugeWidget.Type)
                    .Select(w => $"{Short(w.InstanceId)}="
                        + (w.Config is { } json ? Compact(json.GetRawText()) : "null")));
    }

    /// <summary>
    /// One line of JSON, for a log line: written out again without
    /// indentation, so the spaces inside values - a program's name, a path
    /// under Program Files - survive.
    /// </summary>
    private static string Compact(string json) =>
        System.Text.Json.Nodes.JsonNode.Parse(json)?.ToJsonString(Unescaped) ?? "null";

    /// <summary>Names as written - "Документы" - not as a line of escapes.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Unescaped = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The first eight characters of a widget's id, or the whole of a shorter one.</summary>
    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    /// <summary>
    /// The chosen widget: how it looks on the bar, what it does, its own
    /// settings. Null on a bar with nothing on it.
    /// </summary>
    private FrameworkElement? Inspector(MonitorConfig dock)
    {
        WidgetConfig? entry = dock.Widgets.FirstOrDefault(w => w.InstanceId == _selectedId);

        _inspected?.Dispose();
        _inspected = null;
        _picture?.Dispose();
        _picture = null;

        if (entry is null)
        {
            return null;
        }

        _inspected = Build(entry);

        string id = entry.InstanceId;

        FrameworkElement? editor = _inspected?.CreateEditor(
            options => OnInspectorConfigured(id, options));

        _inspectorEditor = editor;
        _inspectorFor = id;

        _pictureAt = new Border { Child = Picture(dock, entry) };

        var about = new StackPanel { Spacing = 10, Padding = new Thickness(13, 13, 13, 13) };
        about.Children.Add(_pictureAt);
        about.Children.Add(new TextBlock
        {
            Text = OfferOf(entry)?.Description ?? WidgetCatalog.Find(entry.TypeId)?.Description ?? string.Empty,
            FontSize = 12,
            Foreground = Braun.Tx3,
            TextWrapping = TextWrapping.Wrap,
        });

        if (editor is not null)
        {
            about.Children.Add(editor);
        }

        // A pin has nothing to go back to: its name and its picture came with
        // the program it starts.
        _reset = entry.TypeId == IconWidget.Type || editor is null
            ? null
            : Braun.Action(Loc.Tr("WidgetReset", "Restore defaults"), ResetSelected, "Undo");

        var keys = new StackPanel { Spacing = 8, Padding = new Thickness(13, 13, 13, 13) };

        if (_reset is not null)
        {
            AutomationProperties.SetName(_reset, Loc.Tr("WidgetReset", "Restore defaults"));
            keys.Children.Add(_reset);
            Resettable(entry);
        }

        keys.Children.Add(Braun.Action(Loc.Tr("RemoveFromBar", "Remove from bar"), RemoveSelected, "Delete"));

        var column = new StackPanel();
        column.Children.Add(Braun.Heading("Sliders", Loc.Tr("WidgetOptions", "Widget settings")));
        column.Children.Add(Braun.Group(about, keys));

        return column;
    }

    /// <summary>The chosen widget drawn as the bar draws it, live, and what holds it.</summary>
    private WidgetHost? _picture;

    private Border _pictureAt = new();

    private Button? _reset;

    /// <summary>
    /// The chosen widget itself on a dark plate, with its figures moving, so a
    /// setting shows what it does where it is changed.
    /// </summary>
    /// <remarks>
    /// Built from the same context, template and length as the one on the bar.
    /// It takes no pointer: the buttons of a player's picture are not buttons.
    /// One with nothing to show just now - a player with nothing playing - is
    /// drawn as the gallery draws it.
    /// </remarks>
    private Border Picture(MonitorConfig dock, WidgetConfig entry)
    {
        _picture?.Dispose();
        _picture = null;

        FrameworkElement shown = BarSample(OfferOf(entry)?.Sample ?? WidgetSample.Of(IconOf(entry)));

        if (Application.Current.Resources.TryGetValue(entry.TypeId, out object found)
            && found is DataTemplate template
            && WidgetCatalog.Create(_docks.Context(dock), entry) is { } widget)
        {
            widget.Orientation = Mcd.App.Dock.DockMetrics.IsHorizontal(dock.Edge) ? Orientation.Horizontal : Orientation.Vertical;
            widget.Density = dock.Density;
            widget.Edge = dock.Edge;

            _picture = new WidgetHost(_log, widget, template)
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,

                // Said outright: a template's own brushes otherwise come out
                // in Windows' theme where the window wears the other one.
                RequestedTheme = Root.ActualTheme,
            };

            _picture.Attach();
            TickPicture();

            if (widget.Matters)
            {
                shown = _picture;
            }
            else
            {
                _picture.Dispose();
                _picture = null;
            }
        }

        shown.HorizontalAlignment = HorizontalAlignment.Center;

        return new Border
        {
            MinHeight = 76,
            Padding = new Thickness(12, 12, 12, 12),
            CornerRadius = new CornerRadius(8),
            Background = Braun.Sunk,
            Child = shown,
        };
    }

    /// <summary>One second of the picture's life.</summary>
    private void TickPicture()
    {
        if (_picture is null)
        {
            return;
        }

        _picture.Tick(_sensors.Current);

        if (_picture.Widget.Orientation == Orientation.Horizontal)
        {
            _picture.Width = _picture.Widget.Length();
        }
        else
        {
            _picture.Height = _picture.Widget.Length();
        }
    }

    /// <summary>
    /// The settings this widget would have had it just been added. What it is
    /// about - which reading, which sensor - is not a setting to lose.
    /// </summary>
    private System.Text.Json.JsonElement? Fresh(WidgetConfig entry)
    {
        if (OfferOf(entry) is { } offer)
        {
            return offer.Make().Config;
        }

        (string, System.Text.Json.Nodes.JsonNode?)[] kept =
        [
            .. new[] { "reading", "sensor", "unit" }
                .Where(name => WidgetOptions.Text(entry.Config, name) is not null)
                .Select(name => (name, (System.Text.Json.Nodes.JsonNode?)WidgetOptions.Text(entry.Config, name))),
        ];

        return kept.Length > 0 ? WidgetJson.Object(kept) : null;
    }

    /// <summary>Lights the way back only while there is something to go back from.</summary>
    private void Resettable(WidgetConfig entry)
    {
        if (_reset is null)
        {
            return;
        }

        _reset.IsEnabled = Compact(entry.Config?.GetRawText() ?? "null") != Compact(Fresh(entry)?.GetRawText() ?? "null");
        _reset.Opacity = _reset.IsEnabled ? 1 : 0.45;
    }

    /// <summary>Puts the chosen widget's own settings back to how it came.</summary>
    private void ResetSelected()
    {
        if (Dock() is not { } dock
            || dock.Widgets.FirstOrDefault(w => w.InstanceId == _selectedId) is not { } entry)
        {
            return;
        }

        Rearrange(
            dock.StableId,
            widgets => [.. widgets.Select(w => w.InstanceId == entry.InstanceId ? w with { Config = Fresh(entry) } : w)],
            Loc.Tr("UndoWidgetReset", "restoring a widget's defaults"));
    }

    /// <summary>
    /// The list and the picture after a setting was changed. The editor stays:
    /// somebody is typing into it.
    /// </summary>
    private void Reflect(string id)
    {
        if (_inspectorFor != id
            || Dock() is not { } dock
            || dock.Widgets.FirstOrDefault(w => w.InstanceId == id) is not { } entry)
        {
            return;
        }

        _barList.Child = BarList(dock);
        _pictureAt.Child = Picture(dock, entry);
        Resettable(entry);
    }

    private void OnInspectorConfigured(string id, System.Text.Json.JsonElement? options)
    {
        if (Dock() is not { } dock)
        {
            return;
        }

        // Which widget, and what it now says. Without this line a report of
        // "I changed one widget and another one moved" cannot be told from
        // "I changed the one I had chosen before".
        _log.LogInformation(
            "settings.widget {Id} {Was} -> {Now}",
            Short(id),
            Compact(dock.Widgets.FirstOrDefault(w => w.InstanceId == id)?.Config?.GetRawText() ?? "null"),
            Compact(options?.GetRawText() ?? "null"));

        Rearrange(
            dock.StableId,
            widgets => [.. widgets.Select(w => w.InstanceId == id ? w with { Config = options } : w)],
            Loc.Tr("UndoOptions", "changing widget options"),
            rebuild: false);

        // The editor's next change starts from this one, not from what the
        // widget was when the editor was built: a critical point set after a
        // warning point used to take the warning point back.
        foreach (WidgetViewModel? edited in new[] { _inspected, _pinShown })
        {
            if (edited?.InstanceId == id)
            {
                edited.Entry = edited.Entry with { Config = options };
            }
        }

        // After the bar has taken the change: the list asks it for names.
        Soon(() => Reflect(id), DispatcherQueuePriority.Low);
    }

    /// <summary>Takes the chosen widget off the bar.</summary>
    private void RemoveSelected()
    {
        if (_selectedId is not { } id || Dock() is not { } dock
            || dock.Widgets.FirstOrDefault(w => w.InstanceId == id) is not { } entry)
        {
            return;
        }

        TakeOff(entry, Loc.Tr("UndoRemovedOne", "removing a widget"));
    }

    /// <summary>One round of updating whatever this window is showing.</summary>
    private void Tick()
    {
        if (SensorsSection.Visibility == Visibility.Visible)
        {
            ShowReadings();
        }

        // The plan is anybody's to change, and nobody has to say so.
        RefreshProcessor();

        // The widgets page, while it is open, follows what can be read: the
        // moment a temperature appears its widgets are on offer, without
        // leaving the page and coming back.
        if (WidgetsSection.Visibility == Visibility.Visible)
        {
            int offered = _sensors.Catalog.Count(WidgetCatalog.Offered);

            if (_readingsOffered != offered)
            {
                _readingsOffered = offered;
                ShowWidgets();
            }

            TickPicture();
        }
    }

    private int _readingsOffered = -1;

    /// <summary>
    /// Writes the settings and remembers that this window did it.
    /// </summary>
    /// <remarks>
    /// Without the mark, every change made here comes back through the
    /// watcher as a change made elsewhere, and lands on the undo stack twice.
    /// </remarks>
    private void Write(
        SettingsModel model, WriteReason reason, string? what = null, string? where = null)
    {
        _mine = model;

        // Announced only when something changed: a toast offering to undo a
        // change that never happened takes back an older one instead.
        if (_settings.Commit(model, reason, what, where) && what is not null)
        {
            Say(what);
        }
    }

    /// <summary>
    /// Says what just happened, with the way back beside it.
    /// </summary>
    /// <remarks>
    /// Five seconds, then gone. The undo itself never went anywhere; what
    /// was missing was the sentence that says a thing happened and can be
    /// taken back - without it a button that did its job looked like a
    /// button that did nothing.
    /// </remarks>
    private void Say(string what)
    {
        _said = what;

        ToastText.Text = string.Format(
            CultureInfo.CurrentCulture, Loc.Tr("ToastDone", "Done: {0}"), what);

        ToastAction.Content = Braun.Action(
            Loc.Tr("ToastUndo", "Undo"),
            () =>
            {
                Toast.Visibility = Visibility.Collapsed;
                DoUndo();
            },
            "Undo");

        Toast.Visibility = Visibility.Visible;
        _toast.Stop();
        _toast.Start();
    }

    /// <summary>The last change announced, by identity, so a change is announced once.</summary>
    private string? _said;

    private readonly DispatcherQueueTimer _toast;

    /// <summary>Has the bar point at one widget for a moment, then let go.</summary>
    private void Flash(string stableId, string instanceId)
    {
        _docks.Point(stableId, instanceId);
        _flash.Stop();
        _flash.Start();
    }

    private readonly DispatcherQueueTimer _flash;

    /// <summary>Puts the settings back to before the last change.</summary>
    private void DoUndo()
    {
        // Read before the undo, which pops it off the stack.
        string? where = _settings.UndoWhere;

        if (!_settings.Undo())
        {
            return;
        }

        // The undo is this window's own change: not announced back to it as
        // somebody else's, which said "Done:" about the change before it.
        _mine = _settings.Current;
        _said = _settings.UndoWhat;

        // Shown, not only done. A change taken back on a screen the window is
        // not looking at moves nothing anybody can see, and a button that
        // appears to do nothing is a button people press again.
        if (where is not null && where != _editing
            && _settings.Current.Monitors.Any(m => m.StableId == where))
        {
            _editing = where;
        }

        // The appearance too: a theme taken back is a theme this window was
        // still wearing.
        Root.RequestedTheme = Appearance.Of(_settings.Current.App.Theme);
        Skin.Wear(_settings.Current.App.Style);
        Repaint();
    }

    /// <summary>"removing Clock": what a removal is called on the undo button.</summary>
    private static string Removing(string name) =>
        string.Format(CultureInfo.CurrentCulture, Loc.Tr("UndoRemoved", "removing {0}"), name);

    /// <summary>Builds a widget's view model, to ask it about itself.</summary>
    private WidgetViewModel? Build(WidgetConfig entry) => WidgetCatalog.Create(
        new WidgetContext(
            _sensors,
            new IconChoices(_settings.Current.App.Icons),
            new SensorNames(_settings.Current.Sensors.Names),
            _log),
        entry);

    /// <summary>
    /// Starts the program again, for the change that only takes at a start.
    /// </summary>
    /// <remarks>
    /// Through a shell one-liner that waits a beat: a copy started while this
    /// one still holds the single-instance mutex would only signal it and
    /// leave. Not pretty, but honest about what a restart is.
    /// </remarks>
    /// <summary>Graphite body, or cream on the light theme - the Braun ground.</summary>
    private void PaintBody()
    {
        // The tiles are built in code and cannot reach this window's own
        // dictionary, so they are told which way round the palette goes.
        Braun.Theme = Root.ActualTheme;

        // The window's own buttons go by the theme Windows is in until they
        // are told: white on the cream body.
        AppWindow.TitleBar.PreferredTheme = Root.ActualTheme == ElementTheme.Light
            ? Microsoft.UI.Windowing.TitleBarTheme.Light
            : Microsoft.UI.Windowing.TitleBarTheme.Dark;
        PaintGround();
    }

    /// <summary>
    /// Everything drawn from the settings and the palette, drawn again.
    /// </summary>
    /// <remarks>
    /// The pages are built in code with brushes picked for one theme, so a
    /// change of theme - chosen here, taken back, imported, or Windows'
    /// own - left every page but the one it was chosen on in the old colours:
    /// dark cards on a cream ground.
    /// </remarks>
    private void Repaint()
    {
        PaintBody();

        // Made with the window, before the settings say which theme it wears.
        Kinds();

        if (!Root.IsLoaded)
        {
            return;
        }

        RefreshLook();
        ReloadDocks();
        ShowPresets();
        ShowGeneral();
        ShowProcessor();
        ShowAbout();
        _sourcesShown = string.Empty;
        ShowSources();
    }

    /// <summary>Puts a style on the program, and on this window at once.</summary>
    private void Wear(string style)
    {
        string worn = Skin.Worn;
        Skin.Wear(style);

        if (Skin.Worn != worn)
        {
            Repaint();
        }
    }

    /// <summary>
    /// The ground of the window, and the brushes the page's own markup draws
    /// with: glass has other colours for them, and real acrylic behind.
    /// </summary>
    private void PaintGround()
    {
        bool light = Root.ActualTheme == ElementTheme.Light;

        bool acrylic = Skin.Glass
            && Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported()
            && !Skin.Contrast;

        if (acrylic != SystemBackdrop is not null)
        {
            SystemBackdrop = acrylic ? new Mcd.App.Dock.ThinAcrylicBackdrop() : null;
        }

        Root.Background = !acrylic ? Braun.Bg : new SolidColorBrush(light
            ? Windows.UI.Color.FromArgb(0xCC, 0xF3, 0xF5, 0xF8)
            : Windows.UI.Color.FromArgb(0xC7, 0x0E, 0x11, 0x17));

        if (Root.Resources.ThemeDictionaries[light ? "Light" : "Default"] is not ResourceDictionary markup)
        {
            return;
        }

        foreach ((string key, Brush glass) in new[]
        {
            // Opaque: the notice over the page is made of it.
            ("BraunPanelHi", new SolidColorBrush(light
                ? Windows.UI.Color.FromArgb(0xFF, 0xF6, 0xF7, 0xF9)
                : Windows.UI.Color.FromArgb(0xFF, 0x24, 0x2A, 0x33))),
            ("BraunCard", Braun.Card),
            ("BraunLine", Braun.Line),
            ("BraunLineHi", Braun.LineHi),
            ("BraunTx", Braun.Tx),
            ("BraunTx2", Braun.Tx2),
            ("BraunTx3", Braun.Tx3),
            ("NavigationViewDefaultPaneBackground", new SolidColorBrush(Microsoft.UI.Colors.Transparent)),
            ("NavigationViewContentGridBorderBrush", Braun.Line),
        })
        {
            if (markup[key] is SolidColorBrush drawn)
            {
                // What the markup says, kept for the way back.
                _markup.TryAdd((key, light), drawn.Color);
                drawn.Color = Skin.Glass ? ((SolidColorBrush)glass).Color : _markup[(key, light)];
            }
        }
    }

    private readonly Dictionary<(string Key, bool Light), Windows.UI.Color> _markup = [];

    private void Restart()
    {
        if (Environment.ProcessPath is not { } exe)
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c ping -n 3 127.0.0.1 >nul & start \"\" \"{exe}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
        });

        _log.LogInformation("settings.restart requested");
        _onExit();
    }

    private static Windows.UI.Color Swatch(string text)
    {
        string hex = text.TrimStart('#');

        if (hex.Length == 6)
        {
            hex = "FF" + hex;
        }

        return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint argb)
            ? Windows.UI.Color.FromArgb(
                (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)
            : Windows.UI.Color.FromArgb(255, 32, 32, 32);
    }

    /// <summary>
    /// A hand of swatches and one slider, or the file picker - whichever the
    /// chosen background needs.
    /// </summary>
    private async Task PickBackdrop()
    {
        AppSettings app = _settings.Current.App;

        if (app.Backdrop == "colour")
        {
            // A hand of swatches and one slider, the way Master Audio Switcher
            // offers colours - not a colour laboratory. The slider is how
            // see-through the bar is; the swatch is its hue.
            Windows.UI.Color current0 = Swatch(app.BackdropColour);

            string[] swatches =
            [
                "#1C1F24", "#23272D", "#101014", "#2D3748", "#1E3A5F", "#14484F",
                "#1F3D2B", "#4A1E2A", "#322450", "#F26A21", "#EDEAE3", "#F7F5F1",
            ];

            var grid = new Microsoft.UI.Xaml.Controls.VariableSizedWrapGrid
            {
                Orientation = Orientation.Horizontal,
                MaximumRowsOrColumns = 6,
                ItemWidth = 36,
                ItemHeight = 36,
            };

            var slider = new Slider
            {
                Header = Loc.Tr("SeeThroughHeader", "Transparency"),
                Minimum = 5,
                Maximum = 100,
                StepFrequency = 5,
                Value = Math.Round(current0.A / 255.0 * 100),
            };

            Windows.UI.Color hue = current0;

            void Save()
            {
                byte a = (byte)Math.Round(slider.Value / 100 * 255);
                string chosen = $"#{a:X2}{hue.R:X2}{hue.G:X2}{hue.B:X2}";

                SettingsModel now = _settings.Current;
                Write(
                    now with { App = now.App with { BackdropColour = chosen } },
                    WriteReason.UserAction,
                    Loc.Tr("UndoLook", "changing the appearance"));

                _log.LogInformation("settings.backdrop colour={Colour}", chosen);
                RefreshLook();
            }

            foreach (string hex in swatches)
            {
                Windows.UI.Color c = Swatch(hex);

                var chip = new Button
                {
                    Width = 30,
                    Height = 30,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Braun.Line,
                    Background = new SolidColorBrush(c),
                };

                chip.Click += (_, _) => { hue = c; Save(); };
                grid.Children.Add(chip);
            }

            slider.ValueChanged += (_, _) => Save();

            var flyout = new Flyout
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    MinWidth = 220,
                    Children = { grid, slider },
                },
            };

            // Anchored on the page rather than on the button: the row that
            // holds it is rebuilt whenever the colour changes, so the button
            // this was opened from does not outlive the first swatch clicked.
            flyout.ShowAt(LookBody);
            return;
        }

        try
        {
            var open = new Windows.Storage.Pickers.FileOpenPicker();

            WinRT.Interop.InitializeWithWindow.Initialize(
                open, WinRT.Interop.WindowNative.GetWindowHandle(this));

            open.FileTypeFilter.Add(".png");
            open.FileTypeFilter.Add(".jpg");
            open.FileTypeFilter.Add(".jpeg");
            open.FileTypeFilter.Add(".bmp");
            open.FileTypeFilter.Add(".webp");

            if (await open.PickSingleFileAsync() is not { } file)
            {
                return;
            }

            SettingsModel current = _settings.Current;
            Write(
                current with { App = current.App with { BackdropImage = file.Path } },
                WriteReason.UserAction,
                Loc.Tr("UndoLook", "changing the appearance"));

            _log.LogInformation("settings.backdrop image={Image}", file.Path);
            RefreshLook();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "settings.backdrop could not open the file picker");
        }
    }

    /// <summary>The one place a dock's layout is written.</summary>
    private void Rearrange(
        string stableId,
        Func<ImmutableArray<WidgetConfig>, ImmutableArray<WidgetConfig>> change,
        string what,
        bool rebuild = true)
    {
        SettingsModel current = _settings.Current;

        Write(
            current with
            {
                Monitors =
                [
                    .. current.Monitors.Select(
                        c => c.StableId == stableId ? c with { Widgets = change(c.Widgets) } : c)
                ],
            },
            WriteReason.WidgetConfig,
            what,
            stableId);

        _log.LogInformation("settings.dock {What} monitor={Monitor}", what, stableId);

        if (rebuild)
        {
            ShowDock();
            ShowWidgets();
            ShowPins();
        }
        else
        {
            // A widget's own options changed: the bar redraws itself, and the
            // page must not rebuild the editor the person is typing into.
            }
    }

    private void EditDock(Func<MonitorConfig, MonitorConfig> change, string what)
    {
        if (_editing is not { } stableId)
        {
            return;
        }

        SettingsModel current = _settings.Current;

        // Instant means undoable - every change this page applies at once is
        // reachable by the same Undo, not only the widget layout.
        Write(
            current with
            {
                Monitors = [.. current.Monitors.Select(c => c.StableId == stableId ? change(c) : c)],
            },
            WriteReason.UserAction,
            what,
            stableId);

        _log.LogInformation("settings.dock {What} monitor={Monitor}", what, stableId);
    }

    private void OnCpuChanged() => Soon(RefreshProcessor);

    private MonitorConfig? Dock() =>
        _settings.Current.Monitors.FirstOrDefault(m => m.StableId == _editing);

    private void OnSectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        string tag = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "docks";

        DocksSection.Visibility = Show(tag == "docks");
        WidgetsSection.Visibility = Show(tag == "widgets");

        // Programs and saved layouts are parts of the same page: one answer
        // to "what is on the bar", where there used to be three pages to
        // look through for it - shown one part at a time.
        ShowParts();
        AppearanceSection.Visibility = Show(tag == "appearance");
        SensorsSection.Visibility = Show(tag == "sensors");
        ProcessorSection.Visibility = Show(tag == "processor");
        GeneralSection.Visibility = Show(tag == "general");
        AboutSection.Visibility = Show(tag == "about");

        if (tag == "widgets")
        {
            ShowWidgets();
        }

        if (tag == "about")
        {
            ShowAbout();
        }

        if (tag == "general")
        {
            ShowGeneral();
        }

        if (tag == "processor")
        {
            ShowProcessor();
        }

        // Only while the page that shows live figures is on screen. A window
        // sitting behind everything else has no business waking the machine
        // once a second.
        if (tag is "sensors" or "widgets" or "processor")
        {
            Tick();
            _refresh.Start();
        }
        else
        {
            _refresh.Stop();
        }
    }

    /// <summary>Fills the sensors page from whatever the hub has right now.</summary>
    private void ShowReadings()
    {
        var named = new SensorNames(_settings.Current.Sensors.Names);
        string wanted = _sensorWords.ToLower(CultureInfo.CurrentCulture);

        // Found by name - the reading's own, its part's, its device's - and
        // by kind; what does not match is left out of the list, its group
        // heading with it.
        SensorDescriptor[] found =
        [
            .. _sensors.Catalog
                .Where(d => _sensorKind switch
                {
                    1 => d.Kind == SensorKind.Temperature,
                    2 => d.Kind == SensorKind.Load,
                    _ => true,
                })
                .Where(d => wanted.Length == 0
                    || $"{named.For(d)} {DeviceName(d)} {d.Hardware} {d.Label}"
                        .ToLower(CultureInfo.CurrentCulture)
                        .Contains(wanted, StringComparison.Ordinal))
                .OrderBy(d => d.Group)
                .ThenBy(d => d.Hardware, StringComparer.CurrentCulture)
                .ThenBy(d => d.Kind)
                .ThenBy(d => d.Label, StringComparer.CurrentCulture)
        ];

        // Rebuilt only when the set itself changes. Sources appear and vanish
        // while this page is open - that is rather the point of it - but
        // replacing every row once a second would fight with the scroll bar.
        if (!found.Select(d => d.Key).SequenceEqual(_readings.Select(r => r.Key)))
        {
            _readings.Clear();

            var names = new SensorNames(_settings.Current.Sensors.Names);
            string was = string.Empty;

            foreach (SensorDescriptor sensor in found)
            {
                // Seventeen rows in one undivided list made every reading
                // carry its device's name; grouped, the device is said once,
                // as a heading.
                string device = DeviceName(sensor);

                _readings.Add(new SensorRow(
                    sensor, names, OnSensorRenamed, device == was ? "" : device));

                was = device;
            }
        }

        SensorSnapshot snapshot = _sensors.Current;

        foreach (SensorRow row in _readings)
        {
            row.Update(snapshot);
        }

        SensorSummary.Text = string.Format(
            CultureInfo.CurrentCulture,
            Loc.Tr("SensorsBadge", "{0} readings"),
            _sensors.Catalog.Length);

        ShowSources();
    }

    /// <summary>Which kind of reading the sensors page lists: all, temperatures, loads.</summary>
    private int _sensorKind;

    /// <summary>What the sensors page's search box holds.</summary>
    private string _sensorWords = string.Empty;

    private ContentControl? _sensorKinds;

    /// <summary>The search box and the three kinds above the list of readings, built once.</summary>
    private void BuildSensorTools()
    {
        var search = new TextBox { PlaceholderText = Loc.Tr("SensorSearch", "Search readings") };

        search.TextChanged += (_, _) =>
        {
            _sensorWords = search.Text.Trim();
            ShowReadings();
        };

        _sensorKinds = new ContentControl
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsTabStop = false,
        };

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_sensorKinds, 1);
        row.Children.Add(search);
        row.Children.Add(_sensorKinds);

        SensorTools.Children.Add(row);
        Kinds();
    }

    private void Kinds() => _sensorKinds!.Content = Braun.Segs(
        [
            Loc.Tr("SensorKindAll", "All"),
            Loc.Tr("SensorKindTemperature", "Temperature"),
            Loc.Tr("SensorKindLoad", "Load"),
        ],
        _sensorKind,
        i =>
        {
            _sensorKind = i;
            Kinds();
            ShowReadings();
        });

    /// <summary>The device a reading belongs to, for the group headings.</summary>
    private static string DeviceName(SensorDescriptor sensor) => DeviceName(sensor.Group);

    private static string DeviceName(HardwareGroup group) => group switch
    {
        HardwareGroup.Cpu => Loc.Tr("DeviceCpu", "CPU"),
        HardwareGroup.Gpu => Loc.Tr("DeviceGpu", "GPU"),
        HardwareGroup.Memory => Loc.Tr("DeviceMemory", "Memory"),
        HardwareGroup.Storage => Loc.Tr("DeviceStorage", "Drives"),
        HardwareGroup.Network => Loc.Tr("DeviceNetwork", "Network"),
        HardwareGroup.Peripheral => Loc.Tr("DevicePeripherals", "Wireless devices"),
        _ => Loc.Tr("DeviceBoard", "Motherboard"),
    };

    /// <summary>What the last drawn source list looked like, to rebuild it only on change.</summary>
    private string _sourcesShown = string.Empty;

    /// <summary>
    /// One line per source, in place of a paragraph strung with semicolons.
    /// </summary>
    /// <remarks>
    /// The question people bring here is about one source by name, and a
    /// sentence made them read all of it. A list is scanned; and the silent
    /// sources stay in it, because they are the point.
    /// </remarks>
    private void ShowSources()
    {
        var roll = _sensors.Sources
            .Where(s => s.Tier != Tier.External)
            .OrderBy(s => s.Tier)
            .ThenBy(s => SourceName(s.Id), StringComparer.CurrentCulture)
            .ToList();

        // The driver and the service are in the signature: putting either in
        // changes the next step this page offers, and the page has to notice
        // without the program being closed and opened.
        string signature = string.Join(
            ";", roll.Select(s => $"{s.Id}:{s.Answering}:{s.Readings}"))
            + $"|{Mcd.Interop.PawnIo.PawnIo.InstalledVersion()}|{_host.Connected}|{HostService.OlderThan(ServiceFile)}";

        if (signature == _sourcesShown)
        {
            return;
        }

        _sourcesShown = signature;
        SourcesList.Children.Clear();
        SourcesFoot.Children.Clear();

        // ------------------------------------------------------------ the verdict
        // One sentence on whether everything is being read, with the parts that
        // answer under it; the roll call of sources is folded away at the foot.
        bool silent = roll.Any(x => !x.Answering && x.Tier == Tier.Driver);

        string answering = string.Join(
            ", ",
            _sensors.Catalog
                .Select(d => d.Group)
                .Distinct()
                .Order()
                .Select(DeviceName)
                // "CPU" and "GPU" stay capitals in the middle of a sentence.
                .Select(n => n == n.ToUpper(CultureInfo.CurrentCulture) ? n : n.ToLower(CultureInfo.CurrentCulture)));

        SourcesList.Children.Add(Braun.Heading("Pulse", Loc.Tr("SensorsStateTitle", "Status")));

        var verdict = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 14, 16, 14) };
        verdict.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        verdict.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Brush mark = silent
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF0, 0xA6, 0x3C))
            : Braun.Led;

        var badge = new Grid { Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Top };
        badge.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Stroke = mark, StrokeThickness = 1.6 });

        var tick = new Canvas { Width = 24, Height = 24 };
        tick.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(
                typeof(Geometry), silent ? "M 12 5 V 14 M 12 18.5 V 19" : "M 4.5 12.5 L 9.5 17.5 L 19.5 6.5"),
            Stroke = mark,
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        });

        badge.Children.Add(new Viewbox { Width = 16, Height = 16, Child = tick });

        var words = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        words.Children.Add(new TextBlock
        {
            Text = silent
                ? Loc.Tr("SensorsVerdictSilent", "CPU and memory temperatures are unavailable")
                : Loc.Tr("SensorsVerdictWell", "All main readings are available"),
            FontSize = 15,
            Foreground = Braun.Tx,
            TextWrapping = TextWrapping.Wrap,
        });

        words.Children.Add(new TextBlock
        {
            Text = silent
                ? Loc.Tr("SensorsVerdictSilentHint", "These need the PawnIO driver and the sensor service. Set them up below.")
                : string.Format(CultureInfo.CurrentCulture, Loc.Tr("SensorsVerdictWellHint", "Available sources: {0}."), answering),
            FontSize = 12,
            Foreground = Braun.Tx3,
            TextWrapping = TextWrapping.Wrap,
        });

        Grid.SetColumn(words, 1);
        verdict.Children.Add(badge);
        verdict.Children.Add(words);

        SourcesList.Children.Add(Braun.Group(verdict));

        // The one thing on this page a person can do about a silent source.
        // The processor's and the memory's own thermometers sit behind a
        // kernel driver this program does not carry; PawnIO is signed, open,
        // installed once, and the button goes to its author's page - the
        // program neither downloads nor runs anything itself.
        if (roll.Any(s => s.Tier == Tier.Driver && !s.Answering) || HostService.OlderThan(ServiceFile))
        {
            SourcesList.Children.Add(DriverRow());
        }

        // Off unless asked for: the bar's colours already say it, and this
        // is for the moment somebody is looking somewhere else.
        Border heat = Braun.Group(Braun.Row(
            Loc.Tr("HeatRow", "Warn about overheating"),
            Loc.Tr("HeatRowHint", "Shows a Windows notification when a component exceeds its critical temperature."),
            Braun.Switch(_settings.Current.App.HeatAlert, on =>
            {
                SettingsModel current = _settings.Current;
                Write(
                    current with { App = current.App with { HeatAlert = on } },
                    WriteReason.UserAction,
                    Loc.Tr("UndoHeat", "changing the overheating warning"));
            })));

        heat.Margin = new Thickness(0, 10, 0, 0);
        SourcesList.Children.Add(heat);

        SourcesList.Children.Add(Braun.Heading("Pulse", Loc.Tr("SensorsListTitle", "Readings")));

        // ------------------------------------------------------------ the roll
        SourcesFoot.Children.Add(Braun.Heading("Gear", Loc.Tr("SourcesTitle", "Sources")));

        var rows = new List<FrameworkElement?>
        {
            Braun.Row(
                Loc.Tr("SourcesRow", "Reading sources"),
                string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("SourcesRowHint", "{0} of {1} sources available: Windows counters, GPU driver, drives, memory, CPU."),
                    roll.Count(x => x.Answering),
                    roll.Count),
                Braun.Action(
                    _sourcesOpen ? Loc.Tr("SourcesHide", "Hide") : Loc.Tr("SourcesShow", "Show"),
                    () =>
                    {
                        _sourcesOpen = !_sourcesOpen;
                        _sourcesShown = string.Empty;
                        ShowSources();
                    },
                    "List")),
        };

        if (_sourcesOpen)
        {
            var lines = new StackPanel { Padding = new Thickness(13, 6, 13, 12) };

            foreach (SourceRoll source in roll)
            {
                var line = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 2, 0, 2) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var name = new TextBlock
                {
                    Text = SourceName(source.Id),
                    FontSize = 12,
                    Foreground = source.Answering ? Braun.Tx2 : Braun.Tx3,
                };

                var state = new TextBlock
                {
                    Text = SourceState(source),
                    FontSize = 12,
                    Foreground = Braun.Tx3,
                    TextWrapping = TextWrapping.Wrap,
                };

                Grid.SetColumn(name, 0);
                Grid.SetColumn(state, 1);
                line.Children.Add(name);
                line.Children.Add(state);
                lines.Children.Add(line);
            }

            rows.Add(lines);
        }

        SourcesFoot.Children.Add(Braun.Group([.. rows]));
    }

    /// <summary>Whether the roll call of sources at the foot of the sensors page is open.</summary>
    private bool _sourcesOpen;

    /// <summary>The sensor service as it comes with the program: installed from, never run from.</summary>
    private static string ServiceFile => Path.Combine(AppContext.BaseDirectory, "MasterControlDock.Sensors.exe");

    /// <summary>
    /// The two steps between a bare machine and the processor's temperature,
    /// whichever is next: the driver, then the service that reads through it.
    /// </summary>
    /// <remarks>
    /// The driver admits administrators only, so the reading is done by a
    /// small service of this program's own, put in once with a UAC prompt by
    /// the button here. The bar itself never asks for rights.
    /// </remarks>
    private FrameworkElement DriverRow()
    {
        string version = Mcd.Interop.PawnIo.PawnIo.InstalledVersion() ?? string.Empty;
        Grid row;

        if (AppPaths.IsPackaged && !_host.Connected)
        {
            // The Store package carries no service and installs none: a
            // program from the Store does not put a service of its own on the
            // machine. One put in by the developer's installer is still read.
            row = Braun.Row(
                Loc.Tr("DriverRow", "CPU and memory temperatures"),
                Loc.Tr("ServiceRowMissing", "The sensor service is not included in this build."),
                null);
        }
        else if (version.Length == 0)
        {
            row = Braun.Row(
                Loc.Tr("DriverRow", "CPU and memory temperatures"),
                Loc.Tr(
                    "DriverRowHint",
                    "CPU and memory temperatures require the PawnIO driver. Installing it needs administrator rights."),
                Braun.Action(
                    Loc.Tr("DriverGet", "Download driver…"),
                    () => Open("https://pawnio.eu/"),
                    "Download"));
        }
        else if (!_host.Connected)
        {
            row = Braun.Row(
                Loc.Tr("ServiceRow", "Sensor service"),
                File.Exists(ServiceFile)
                    ? string.Format(
                        CultureInfo.CurrentCulture,
                        Loc.Tr("ServiceRowHint", "PawnIO {0} is installed. The sensor service reads data through it and needs administrator rights to install."),
                        version)
                    : Loc.Tr("ServiceRowMissing", "The sensor service is not included in this build."),
                Braun.Action(
                    Loc.Tr("ServiceInstall", "Install service…"),
                    InstallService,
                    "Gear"));
        }
        else if (HostService.OlderThan(ServiceFile))
        {
            row = Braun.Row(
                Loc.Tr("ServiceRow", "Sensor service"),
                Loc.Tr("ServiceRowOld", "A newer version of the service came with the program. Updating it needs administrator rights."),
                Braun.Action(
                    Loc.Tr("ServiceUpdate", "Update service…"),
                    InstallService,
                    "Gear"));
        }
        else
        {
            row = Braun.Row(
                Loc.Tr("ServiceRow", "Sensor service"),
                Loc.Tr("ServiceRowWaiting", "The service is running. Readings will appear shortly."),
                null);
        }

        row.Margin = new Thickness(0, 8, 0, 0);
        return Braun.Group(row);
    }

    /// <summary>Runs the service's own installer, elevated. The UAC prompt is the person's to answer.</summary>
    private void InstallService()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ServiceFile, "--install")
            {
                UseShellExecute = true,
                Verb = "runas",
            });

            _log.LogInformation("settings.service install requested");

            // The service takes a moment to start; the sources are asked to
            // look again as it does, so the readings arrive by themselves.
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(2500);
                    _sensors.ProbeNow();
                }
            });
        }
        catch (Exception e)
        {
            // Declined at the prompt, most likely. Nothing to do but say so
            // in the log; the row stays as it is.
            _log.LogWarning(e, "settings.service could not start the installer");
        }
    }

    /// <summary>
    /// Names every source and says what it is doing.
    /// </summary>
    /// <remarks>
    /// A count answered nothing. The question people bring to this page is
    /// about one source by name - whether the program has found the monitoring
    /// program they installed for it - so the ones that are silent are the
    /// point and stay in the list.
    /// </remarks>
    private string Roll() =>
        string.Join(
            "; ",
            _sensors.Sources
                .OrderBy(s => s.Tier)
                .ThenBy(s => SourceName(s.Id), StringComparer.CurrentCulture)
                .Select(s => $"{SourceName(s.Id)} — {SourceState(s)}"));

    /// <summary>What a source is called, rather than the tag in its keys.</summary>
    private static string SourceName(string id) => id switch
    {
        "pdh" => Loc.Tr("SourcePdh", "Windows performance counters"),
        "mem" => Loc.Tr("SourceMem", "Windows memory"),
        "acpi" => Loc.Tr("SourceAcpi", "ACPI thermal zones"),
        "disk" => Loc.Tr("SourceDisk", "drive temperatures"),
        "nvml" => Loc.Tr("SourceNvml", "NVIDIA driver"),
        "dev" => Loc.Tr("SourceDev", "wireless devices"),
        "cpu" => Loc.Tr("SourceCpu", "CPU registers"),
        "dimm" => Loc.Tr("SourceDimm", "memory modules"),
        _ => id,
    };

    /// <summary>Why a source has nothing to say, when it has nothing to say.</summary>
    private static string SourceState(SourceRoll source) => source switch
    {
        { Answering: true } => string.Format(
            CultureInfo.CurrentCulture,
            Loc.Tr("SourceAnswering", "responding ({0})"),
            source.Readings),
        { Tier: Tier.External } => Loc.Tr("SourceNotRunning", "not running"),
        { Tier: Tier.Driver } => Mcd.Interop.PawnIo.PawnIo.InstalledVersion() is null
            ? Loc.Tr("SourceNeedsDriver", "needs the PawnIO driver")
            : Loc.Tr("SourceNeedsService", "needs the sensor service"),
        _ => Loc.Tr("SourceNotHere", "not available on this computer"),
    };

    /// <summary>
    /// Asks what to call a reading, on a double-click of its row.
    /// </summary>
    /// <remarks>
    /// The name given here is used everywhere the reading appears, the bar
    /// included: a drive called "Games" on this page is called "Games" on the
    /// dock, because there is no version of this where two names for one thing
    /// is the friendlier answer. An empty box gives the part's own name back.
    /// </remarks>
    /// <summary>
    /// Asks what to call a reading.
    /// </summary>
    /// <remarks>
    /// Reached two ways on purpose: the pencil, which can be seen, and the
    /// double click, which was the only way and was announced by a tooltip.
    /// The handler takes the plain event args so both can call it.
    /// </remarks>
    private async void OnRenameSensor(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string key
            || _readings.FirstOrDefault(r => r.Key.Value == key) is not { } row)
        {
            return;
        }

        var box = new TextBox
        {
            Header = Loc.Tr("RenameHeader", "Name"),
            Text = row.Label,
            SelectionStart = 0,
            SelectionLength = row.Label.Length,
        };

        var dialog = new ContentDialog
        {
            Title = row.Hardware,
            PrimaryButtonText = Loc.Tr("RenameSave", "Rename"),
            SecondaryButtonText = Loc.Tr("RenameReset", "Use default name"),
            CloseButtonText = Loc.Tr("PinCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            Content = new StackPanel { MinWidth = 320, Children = { box } },
        };

        ContentDialogResult answer = await dialog.ShowAsync();

        if (answer == ContentDialogResult.Primary)
        {
            row.Rename(box.Text);
        }
        else if (answer == ContentDialogResult.Secondary)
        {
            row.Rename(string.Empty);
        }
    }

    /// <summary>
    /// Puts a reading on a bar: on the one there is, or on the one chosen from
    /// a list where there are several.
    /// </summary>
    private void OnSensorToBar(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key } button
            || _sensors.Catalog.FirstOrDefault(d => d.Key.Value == key) is not { } sensor)
        {
            return;
        }

        SettingsModel current = _settings.Current;

        void Add(string stableId)
        {
            WidgetConfig made = WidgetCatalog.Showing(sensor);

            Rearrange(
                stableId,
                widgets => [.. widgets, made],
                string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("UndoAdded", "adding {0}"),
                    new SensorNames(current.Sensors.Names).For(sensor)));

            Flash(stableId, made.InstanceId);
        }

        ImmutableArray<MonitorConfig> monitors = current.Monitors;
        MonitorConfig[] bars = [.. monitors.Where(m => m.Enabled)];

        // Every bar switched off: any of them can still be filled.
        if (bars.Length == 0)
        {
            bars = [.. monitors];
        }

        if (bars.Length == 1)
        {
            Add(bars[0].StableId);
            return;
        }

        Dictionary<string, MonitorInfo> live = _docks.Plans.ToDictionary(p => p.Config.StableId, p => p.Monitor);
        var menu = new MenuFlyout { XamlRoot = Content.XamlRoot };

        foreach (MonitorConfig bar in bars)
        {
            var item = new MenuFlyoutItem { Text = Label(bar, monitors, live, monitors.IndexOf(bar)) };
            item.Click += (_, _) => Add(bar.StableId);
            menu.Items.Add(item);
        }

        menu.ShowAt(button);
    }

    /// <summary>Two quick presses on a row's key are not the double press that renames the row.</summary>
    private void OnKeyDoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e) => e.Handled = true;

    private void OnSensorRenamed(SensorRow row, string name)
    {
        SettingsModel current = _settings.Current;

        ImmutableDictionary<string, string> names = name.Length > 0
            ? current.Sensors.Names.SetItem(row.Key.Value, name)
            : current.Sensors.Names.Remove(row.Key.Value);

        Write(
            current with { Sensors = current.Sensors with { Names = names } },
            WriteReason.UserAction,
            Loc.Tr("UndoRenamed", "renaming a reading"));

        _log.LogInformation("settings.sensor named {Key} -> {Name}", row.Key.Value, name);

        // Rebuilt rather than patched: the row's own name comes from the same
        // rules the bar uses, and "the part's own name" is one of them.
        _readings.Clear();
        ShowReadings();
    }

    private string Chosen(string id, string fallback) =>
        _settings.Current.App.Icons.TryGetValue(id, out string? name)
        && IconLibrary.Paths.ContainsKey(name)
            ? name
            : fallback;

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The pin dialog's fields, alive only while it is open.</summary>
    private TextBox? _newTarget;
    private TextBox? _newName;

    /// <summary>Asks what to pin, then pins it to the chosen dock.</summary>
    /// <remarks>
    /// This is the way in for an address, which has no file to drag onto the
    /// bar. Built here rather than declared in the window's tree: a
    /// ContentDialog sitting unopened inside a window has been seen to hang
    /// that window's close, and a dialog needs no place in a tree it only
    /// ever covers.
    /// </remarks>
    /// <summary>Asks for a program to pin, and pins it.</summary>
    private async Task PinDialog()
    {
        if (Dock() is null)
        {
            return;
        }

        _newTarget = new TextBox
        {
            Header = Loc.Tr("PinTargetHeader", "App, folder or web address"),
            PlaceholderText = @"C:\Windows\notepad.exe  or  https://example.com",
        };

        _newName = new TextBox
        {
            Header = Loc.Tr("PinNameHeader", "Name"),
            PlaceholderText = Loc.Tr("PinNameOptional", "optional"),
        };

        var browse = new Button { Content = Loc.Tr("PinBrowse", "Browse…") };
        browse.Click += OnBrowse;

        var dialog = new ContentDialog
        {
            Title = Loc.Tr("PinTitle", "Pin to the bar"),
            PrimaryButtonText = Loc.Tr("PinAdd", "Add"),
            CloseButtonText = Loc.Tr("PinCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            Content = new StackPanel
            {
                MinWidth = 360,
                Spacing = 12,
                Children =
                {
                    _newTarget,
                    browse,
                    _newName,
                    new TextBlock
                    {
                        Text = Loc.Tr(
                            "PinDialogHint",
                            "You can also drop a file onto the bar to pin it."),
                        FontSize = 12,
                        Opacity = 0.7,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };

        bool add = await dialog.ShowAsync() == ContentDialogResult.Primary;

        string target = _newTarget.Text.Trim();
        string name = _newName.Text.Trim();
        _newTarget = null;
        _newName = null;

        if (!add || target.Length == 0 || Dock() is not { } dock)
        {
            return;
        }

        WidgetConfig pin = IconWidget.Pin(target);

        if (name.Length > 0)
        {
            pin = pin with
            {
                Config = WidgetOptions.Merge(
                    pin.Config, ("name", System.Text.Json.Nodes.JsonValue.Create(name))),
            };
        }

        Rearrange(
            dock.StableId,
            widgets => [.. widgets, pin],
            string.Format(
                CultureInfo.CurrentCulture,
                Loc.Tr("UndoAdded", "adding {0}"),
                name.Length > 0 ? name : IconWidget.NameFor(target)));

        Flash(dock.StableId, pin.InstanceId);
        _log.LogInformation("settings.pin added {Target}", target);
    }

    /// <summary>Fills the address box from a file the user picks.</summary>
    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();

            // A picker in a desktop app has no window of its own to belong to,
            // and without being told which one it is ours it throws.
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            picker.FileTypeFilter.Add("*");

            if (await picker.PickSingleFileAsync() is not { } file)
            {
                return;
            }

            if (_newTarget is not null)
            {
                _newTarget.Text = file.Path;
            }

            if (_newName is not null && _newName.Text.Trim().Length == 0)
            {
                _newName.Text = IconWidget.NameFor(file.Path);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "settings.launcher could not open the file picker");
        }
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e) => Open(AppPaths.LogDirectory);

    private void OnOpenConfig(object sender, RoutedEventArgs e) => Open(AppPaths.Root);

    /// <summary>
    /// The About page: what this program is, and the few switches that
    /// belong to the program rather than to any one bar.
    /// </summary>
    private void ShowAbout()
    {
        Braun.Theme = Root.ActualTheme;
        AboutBody.Children.Clear();

        bool light = Root.ActualTheme == ElementTheme.Light;

        // ------------------------------------------------------------ the card
        // What it is, which version, under what licence, and what changed -
        // one card, instead of a column of centred lines above the settings.
        var card = new Grid { ColumnSpacing = 18, Padding = new Thickness(18, 16, 18, 16) };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        card.Children.Add(new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(16),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Image
            {
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
                    new Uri("ms-appx:///Assets/" + (light ? "icon-light-128.png" : "icon-128.png"))),
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
            },
        });

        var words = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };

        words.Children.Add(new TextBlock
        {
            Text = Skin.Glass ? "Master Control Dock" : "MASTER CONTROL DOCK",
            FontSize = Skin.Glass ? 18 : 12,
            FontWeight = Skin.Glass ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium,
            CharacterSpacing = Skin.Glass ? 0 : 160,
            Foreground = Braun.Tx,
        });

        words.Children.Add(new TextBlock { Text = _version, FontSize = 14, Foreground = Braun.Tx });

        words.Children.Add(new TextBlock
        {
            Text = Loc.Tr(
                "AboutLicence",
                "Free software (GPL-3.0-or-later). Some code adapted from Microsoft PowerToys (MIT license)."),
            FontSize = 11,
            Foreground = Braun.Tx3,
            TextWrapping = TextWrapping.Wrap,
        });

        Grid.SetColumn(words, 1);
        card.Children.Add(words);

        // The developer's site and a way to say thanks, as in Master Audio
        // Switcher. Both open in the browser; nothing is bought or unlocked.
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        links.Children.Add(Braun.Action(
            Loc.Tr("AboutSupport", "Support the project"),
            () => Open("https://electronic-mars.github.io/#support"),
            "HandHeart",
            ghost: false));
        links.Children.Add(Braun.Action(
            Loc.Tr("AboutSite", "Developer website"),
            () => Open("https://electronic-mars.github.io/#mcd"),
            "Globe"));

        Grid.SetRow(links, 1);
        Grid.SetColumn(links, 1);
        card.Children.Add(links);

        Border plate = Braun.Group(card);
        plate.Background = new SolidColorBrush(light
            ? Windows.UI.Color.FromArgb(0xFF, 0xE2, 0xF1, 0xEE)
            : Windows.UI.Color.FromArgb(0xFF, 0x15, 0x2B, 0x2B));
        plate.Margin = new Thickness(0, 4, 0, 0);
        AboutBody.Children.Add(plate);

        // ------------------------------------------------------------ updates
        // Nothing here runs by itself unless the first row says so: until
        // then the program contacts nobody until the button is pressed.
        // Installed from the Store, updates are the Store's: no section at all.
        if (!AppPaths.IsPackaged)
        {
            ShowUpdates();
        }

        ShowPapers();
    }

    /// <summary>The About page's updates section, for a copy installed from the developer's installer.</summary>
    private void ShowUpdates()
    {
        AboutBody.Children.Add(Braun.Heading("Download", Loc.Tr("UpdateTitle", "Updates")));

        bool auto = _settings.Current.App.AutoUpdate;
        DateTime? checkedAt = Mcd.Core.Update.Updater.LastChecked?.LocalDateTime;

        string state = _updateNote.Length > 0
            ? _updateNote
            : Mcd.App.AutoUpdate.Ready is { } waiting
                ? string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateWaiting", "Version {0} is downloaded and checked."), waiting.Offer.Version)
                : checkedAt is { } at
                    ? string.Format(
                        CultureInfo.CurrentCulture,
                        Loc.Tr("UpdateLastChecked", "Last checked: {0}."),
                        at.Date == DateTime.Today
                            ? string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateToday", "today, {0:t}"), at)
                            : at.ToString("g", CultureInfo.CurrentCulture))
                    : auto
                        ? Loc.Tr("UpdateRowAutoHint", "Checks for updates once a day.")
                        : Loc.Tr("UpdateRowHint", "Checks for updates only when you select Check.");

        Grid check = Braun.Row(
            Loc.Tr("UpdateCheckRow", "Check now"),
            state,
            _updating
                ? null
                : _offer is { } offer
                    ? Braun.Action(
                        string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateInstall", "Install {0} and restart"), offer.Version),
                        InstallUpdate,
                        "Download")
                    : Mcd.App.AutoUpdate.Ready is { } ready
                        ? Braun.Action(
                            string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateInstall", "Install {0} and restart"), ready.Offer.Version),
                            () =>
                            {
                                _log.LogInformation("update.install version={Version}", ready.Offer.Version);

                                try
                                {
                                    Mcd.Core.Update.Updater.Install(ready.Installer, ready.Offer.Signature);
                                }
                                catch (Exception ex)
                                {
                                    _log.LogWarning(ex, "update.install failed");
                                    _updateNote = Loc.Tr("UpdateRefused", "The update was not installed. The download failed or the signature check did not pass.");
                                    ShowAbout();
                                    return;
                                }

                                _onExit();
                            },
                            "Download")
                        : Braun.Action(Loc.Tr("UpdateCheckButton", "Check"), CheckUpdate, "Download"));

        // The sentence under "Check now" and a bar under it, both changed in
        // place while the installer downloads: rebuilding the page for every
        // percent would flicker it.
        _updateText = ((StackPanel)check.Children[0]).Children.OfType<TextBlock>().Skip(1).FirstOrDefault();
        _updateBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = _progress ?? 0,
            IsIndeterminate = _progress is 0,
            Visibility = _progress is null ? Visibility.Collapsed : Visibility.Visible,
            Margin = new Thickness(13, 0, 13, 12),
        };

        AboutBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("AutoUpdateRow", "Update automatically"),
                Loc.Tr(
                    "AutoUpdateHint",
                    "Checks GitHub daily and verifies the signature. Installs when you are away; asks first if installed in Program Files."),
                Braun.Switch(auto, on =>
                {
                    SettingsModel current = _settings.Current;
                    Write(
                        current with { App = current.App with { AutoUpdate = on } },
                        WriteReason.UserAction,
                        Loc.Tr("UndoAutoUpdate", "changing automatic updates"));
                    ShowAbout();
                })),
            new StackPanel { Children = { check, _updateBar } }));
    }

    /// <summary>The About page from the program's papers down to quitting.</summary>
    private void ShowPapers()
    {
        // ------------------------------------------------------------ papers
        // Only the program's own papers. The machine's settings - keys,
        // language, startup, copies - have a page of their own.
        AboutBody.Children.Add(Braun.Heading("Document", Loc.Tr("FilesTitle", "Files and diagnostics")));

        AboutBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("LogsRow", "Log file"),
                Loc.Tr("LogsRowHint", "Records what the app did. Check it if something goes wrong."),
                Named(
                    Braun.Action(Loc.Tr("OpenButton", "Open"), () => Open(AppPaths.LogDirectory), "Folder"),
                    Loc.Tr("LogsRow", "Log file"))),
            Braun.Row(
                Loc.Tr("ConfigRow", "Settings file"),
                Loc.Tr("ConfigRowHint", "Contains all settings from these pages."),
                Named(
                    Braun.Action(Loc.Tr("OpenButton", "Open"), () => Open(AppPaths.Root), "Folder"),
                    Loc.Tr("ConfigRow", "Settings file")))));

        // ------------------------------------------------------------ quitting
        AboutBody.Children.Add(Braun.Heading("Power", Loc.Tr("QuitTitle", "Exit")));

        AboutBody.Children.Add(Braun.Group(Braun.Row(
            Loc.Tr("ExitRow", "Exit Master Control Dock"),
            Loc.Tr("ExitHint", "Closes the bars until you start the app again."),
            Braun.Action(Loc.Tr("ExitButton", "Exit"), () => _onExit(), "Power"))));

        AboutBody.Children.Add(new TextBlock
        {
            Text = Loc.Tr("SavedByItself", "Changes are saved automatically."),
            FontSize = 12,
            Foreground = Braun.Tx3,
            Margin = new Thickness(2, 14, 0, 0),
        });
    }

    /// <summary>Whether Windows draws its taskbar light.</summary>
    private static bool TaskbarIsLight()
    {
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

        return key?.GetValue("SystemUsesLightTheme") is 1;
    }

    private string _updateNote = string.Empty;
    private Mcd.Core.Update.UpdateOffer? _offer;
    private bool _updating;

    // How much of the installer is in, 0 to 1; null while nothing downloads.
    private double? _progress;
    private TextBlock? _updateText;
    private ProgressBar? _updateBar;

    private async void CheckUpdate()
    {
        _updating = true;
        _offer = null;
        _updateNote = Loc.Tr("UpdateChecking", "Checking for updates…");
        ShowAbout();

        try
        {
            Mcd.Core.Update.UpdateOffer found = await Mcd.Core.Update.Updater.LatestAsync();

            if (Mcd.Core.Update.Updater.IsNewer(found.Version, _version))
            {
                _offer = found;
                _updateNote = string.Format(
                    CultureInfo.CurrentCulture,
                    Loc.Tr("UpdateFound", "Version {0} is available. {1}"),
                    found.Version,
                    found.Notes);
            }
            else
            {
                _updateNote = Loc.Tr("UpdateLatest", "You have the latest version.");
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "update.check failed");
            _updateNote = Loc.Tr("UpdateFailed", "Couldn’t check for updates. No changes were made.");
        }

        _updating = false;
        ShowAbout();
    }

    private async void InstallUpdate()
    {
        if (_offer is not { } offer)
        {
            return;
        }

        _updating = true;
        _progress = 0;
        _updateNote = string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateProgress", "Downloading version {0}… {1}%"), offer.Version, 0);
        ShowAbout();

        // Reported on this thread (Progress posts back to where it was made).
        // The signature is checked once the last byte is in, so a full bar
        // says so rather than sitting at 100% in silence.
        var progress = new Progress<double>(part =>
        {
            if (_progress is null)
            {
                // A report that arrived after the download had finished.
                return;
            }

            _progress = part;
            _updateNote = part >= 1
                ? Loc.Tr("UpdateVerifying", "Checking the signature…")
                : string.Format(CultureInfo.CurrentCulture, Loc.Tr("UpdateProgress", "Downloading version {0}… {1}%"), offer.Version, (int)(part * 100));

            if (_updateText is { } text)
            {
                text.Text = _updateNote;
            }

            if (_updateBar is { } bar)
            {
                bar.IsIndeterminate = false;
                bar.Value = part;
            }
        });

        try
        {
            string installer = await Mcd.Core.Update.Updater.DownloadAsync(offer, progress);

            _progress = null;
            _updateNote = Loc.Tr("UpdateStarting", "Starting the installer. The bars will reopen by themselves.");
            ShowAbout();

            _log.LogInformation("update.install version={Version}", offer.Version);
            Mcd.Core.Update.Updater.Install(installer, offer.Signature);

            // The installer is already starting; the bars are given back
            // properly, not killed (a killed bar leaves its strip reserved).
            _onExit();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "update.install failed");
            _progress = null;
            _updateNote = Loc.Tr("UpdateRefused", "The update was not installed. The download failed or the signature check did not pass.");
            _updating = false;
            ShowAbout();
        }
    }

    /// <summary>
    /// The whole machine's settings: keys, language, startup, copies.
    /// </summary>
    /// <remarks>
    /// Everything here is about the program as installed on this computer -
    /// nothing is about one bar or one screen. It lived on the About page,
    /// which grew until the information about the program was the thing
    /// hardest to find on it.
    /// </remarks>
    private void ShowGeneral()
    {
        Braun.Theme = Root.ActualTheme;
        GeneralBody.Children.Clear();

        GeneralBody.Children.Add(Braun.Heading("Sliders", Loc.Tr("KeysGroup", "Keyboard shortcuts")));

        GeneralBody.Children.Add(Braun.Group(
            KeyRow(
                Shortcut.Bars,
                Loc.Tr("KeyBars", "Show or hide all bars"),
                Loc.Tr("KeyBarsHint", "Hides or shows the bars. Their widgets are kept.")),
            KeyRow(
                Shortcut.Settings,
                Loc.Tr("KeySettings", "Open settings"),
                Loc.Tr("KeySettingsHint", "Works anywhere, including over full-screen apps.")),
            KeyRow(
                Shortcut.Mute,
                Loc.Tr("KeyMute", "Silence the machine"),
                Loc.Tr("KeyMuteHint", "Works like the mute key, for keyboards without one.")),
            KeyRow(
                Shortcut.Mic,
                Loc.Tr("KeyMic", "Switch the microphone off"),
                Loc.Tr("KeyMicHint", "Works system-wide, from any app.")),
            KeyRow(
                Shortcut.Focus,
                Loc.Tr("KeyFocus", "Focus the bar"),
                Loc.Tr("KeyFocusHint", "Use the arrow keys to select a widget, Enter to activate it and Esc to exit."))));

        GeneralBody.Children.Add(Braun.Heading("Globe", Loc.Tr("LookGroupLanguage", "Language")));

        // A drop-down rather than a row of segments: the segments were laid
        // out for exactly three choices, and this list is meant to grow.
        // Each in its own name: a person looks for their own word, not ours.
        (string Tag, string Name)[] offered =
        [
            ("system", Loc.Tr("LanguageSystemItem", "Match Windows")),
            ("en-US", "English"),
            ("cs-CZ", "Čeština"),
            ("de-DE", "Deutsch"),
            ("es-ES", "Español"),
            ("fr-FR", "Français"),
            ("it-IT", "Italiano"),
            ("nl-NL", "Nederlands"),
            ("pl-PL", "Polski"),
            ("pt-BR", "Português (Brasil)"),
            ("tr-TR", "Türkçe"),
            ("ru-RU", "Русский"),
            ("uk-UA", "Українська"),
            ("ja-JP", "日本語"),
            ("zh-Hans", "简体中文"),
            ("ko-KR", "한국어"),
        ];
        string[] languages = [.. offered.Select(o => o.Tag)];

        var combo = new ComboBox
        {
            MinWidth = 220,
            ItemsSource = offered.Select(o => o.Name).ToList(),
            SelectedIndex = Math.Max(0, Array.IndexOf(languages, _settings.Current.App.Language)),
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0
                && languages[combo.SelectedIndex] != _settings.Current.App.Language)
            {
                PickLanguage(languages[combo.SelectedIndex]);
            }
        };

        GeneralBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("LanguageLabel", "Language"),
                Loc.Tr("LanguageHint", "Takes effect after you restart the app."),
                combo),

            // Offered only once a language has actually been chosen: people
            // reasonably think closing this window is a restart.
            _restartOffered
                ? Braun.Row(
                    Loc.Tr("RestartRow", "Language changed"),
                    Loc.Tr("RestartRowHint", "Restart the app to apply the new language."),
                    Braun.Action(Loc.Tr("RestartNowText", "Restart now"), Restart, "Undo"))
                : null));

        GeneralBody.Children.Add(Braun.Heading("Power", Loc.Tr("StartupTitle", "Startup")));

        GeneralBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("StartWithWindowsLabel", "Start with Windows"),
                Loc.Tr("StartWithWindowsHint", "Starts the app when you sign in to Windows."),
                Braun.Switch(AutoStart.Enabled, on =>
                {
                    AutoStart.Enabled = on;
                    _log.LogInformation("settings.autostart enabled={Enabled}", on);
                    ShowGeneral();
                })),
            Braun.Row(
                Loc.Tr("TrayLabel", "Show in notification area"),
                Loc.Tr("TrayHint", "Shows an icon near the clock. Click to open settings; right-click for the menu."),
                Braun.Switch(_settings.Current.App.TrayIcon, on =>
                {
                    SettingsModel current = _settings.Current;
                    Write(
                        current with { App = current.App with { TrayIcon = on } },
                        WriteReason.UserAction,
                        Loc.Tr("UndoTray", "changing the notification area icon"));
                    ShowGeneral();
                })),
            Braun.Row(
                Loc.Tr("HideFromCaptureLabel", "Hide bars from screen capture"),
                Loc.Tr("HideFromCaptureHint", "Bars stay on your screen but are left out of screenshots, recordings and screen sharing."),
                Braun.Switch(_settings.Current.App.HideFromCapture, on =>
                {
                    SettingsModel current = _settings.Current;
                    Write(
                        current with { App = current.App with { HideFromCapture = on } },
                        WriteReason.UserAction,
                        Loc.Tr("UndoHideFromCapture", "changing whether bars appear in screen capture"));
                    ShowGeneral();
                }))));

        GeneralBody.Children.Add(Braun.Heading("Document", Loc.Tr("CopiesTitle", "Copies")));

        GeneralBody.Children.Add(Braun.Group(
            Braun.Row(
                Loc.Tr("ExportRow", "Back up settings"),
                Loc.Tr(
                    "ExportRowHint",
                    "Includes bars, theme, shortcuts and reading names."),
                Braun.Action(Loc.Tr("ExportButton", "Export to file"), ExportSettings, "ArrowDown")),

            Braun.Row(
                Loc.Tr("ImportRow", "Restore settings"),
                _importSaid.Length > 0
                    ? _importSaid
                    : Loc.Tr(
                        "ImportRowHint",
                        "Replaces all current settings. Bars are assigned to screens in the order they were saved. Press Ctrl+Z to undo."),
                Braun.Action(Loc.Tr("ImportButton", "Import from file"), ImportSettings, "ArrowUp"))));
    }

    /// <summary>This build's version, for the About page.</summary>
    private string _version = string.Empty;

    /// <summary>What the last load did, said on the row that did it.</summary>
    private string _importSaid = string.Empty;

    /// <summary>
    /// Writes everything the program knows to a file somebody chooses.
    /// </summary>
    /// <remarks>
    /// The same shape as the file it keeps for itself, so it can be read and
    /// edited by whoever wants to.
    /// </remarks>
    private async void ExportSettings()
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "master-control-dock",
        };

        picker.FileTypeChoices.Add(Loc.Tr("SettingsFileKind", "Settings"), [".json"]);

        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

        if (await picker.PickSaveFileAsync() is not { } file)
        {
            return;
        }

        try
        {
            _settings.Export(file.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "settings.export failed");
        }
    }

    /// <summary>
    /// Takes everything from a file, and says what became of the bars.
    /// </summary>
    /// <remarks>
    /// The count is the honest part. This machine may have fewer screens than
    /// the one the file came from, and a bar with nowhere to go is simply not
    /// brought over - which is worth saying on the row rather than leaving
    /// somebody to count their bars.
    /// </remarks>
    private async void ImportSettings()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
        };

        picker.FileTypeFilter.Add(".json");

        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

        if (await picker.PickSingleFileAsync() is not { } file)
        {
            return;
        }

        int? filled = _settings.Import(file.Path, Loc.Tr("UndoImported", "importing settings"));

        _importSaid = filled is { } bars
            ? string.Format(
                CultureInfo.CurrentCulture,
                Loc.Tr("ImportDone", "Settings imported. {0} bars were applied to this computer’s screens."),
                bars)
            : Loc.Tr("ImportBad", "This file is not a valid settings file.");

        _mine = _settings.Current;

        Root.RequestedTheme = Appearance.Of(_settings.Current.App.Theme);
        Skin.Wear(_settings.Current.App.Style);
        Repaint();
    }


    /// <summary>Two buttons with one label need two names for the narrator.</summary>
    private static Button Named(Button button, string context)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            button,
            string.Format(
                CultureInfo.CurrentCulture,
                Loc.Tr("OpenFolderOf", "Open folder: {0}"),
                context));

        return button;
    }

    private void Open(string path)
    {
        try
        {
            // explorer.exe rather than opening the folder through the shell API:
            // inside an MSIX package a child process inherits the package
            // context, and Explorer is the one thing that reliably steps out of it.
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "settings could not open {Path}", path);
        }
    }
}
