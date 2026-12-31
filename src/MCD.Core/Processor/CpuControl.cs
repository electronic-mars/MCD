using System.Collections.Immutable;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;
using Microsoft.Extensions.Logging;

namespace Mcd.Core.Processor;

/// <summary>What the person is told about the processor without having asked.</summary>
public enum CpuNotice
{
    /// <summary>A ceiling that would have gone with its profile was kept.</summary>
    CeilingKept,

    /// <summary>The turbo has come on without a ceiling. Said once on a computer.</summary>
    NoCeiling,

    /// <summary>The processor was too hot for too long, and Quiet was put in force.</summary>
    Cooled,
}

/// <summary>
/// Keeps the processor the way the settings say: the profile in force, and
/// each listed program on its kind of core.
/// </summary>
/// <remarks>
/// <para>
/// Works from what Windows offers any program: the power plan, which every
/// user may change, and a running program's CPU sets, which any program of
/// the same person may set. No driver, no service, no administrator - so the
/// same in the Store's build as in the installer's.
/// </para>
/// <para>
/// Asleep while there is nothing to watch: Windows itself tells when another
/// power plan is put in force. With programs listed or a profile for each
/// power source, it looks every two seconds: a new process is named once, and
/// nothing else is asked of it.
/// </para>
/// </remarks>
public sealed class CpuControl : IDisposable
{
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(2);

    private readonly ILogger _log;
    private readonly SettingsService _settings;
    private readonly IPowerPlan _plan;
    private readonly bool _hybrid;
    private readonly Timer? _timer;
    private readonly Lock _gate = new();
    private readonly EventHandler<SettingsModel> _onChanged;

    /// <summary>
    /// The profile last put in, what it said then, the plan it went into and
    /// the ceilings kept beside it.
    /// </summary>
    private (string Id, CpuProfile? Values, Guid? Plan, int HoldP, int HoldE)? _applied;

    /// <summary>
    /// Ceilings asked for and not yet put in. Left for the next round: the
    /// rounds are the only ones to write the record of the plan.
    /// </summary>
    private Ceilings? _asked;

    private sealed record Ceilings(int P, int E);

    private volatile bool _tooHot;

    /// <summary>What has switched the profile, for the log, when it was not the person.</summary>
    private string? _cause;

    /// <summary>The power source last seen, while a profile depends on it.</summary>
    private bool? _mains;

    /// <summary>Processes a rule matched, in the order they were found.</summary>
    private readonly Dictionary<uint, (ProgramRule Rule, long Order)> _matched = [];

    /// <summary>Processes already looked at, matched or not.</summary>
    private readonly HashSet<uint> _seen = [];

    private ImmutableArray<ProgramRule> _rules = [];
    private long _order;
    private bool _disposed;

    /// <param name="hybrid">Whether there are two kinds of core; null to ask this machine.</param>
    /// <param name="pumpItself">False in tests, which call <see cref="Pump"/> by hand.</param>
    public CpuControl(
        ILogger log, SettingsService settings, IPowerPlan? plan = null, bool? hybrid = null, bool pumpItself = true)
    {
        _log = log;
        _settings = settings;
        _plan = plan ?? new WindowsPlan();
        _hybrid = hybrid ?? Cores.Here.Hybrid;
        _timer = pumpItself ? new Timer(_ => Pump(), null, Timeout.Infinite, Timeout.Infinite) : null;
        _onChanged = (_, _) => Wake();

        Current = this;
    }

    /// <summary>
    /// Begins, once those who listen have been told where: the first round may
    /// already have something to say. Windows is listened to from here on and
    /// not before, because it calls as soon as it is.
    /// </summary>
    public void Start()
    {
        _settings.Changed += _onChanged;
        _plan.Switched += Wake;
        Wake();
    }

    /// <summary>The one the program runs, for the bar's widgets to ask.</summary>
    public static CpuControl? Current { get; private set; }

    /// <summary>The profile or the refusals changed. Raised on a worker thread.</summary>
    public event Action? Changed;

    /// <summary>The profile chosen by hand, or by the power source.</summary>
    public string Chosen => _settings.Current.Processor.Profile;

    /// <summary>The profile in force: a running program's, or the chosen one.</summary>
    public string InForce { get; private set; } = CpuProfile.Normal;

    /// <summary>The program whose profile is in force, while one is.</summary>
    public string? Because { get; private set; }

    /// <summary>Whether Windows refused part of the last profile.</summary>
    public bool Refusing { get; private set; }

