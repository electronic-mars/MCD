using System.Collections.Immutable;
using System.Globalization;
using Mcd.Core.Settings;
using Mcd.Interop.Machine;

namespace Mcd.Core.Processor;

/// <summary>The power plan as the profiles see it: the real one, or a test's.</summary>
public interface IPowerPlan
{
    Guid? Active();

    uint? Read(Guid scheme, Guid setting, bool mains);

    bool Write(Guid scheme, Guid setting, bool mains, uint value);

    bool Apply(Guid scheme);

    Guid? Mode();

    bool SetMode(Guid mode);

    /// <summary>The name Windows shows for a plan.</summary>
    string? Name(Guid scheme);

    /// <summary>What the processor runs at without the turbo, in MHz, or 0 when Windows will not say.</summary>
    uint BaseClock();

    /// <summary>Whether the machine is plugged in.</summary>
    bool Mains();

    /// <summary>
    /// A plan has been put in force: another one, or the same one again. Told
    /// on a thread of Windows' own; which plan it is, is for the one told to ask.
    /// </summary>
    event Action? Switched;
}

/// <summary>The power plan Windows has.</summary>
public sealed class WindowsPlan : IPowerPlan
{
    public Guid? Active() => PowerPlan.Active();

    public uint? Read(Guid scheme, Guid setting, bool mains) => PowerPlan.Read(scheme, setting, mains);

    public bool Write(Guid scheme, Guid setting, bool mains, uint value) =>
        PowerPlan.Write(scheme, setting, mains, value);

    public bool Apply(Guid scheme) => PowerPlan.Apply(scheme);

    public Guid? Mode() => PowerPlan.Mode();

    public bool SetMode(Guid mode) => PowerPlan.SetMode(mode);

    public string? Name(Guid scheme) => PowerPlan.Name(scheme);

    public uint BaseClock() => PowerPlan.BaseClock();

    public bool Mains() => Power.Read().Plugged;

    public event Action? Switched
    {
        add => PlanWatch.Switched += value;
        remove => PlanWatch.Switched -= value;
    }
}

/// <summary>What the plan in force says about the processor, on the side in use.</summary>
/// <param name="Plan">The plan's name, as Windows shows it.</param>
/// <param name="Mains">Whether it is the side for the mains.</param>
/// <param name="Boost">The turbo: 0 off, anything else on; null when Windows will not say.</param>
/// <param name="P">
/// The ceiling of the performance cores - of every core, on a processor with
/// one kind - in MHz, 0 for none.
/// </param>
/// <param name="E">The same for the efficient cores; null on a processor with one kind.</param>
/// <param name="HoldP">The ceiling this program keeps: see <see cref="PlanBackup.HoldP"/>.</param>
/// <param name="HoldE">The same for the efficient cores.</param>
public sealed record PlanNow(
    string Plan, bool Mains, uint? Boost, uint? P, uint? E, uint BaseClock, int HoldP, int HoldE)
{
    /// <summary>Whether some of the cores have no ceiling.</summary>
    public bool Open => P == 0 || E == 0;

    /// <summary>Whether this program keeps a ceiling.</summary>
    public bool Held => HoldP > 0 || HoldE > 0;
}

/// <summary>One value of a plan, for the log: what it was and what it is now.</summary>
public readonly record struct PlanChange(Guid Scheme, Guid Setting, bool Mains, uint Was, uint Now);

/// <summary>What putting a profile into the plan came to.</summary>
/// <param name="Before">What the plan had before, as it must be remembered from now on.</param>
/// <param name="Done">Whether Windows took every value of the plan.</param>
/// <param name="ModeRefused">
/// Whether the power mode could not be set - which is the ordinary state of
/// affairs under any plan but Balanced, where Windows offers no modes at all.
/// </param>
public sealed record ProfileResult(PlanBackup Before, bool Done, bool ModeRefused)
{
    /// <summary>Every value written, in the order it was.</summary>
    public ImmutableArray<PlanChange> Written { get; init; } = [];

    /// <summary>
    /// Values somebody else has changed since this program wrote them: what
    /// was written, and what is there now.
    /// </summary>
    public ImmutableArray<PlanChange> Foreign { get; init; } = [];

    /// <summary>Whether a ceiling that would have gone with its profile was kept.</summary>
    public bool Kept { get; init; }

    /// <summary>Whether this left the turbo on without a ceiling, where it was not before.</summary>
    public bool Bare { get; init; }
}

