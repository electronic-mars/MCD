using Mcd.Interop.Display;
using Windows.Win32;
using Windows.Win32.System.Power;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Mcd.Interop.Machine;

/// <summary>
/// Stops the machine from going to sleep, and from looking as if nobody is there.
/// </summary>
/// <remarks>
/// <para>
/// Two things keep a chat program showing green, and the first is not enough.
/// Asking Windows not to sleep stops the screen and the machine going dark,
/// but a chat program decides somebody has walked away by the time since the
/// last key or mouse movement, which the power request does not touch. So
/// every so often a mouse move of no distance goes in as well: Windows
/// counts it as input and resets that clock, and nothing moves, nothing is
/// pressed and nothing is typed anywhere. A key was the first idea - F15,
/// which no keyboard has - and was dropped because the people who have a
/// use for the far function keys are exactly the ones who bind them, to a
/// push-to-talk or a macro.
/// </para>
/// <para>
/// Everything happens on a thread of its own. The power request is tied to
/// the thread that made it, and the interface thread is busy and, with every
/// bar hidden or the screen locked, not ticking - which is exactly when a
/// battery runs down unseen. The thread lives while the machine is kept awake
/// or there is a condition to watch. One answer serves every bar: the widget
/// on each screen reads the same state.
/// </para>
/// </remarks>
public static class KeepAwake
{
    /// <summary>How often the move goes in. Chat programs wait five minutes or more.</summary>
    private static readonly TimeSpan Pulse = TimeSpan.FromSeconds(50);

    /// <summary>How often the conditions are looked at.</summary>
    private static readonly TimeSpan Glance = TimeSpan.FromSeconds(5);

    private static readonly Lock Gate = new();
    private static readonly AutoResetEvent Changed = new(false);

    private static AwakeRules _rules = new();
    private static AwakeFacts _facts = AwakeFacts.None;
    private static AwakeState _state = new();
    private static bool _working;

    /// <summary>What keeps the machine awake, or what stopped it from being kept.</summary>
    public static AwakeState State
    {
        get
        {
            lock (Gate)
            {
                return _state;
            }
        }
    }

    /// <summary>What the cups ask for, all together.</summary>
    public static AwakeRules Rules
    {
        get
        {
            lock (Gate)
            {
                return _rules;
            }
        }
    }

    /// <summary>The chosen program that was found running, by file name.</summary>
    public static string? Running
    {
        get
        {
            lock (Gate)
            {
                return _facts.Running;
            }
        }
    }

    /// <summary>Whether the machine is being kept awake right now.</summary>
    public static bool On => State.On;

    /// <summary>When it stops by itself, or null for "until somebody says so".</summary>
    public static DateTimeOffset? Until => State.Until;

    /// <summary>Keeps the machine awake, for a while or until turned off.</summary>
    /// <param name="span">How long, or null for no end.</param>
    /// <param name="byItself">Nobody asked: the first cup of a run fills itself.</param>
    public static void Start(TimeSpan? span, bool byItself = false) =>
        StartUntil(span is { } s ? DateTimeOffset.Now + s : null, byItself);

    /// <summary>Keeps the machine awake until a moment, or until turned off.</summary>
    public static void StartUntil(DateTimeOffset? until, bool byItself = false)
    {
        lock (Gate)
        {
            // The charge as it is now: whether this press is made in spite
            // of a low battery cannot wait for the next look.
            _facts = _facts with { Battery = Power.Read() };
            _state = _state.Next(_rules, _facts, DateTimeOffset.Now).Fill(until, byItself, _rules);
            Work();
        }
    }

    /// <summary>Lets the machine sleep again.</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            _state = _state.Empty();
            Work();
        }
    }

    /// <summary>
    /// Takes what the cups ask for now. A cup already full stays full, with
    /// the time it has left: settings are written for many reasons, and none
    /// of them is a press.
    /// </summary>
    public static void Follow(AwakeRules rules)
    {
        lock (Gate)
        {
            if (!rules.SameConditions(_rules))
            {
                // A condition just changed is a fresh decision, not the one
                // somebody set aside; and what was seen of the old one says
                // nothing about the new.
                _state = _state with { Paused = AwakeReasons.None };
                _facts = AwakeFacts.None;
            }

            _rules = rules;
            Work();
        }
    }

    /// <summary>Wakes the thread, or starts one if there is something for it to do.</summary>
    private static void Work()
    {
        if (_working)
        {
            Changed.Set();
        }
        else if (_state.On || _rules.Watches)
        {
            _working = true;
            new Thread(Keep) { IsBackground = true, Name = "Keep awake" }.Start();
        }
    }

    private static void Keep()
    {
        EXECUTION_STATE asked = EXECUTION_STATE.ES_CONTINUOUS;
        long nudged = 0;

        while (true)
        {
            AwakeRules rules = Rules;

            // Outside the lock: the interface thread asks for the state every
            // second and must not wait for a list of processes.
            AwakeFacts? seen = rules.Watches ? Look(rules) : null;
            TimeSpan wait;

            lock (Gate)
            {
                if (seen is not null && ReferenceEquals(rules, _rules))
                {
                    // No screens at all is the desk being rearranged, not an answer.
                    _facts = seen.Screens > 0 ? seen : seen with { Screens = _facts.Screens };
                }

                DateTimeOffset now = DateTimeOffset.Now;
                _state = _state.Next(_rules, _facts, now);

                EXECUTION_STATE wanted = EXECUTION_STATE.ES_CONTINUOUS;

                if (_state.On)
                {
                    wanted |= EXECUTION_STATE.ES_SYSTEM_REQUIRED;

                    if (!_rules.ScreenMayRest)
                    {
                        wanted |= EXECUTION_STATE.ES_DISPLAY_REQUIRED;
                    }
                }

                if (wanted != asked)
                {
                    PInvoke.SetThreadExecutionState(wanted);
                    asked = wanted;
                    nudged = 0;
                }

                if (!_state.On && !_rules.Watches)
                {
                    _working = false;
                    return;
                }

                wait = _rules.Watches ? Glance : Timeout.InfiniteTimeSpan;

                // The move resets the clock that switches the display off as
                // well as the one chat programs read, so it goes with the display.
                if (_state.On && !_rules.ScreenMayRest)
                {
                    long tick = Environment.TickCount64;

                    if (nudged == 0 || tick - nudged >= Pulse.TotalMilliseconds)
                    {
                        Nudge();
                        nudged = tick;
                    }

                    wait = Sooner(wait, Pulse - TimeSpan.FromMilliseconds(tick - nudged));
                }

                if (_state.Until is { } end)
                {
                    wait = Sooner(wait, end - now);
                }
            }

            Changed.WaitOne(wait);
        }
    }

    /// <summary>The shorter of two waits, never less than a moment: a timer may fire a little early.</summary>
    private static TimeSpan Sooner(TimeSpan wait, TimeSpan other)
    {
        TimeSpan at = other < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : other;

        return wait == Timeout.InfiniteTimeSpan || at < wait ? at : wait;
    }

    private static AwakeFacts Look(AwakeRules rules) => new(
        rules.Programs.FirstOrDefault(Programs.IsRunning),
        rules.SecondScreen ? DisplayConfigApi.CountActive() : 1,
        Power.Read());

    /// <summary>One mouse move, a distance of nothing.</summary>
    private static unsafe void Nudge()
    {
        INPUT move = new() { type = INPUT_TYPE.INPUT_MOUSE };
        move.Anonymous.mi.dwFlags = MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE;

        PInvoke.SendInput([move], sizeof(INPUT));
    }
}