    /// <summary>Programs Windows would not keep to their cores, by file name.</summary>
    public ImmutableHashSet<string> Refused { get; private set; } =
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Something the person should hear about. Raised on a worker thread.</summary>
    public event Action<CpuNotice>? Noticed;

    /// <summary>
    /// Whether there is anything for the heat guard to do: it is on, how hard
    /// the processor runs is this program's doing, and Quiet is not in force
    /// already.
    /// </summary>
    public bool Guarding
    {
        get
        {
            ProcessorSettings chosen = _settings.Current.Processor;

            return chosen.HeatGuard
                && InForce != CpuProfile.Quiet
                && (chosen.Profile != CpuProfile.Normal
                    || chosen.OnBattery.Length > 0
                    || chosen.OnMains.Length > 0
                    || chosen.Programs.Any(r => r.Profile.Length > 0)
                    || Record.Values.Count > 0);
        }
    }

    /// <summary>What the plan says at this moment, whoever wrote it.</summary>
    public PlanNow Look()
    {
        Guid? plan = _plan.Active();
        bool mains = _plan.Mains();
        PlanBackup record = Record;

        uint? Read(Guid setting) => plan is { } scheme ? _plan.Read(scheme, setting, mains) : null;

        return new PlanNow(
            (plan is { } named ? _plan.Name(named) : null) ?? string.Empty,
            mains,
            Read(PowerPlan.Boost),
            Read(_hybrid ? PowerPlan.MaxFrequencyFast : PowerPlan.MaxFrequency),
            _hybrid ? Read(PowerPlan.MaxFrequency) : null,
            _plan.BaseClock(),
            record.HoldP,
            record.HoldE);
    }

    /// <summary>What is remembered of the plan, if it was on this computer.</summary>
    private PlanBackup Record =>
        _settings.Current.PlanBefore is { } before && before.Machine == Environment.MachineName
            ? before
            : new PlanBackup();

    /// <summary>
    /// Keeps these ceilings, in MHz, where neither the profile nor the plan
    /// has one; zeros let go of the ones that are kept.
    /// </summary>
    /// <remarks>
    /// "No limit" in the profile in force gives way to them: whoever asks for
    /// a ceiling there wants it now, not in the next profile.
    /// </remarks>
    public void Hold(int p, int e)
    {
        Volatile.Write(ref _asked, new Ceilings(p, e));

        SettingsModel current = _settings.Current;
        ProcessorSettings chosen = current.Processor;

        CpuProfile Limited(CpuProfile values) => values with
        {
            MaxP = p > 0 && values.MaxP == 0 ? -1 : values.MaxP,
            MaxE = e > 0 && values.MaxE == 0 ? -1 : values.MaxE,
        };

        _settings.Commit(
            current with
            {
                Processor = InForce switch
                {
                    CpuProfile.Quiet => chosen with { Quiet = Limited(chosen.Quiet) },
                    CpuProfile.Max => chosen with { Max = Limited(chosen.Max) },
                    _ => chosen,
                },
            },
            WriteReason.PowerPlan);

        Wake();
    }

    /// <summary>
    /// Puts Quiet in force for a processor that has been too hot for too long,
    /// and leaves it there until the person chooses a profile.
    /// </summary>
    public void Cool()
    {
        _tooHot = true;
        Wake();
    }

    /// <summary>Puts a profile in force, as a person choosing it.</summary>
    public void Choose(string profile, string what)
    {
        SettingsModel current = _settings.Current;

        if (current.Processor.Profile != profile)
        {
            _settings.Commit(
                current with { Processor = current.Processor with { Profile = profile } },
                WriteReason.UserAction,
                what);
        }
    }

    private void Wake()
    {
        if (!_disposed)
        {
            _timer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>One round: whatever has changed since the last one is put right.</summary>
    public void Pump()
    {
        bool watching;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                bool cooled = Quieten();
                ProcessorSettings chosen = _settings.Current.Processor;

                FollowPower(chosen);
                WatchPrograms(chosen.Programs);
                Reconcile();

                if (cooled)
                {
                    Noticed?.Invoke(CpuNotice.Cooled);
                }
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "cpu.control a round failed");
            }

            ProcessorSettings now = _settings.Current.Processor;
            watching = now.Programs.Length > 0 || _matched.Count > 0
                || now.OnBattery.Length > 0 || now.OnMains.Length > 0;
        }