/// <summary>
/// Puts a profile into the power plan, and takes it out again.
/// </summary>
/// <remarks>
/// <para>
/// Every value is read before it is first written and kept, so that Normal
/// is the plan as it was - whoever set it - and not some default of Windows'
/// own. What was written is kept beside it: a value that says something else
/// by now is somebody else's, and is left to them. Going from one profile to
/// another puts back what the second one leaves alone.
/// </para>
/// <para>
/// All but one thing: a ceiling is not taken from a plan that has none of its
/// own. An i9-14900HX in a laptop ran at 96 to 100 degrees without one, so it
/// stays until the person lets it go.
/// </para>
/// <para>
/// The values go to both the mains and the battery side of the plan: a
/// profile is what the processor does now, plugged in or not. Switching by
/// the power source is the profile changing, not the plan doing it. And they
/// go to every plan a profile has been put into, not only the one in force:
/// another program going back to the first one finds the profile there.
/// </para>
/// </remarks>
public static class Profiles
{
    private const string ModeKey = "mode";

    private static readonly Guid[] Settings = [PowerPlan.MaxFrequencyFast, PowerPlan.MaxFrequency, PowerPlan.Boost];

    /// <summary>
    /// The ceilings offered where there are none, in MHz: what the owner of an
    /// i9-14900HX laptop settled on after it had overheated without them.
    /// </summary>
    /// <remarks>
    /// Not below the base clock, where a ceiling takes away more than the turbo.
    /// </remarks>
    public static (int P, int E) Offer(uint baseClock) =>
        (Math.Max(3800, (int)baseClock), Math.Max(3600, (int)baseClock));

    /// <summary>
    /// Puts <paramref name="profile"/> into the plan in force; null takes every
    /// change out again.
    /// </summary>
    /// <param name="hybrid">
    /// Whether the processor has two kinds of core. With one kind, the
    /// performance cores' ceiling is the only one, and it is the plan's
    /// ordinary maximum frequency.
    /// </param>
    /// <param name="machine">This computer's name: a record made on another one is not used.</param>
    public static ProfileResult Apply(
        IPowerPlan plan, CpuProfile? profile, bool hybrid, PlanBackup before, string machine)
    {
        if (before.Machine != machine)
        {
            before = new PlanBackup();
        }

        ImmutableDictionary<string, string>.Builder kept = before.Values.ToBuilder();
        ImmutableDictionary<string, string>.Builder wrote = before.Wrote.ToBuilder();
        ImmutableArray<PlanChange>.Builder written = ImmutableArray.CreateBuilder<PlanChange>();
        ImmutableArray<PlanChange>.Builder foreign = ImmutableArray.CreateBuilder<PlanChange>();
        int holdP = before.HoldP;
        int holdE = before.HoldE;

        Guid? active = plan.Active();
        bool done = active is not null || profile is null;
        bool bare = false;

        foreach (Guid scheme in before.Values.Keys.Select(k => Parse(k)?.Scheme).Append(active).OfType<Guid>().Distinct())
        {
            var steps = new List<Step>();

            foreach (bool mains in (bool[])[true, false])
            {
                foreach (Guid setting in Settings)
                {
                    string key = Key(scheme, setting, mains);
                    bool ceiling = setting == PowerPlan.MaxFrequency || (setting == PowerPlan.MaxFrequencyFast && hybrid);
                    bool efficient = setting == PowerPlan.MaxFrequency && hybrid;

                    int asked = profile is null ? -1
                        : setting == PowerPlan.Boost ? profile.Boost
                        : !ceiling ? -1
                        : efficient ? profile.MaxE : profile.MaxP;

                    uint? original = Number(kept, key);

                    // Not changed if it could not be read: a value nobody can
                    // put back is not a value to change.
                    if (plan.Read(scheme, setting, mains) is not { } now)
                    {
                        if (scheme == active)
                        {
                            done &= original is null && asked < 0;
                        }
                        else
                        {
                            // The whole plan is gone, and what it had with it.
                            kept.Remove(key);
                            wrote.Remove(key);
                        }

                        continue;
                    }

                    // A record made before 0.1.26 does not say what was
                    // written: the profile does, for as long as it says anything.
                    uint? last = Number(wrote, key) ?? (asked >= 0 ? (uint)asked : null);
                    bool mine = original is not null && (last is null || last == now);

                    if (original is not null && !mine)
                    {
                        foreign.Add(new PlanChange(scheme, setting, mains, last!.Value, now));
                    }

                    uint own = mine ? original!.Value : now;
                    uint want = asked >= 0 ? (uint)asked : own;

                    if (ceiling && asked < 0 && own == 0)
                    {
                        ref int hold = ref efficient ? ref holdE : ref holdP;

                        if (hold < 0 && now > 0)
                        {
                            (int p, int e) = Offer(plan.BaseClock());
                            hold = Math.Max((int)now, efficient ? e : p);
                        }

                        want = (uint)Math.Max(hold, 0);
                    }

                    steps.Add(new Step(key, setting, mains, now, own, want, mine));
                }
            }

            var stands = steps.ToDictionary(s => (s.Setting, s.Mains), s => s.Now);
            var refused = new HashSet<bool>();

            bool Open(bool mains) =>
                stands.GetValueOrDefault((PowerPlan.Boost, mains)) > 0
                && steps.Any(s => s.Mains == mains && s.Setting != PowerPlan.Boost
                    && (hybrid || s.Setting == PowerPlan.MaxFrequency)
                    && stands[(s.Setting, mains)] == 0);

            bool[] open = [Open(true), Open(false)];

            // A ceiling before the turbo it is for, and one that goes after it.
            foreach (Step step in steps.OrderBy(s => s.Setting == PowerPlan.Boost ? 1 : s.Want > 0 ? 0 : 2))
            {
                bool turbo = step.Setting == PowerPlan.Boost;
                bool taken = step.Want == step.Now;

                // No turbo where Windows would not have the ceiling.
                if (!taken && !(turbo && step.Want > 0 && refused.Contains(step.Mains)))
                {
                    taken = plan.Write(scheme, step.Setting, step.Mains, step.Want);

                    if (taken)
                    {
                        written.Add(new PlanChange(scheme, step.Setting, step.Mains, step.Now, step.Want));
                        stands[(step.Setting, step.Mains)] = step.Want;
                    }
                    else if (!turbo)
                    {
                        refused.Add(step.Mains);
                    }
                }

                done &= taken;

                if (taken && step.Want != step.Own)
                {
                    kept[step.Key] = step.Own.ToString(CultureInfo.InvariantCulture);
                    wrote[step.Key] = step.Want.ToString(CultureInfo.InvariantCulture);
                }
                else if (taken || !step.Mine)
                {
                    kept.Remove(step.Key);
                    wrote.Remove(step.Key);
                }
            }

            if (scheme == active)
            {
                bare = (Open(true) && !open[0]) || (Open(false) && !open[1]);
            }
        }

        if (active is { } inForce && written.Any(w => w.Scheme == inForce))
        {
            done &= plan.Apply(inForce);
        }

        // The power mode last: applying the plan again must not be what
        // decides it.
        bool modeRefused = false;

        if (ModeOf(profile?.Mode) is { } mode)
        {
            bool fresh = !kept.ContainsKey(ModeKey);

            if (fresh && plan.Mode() is { } had)
            {
                kept[ModeKey] = had.ToString("D");
            }

            if (!plan.SetMode(mode))
            {
                modeRefused = true;

                if (fresh)
                {
                    kept.Remove(ModeKey);
                }
            }
        }
        else if (kept.TryGetValue(ModeKey, out string? had))
        {
            if (!Guid.TryParse(had, out Guid back) || plan.SetMode(back))
            {
                kept.Remove(ModeKey);
            }
            else
            {
                modeRefused = true;
            }
        }

        bool anything = kept.Count > 0 || holdP >= 0 || holdE >= 0 || before.Told || bare;

        return new ProfileResult(
            new PlanBackup
            {
                Machine = anything ? machine : string.Empty,
                Values = kept.ToImmutable(),
                Wrote = wrote.ToImmutable(),
                HoldP = holdP,
                HoldE = holdE,
                Told = before.Told || bare,
            },
            done,
            modeRefused)
        {
            Written = written.ToImmutable(),
            Foreign = foreign.ToImmutable(),
            Kept = holdP > before.HoldP || holdE > before.HoldE,
            Bare = bare,
        };
    }

    /// <summary>One value of one side of a plan, and what becomes of it.</summary>
    /// <param name="Now">What the plan says.</param>
    /// <param name="Own">What it would say without this program.</param>
    /// <param name="Want">What it is to say.</param>
    /// <param name="Mine">Whether what it says was written by this program.</param>
    private readonly record struct Step(string Key, Guid Setting, bool Mains, uint Now, uint Own, uint Want, bool Mine);

    private static uint? Number(ImmutableDictionary<string, string>.Builder values, string key) =>
        values.TryGetValue(key, out string? value) && uint.TryParse(value, CultureInfo.InvariantCulture, out uint number)
            ? number
            : null;

    private static Guid? ModeOf(string? mode) => mode switch
    {
        CpuProfile.Efficiency => PowerPlan.Efficiency,
        CpuProfile.Balanced => PowerPlan.Balanced,
        CpuProfile.Performance => PowerPlan.Performance,
        _ => null,
    };

    private static string Key(Guid scheme, Guid setting, bool mains) =>
        $"{scheme:D}/{setting:D}/{(mains ? "ac" : "dc")}";

    private static (Guid Scheme, Guid Setting, bool Mains)? Parse(string key)
    {
        string[] parts = key.Split('/');

        return parts.Length == 3
            && Guid.TryParse(parts[0], out Guid scheme)
            && Guid.TryParse(parts[1], out Guid setting)
            && parts[2] is "ac" or "dc"
                ? (scheme, setting, parts[2] == "ac")
                : null;
    }
}