        if (watching && !_disposed)
        {
            _timer?.Change(Beat, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Switches to Quiet when the heat has asked for it.</summary>
    private bool Quieten()
    {
        bool asked = _tooHot;
        _tooHot = false;

        if (!asked || !Guarding)
        {
            return false;
        }

        SettingsModel current = _settings.Current;
        _settings.Commit(
            current with { Processor = current.Processor with { Profile = CpuProfile.Quiet, Guarded = true } },
            WriteReason.PowerPlan);

        _cause = "too hot";
        return true;
    }

    /// <summary>Switches the profile when the machine is plugged in or unplugged.</summary>
    private void FollowPower(ProcessorSettings chosen)
    {
        if (chosen.OnBattery.Length == 0 && chosen.OnMains.Length == 0)
        {
            _mains = null;
            return;
        }

        bool mains = _plan.Mains();

        // The first look only notes where things stand: the profile chosen
        // by hand is kept until the power source actually changes. So does
        // every look while Quiet is there because of the heat.
        if (_mains is { } was && was != mains && !chosen.Guarded)
        {
            string next = mains ? chosen.OnMains : chosen.OnBattery;

            if (next.Length > 0 && next != chosen.Profile)
            {
                SettingsModel current = _settings.Current;
                _settings.Commit(
                    current with { Processor = current.Processor with { Profile = next } },
                    WriteReason.PowerPlan);

                _cause = mains ? "plugged in" : "unplugged";
                _log.LogInformation("cpu.control {Source}: profile {Profile}", mains ? "mains" : "battery", next);
            }
        }

        _mains = mains;
    }

    private void WatchPrograms(ImmutableArray<ProgramRule> rules)
    {
        if (!rules.SequenceEqual(_rules))
        {
            // Every process looked at again under the new rules - and any a
            // rule kept to some cores let go first, unless it is still kept to
            // the same ones.
            foreach ((uint id, (ProgramRule rule, _)) in _matched)
            {
                if (rule.Cores.Length > 0
                    && Find(rules, rule.Program)?.Cores != rule.Cores
                    && Cores.Keep(id, []))
                {
                    _log.LogInformation("cpu.cores {Program} ({Id}) let go", rule.Program, id);
                }
            }

            _matched.Clear();
            _seen.Clear();
            Refused = Refused.Clear();
            _rules = rules;
        }

        if (rules.IsEmpty)
        {
            return;
        }

        uint[] running = Cores.Running();
        var alive = running.ToHashSet();

        _seen.RemoveWhere(id => !alive.Contains(id));

        foreach (uint gone in _matched.Keys.Where(id => !alive.Contains(id)).ToList())
        {
            _matched.Remove(gone);
        }

        uint self = (uint)Environment.ProcessId;

        foreach (uint id in running)
        {
            if (id == self || !_seen.Add(id) || Cores.FileOf(id) is not { } file || Find(rules, file) is not { } rule)
            {
                continue;
            }

            _matched[id] = (rule, ++_order);

            if (rule.Cores is "p" or "e" && Cores.Here.Hybrid)
            {
                uint[] sets = [.. (rule.Cores == "p" ? Cores.Here.Performance : Cores.Here.Efficient).Select(p => p.CpuSet)];

                if (Cores.Keep(id, sets))
                {
                    _log.LogInformation("cpu.cores {Program} ({Id}) kept to the {Kind} cores", file, id, rule.Cores);
                    Refused = Refused.Remove(rule.Program);
                }
                else
                {
                    _log.LogWarning("cpu.cores {Program} ({Id}) refused by Windows", file, id);
                    Refused = Refused.Add(rule.Program);
                    Changed?.Invoke();
                }
            }
        }
    }

    private static ProgramRule? Find(ImmutableArray<ProgramRule> rules, string file) =>
        rules.FirstOrDefault(r => string.Equals(r.Program, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>Puts the profile that should be in force into the plan, when it is not already.</summary>
    private void Reconcile()
    {
        string? cause = _cause;
        _cause = null;

        ProcessorSettings chosen = _settings.Current.Processor;

        // The newest running program with a profile of its own wins over the
        // chosen one, for as long as it runs - but not over the heat.
        (ProgramRule Rule, long Order)? program = _matched.Values
            .Where(m => m.Rule.Profile.Length > 0 && !chosen.Guarded)
            .OrderByDescending(m => m.Order)
            .Select(m => ((ProgramRule, long)?)m)
            .FirstOrDefault();

        string id = program?.Rule.Profile ?? chosen.Profile;
        CpuProfile? values = Values(chosen, id);
        Guid? plan = _plan.Active() ?? _applied?.Plan;

        PlanBackup before = Record;

        if (Interlocked.Exchange(ref _asked, null) is { } asked)
        {
            // Somebody who has just decided about the ceiling needs no telling.
            before = before with
            {
                Machine = Environment.MachineName, HoldP = asked.P, HoldE = asked.E, Told = true,
            };
        }

        if (_applied == (id, values, plan, before.HoldP, before.HoldE))
        {
            return;
        }

        string why = cause
            ?? (_applied is not { } last ? "start"
                : last.Plan != plan ? "another plan switched on"
                : last.Id == id ? "changed on the page"
                : program is not null ? program.Value.Rule.Program + " is running"
                : Because is not null ? Because + " has ended"
                : "chosen");

        ProfileResult result = Profiles.Apply(_plan, values, _hybrid, before, Environment.MachineName);

        // Onto the settings as they are now, not as they were before the plan
        // was written: whatever the window committed meanwhile stays.
        _settings.Commit(_settings.Current with { PlanBefore = result.Before }, WriteReason.PowerPlan);

        WriteDown(_log, result, id, why);

        _applied = (id, values, plan, result.Before.HoldP, result.Before.HoldE);
        InForce = id;
        Because = program?.Rule.Program;
        Refusing = !result.Done;

        _log.LogInformation(
            "cpu.profile {Profile}{Because} done={Done} mode-refused={Mode}",
            id,
            Because is null ? string.Empty : " for " + Because,
            result.Done,
            result.ModeRefused);

        Changed?.Invoke();

        if (result.Kept)
        {
            Noticed?.Invoke(CpuNotice.CeilingKept);
        }

        if (result.Bare && !before.Told)
        {
            Noticed?.Invoke(CpuNotice.NoCeiling);
        }
    }

    /// <summary>Every value of the plan that has changed, by the names powercfg gives them.</summary>
    private static void WriteDown(ILogger log, ProfileResult result, string profile, string why)
    {
        static string Name(Guid setting) =>
            setting == PowerPlan.Boost ? "PERFBOOSTMODE"
            : setting == PowerPlan.MaxFrequencyFast ? "PROCFREQMAX1"
            : "PROCFREQMAX";

        foreach (PlanChange c in result.Foreign)
        {
            log.LogInformation(
                "cpu.plan {Plan} {Setting} {Side} is {Now}, not the {Was} written here: somebody else's now",
                c.Scheme, Name(c.Setting), c.Mains ? "AC" : "DC", c.Now, c.Was);
        }

        foreach (PlanChange c in result.Written)
        {
            log.LogInformation(
                "cpu.plan {Plan} {Setting} {Side} {Was} -> {Now}: {Profile}, {Why}",
                c.Scheme, Name(c.Setting), c.Mains ? "AC" : "DC", c.Was, c.Now, profile, why);
        }
    }

    /// <summary>
    /// Takes every change out of the plan, for an uninstall: once the program
    /// is gone nothing is left to take it back. The ceilings kept go as well -
    /// but like the chosen profile they stay in the settings, so a reinstall
    /// that kept them picks both up again.
    /// </summary>
    public static bool PutBack(SettingsService settings, ILogger log, IPowerPlan? plan = null)
    {
        PlanBackup before = settings.Current.PlanBefore;

        // Hybrid only matters for a profile's ceilings; there is none here.
        ProfileResult result = Profiles.Apply(
            plan ?? new WindowsPlan(), null, hybrid: false, before with { HoldP = 0, HoldE = 0 }, Environment.MachineName);

        settings.Commit(
            settings.Current with
            {
                PlanBefore = before.Machine == Environment.MachineName
                    ? result.Before with { HoldP = before.HoldP, HoldE = before.HoldE, Told = before.Told }
                    : result.Before,
            },
            WriteReason.PowerPlan);

        WriteDown(log, result, CpuProfile.Normal, "uninstall");
        log.LogInformation("cpu.plan put back done={Done} left={Left}", result.Done, result.Before.Values.Count);
        return result.Done;
    }

    private static CpuProfile? Values(ProcessorSettings chosen, string id) => id switch
    {
        CpuProfile.Quiet => chosen.Quiet,
        CpuProfile.Max => chosen.Max,
        _ => null,
    };

    /// <summary>
    /// Stops watching. A profile a running program put in force gives way to
    /// the chosen one first: the plan is not left as a game wanted it once
    /// nothing is left to take it back.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _settings.Changed -= _onChanged;
            _plan.Switched -= Wake;
            _timer?.Dispose();

            if (Because is not null)
            {
                try
                {
                    _matched.Clear();
                    _cause = "exit";
                    Reconcile();
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "cpu.control could not put the chosen profile back");
                }
            }

            if (Current == this)
            {
                Current = null;
            }
        }
    }
}
