using Mcd.Core.Processor;
using Mcd.Interop.Machine;

namespace Mcd.Tests.Processor;

/// <summary>
/// The power plans in memory. Balanced carries the ceilings an owner put
/// there, High performance is the way Windows ships it: the keenest turbo and
/// no ceiling at all.
/// </summary>
internal sealed class FakePlan : IPowerPlan
{
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public Guid Scheme = Balanced;
    public Guid CurrentMode = PowerPlan.Balanced;
    public bool Modes = true;
    public bool Locked;
    public int Applied;
    public readonly Dictionary<(Guid Scheme, Guid Setting, bool Mains), uint> Values = [];

    /// <summary>Settings Windows will not have written, one by one.</summary>
    public readonly HashSet<Guid> Refused = [];

    /// <summary>Every value written, in the order it was.</summary>
    public readonly List<(Guid Scheme, Guid Setting, bool Mains, uint Value)> Written = [];

    public FakePlan()
    {
        Set(Balanced, boost: 4, maxP: 3800, maxE: 3600);
        Set(HighPerformance, boost: 2, maxP: 0, maxE: 0);
    }

    /// <summary>Another program - a batch file, powercfg - writing the plan, both sides of it.</summary>
    public void Set(Guid scheme, uint? boost = null, uint? maxP = null, uint? maxE = null)
    {
        foreach (bool mains in new[] { true, false })
        {
            Values[(scheme, PowerPlan.Boost, mains)] = boost ?? Values[(scheme, PowerPlan.Boost, mains)];
            Values[(scheme, PowerPlan.MaxFrequencyFast, mains)] = maxP ?? Values[(scheme, PowerPlan.MaxFrequencyFast, mains)];
            Values[(scheme, PowerPlan.MaxFrequency, mains)] = maxE ?? Values[(scheme, PowerPlan.MaxFrequency, mains)];
        }
    }

    /// <summary>The turbo and the two ceilings of a plan, which the profiles keep the same on both sides.</summary>
    public (uint Boost, uint MaxP, uint MaxE) Of(Guid scheme)
    {
        var mains = (Values[(scheme, PowerPlan.Boost, true)], Values[(scheme, PowerPlan.MaxFrequencyFast, true)], Values[(scheme, PowerPlan.MaxFrequency, true)]);
        var battery = (Values[(scheme, PowerPlan.Boost, false)], Values[(scheme, PowerPlan.MaxFrequencyFast, false)], Values[(scheme, PowerPlan.MaxFrequency, false)]);

        return mains == battery ? mains : throw new InvalidOperationException($"mains {mains}, battery {battery}");
    }

    public Guid? Active() => Scheme;

    public uint? Read(Guid scheme, Guid setting, bool mains) =>
        Values.TryGetValue((scheme, setting, mains), out uint v) ? v : null;

    public bool Write(Guid scheme, Guid setting, bool mains, uint value)
    {
        if (Locked || Refused.Contains(setting))
        {
            return false;
        }

        Values[(scheme, setting, mains)] = value;
        Written.Add((scheme, setting, mains, value));
        return true;
    }

    public bool Apply(Guid scheme)
    {
        Applied++;
        return true;
    }

    public Guid? Mode() => Modes ? CurrentMode : null;

    public bool SetMode(Guid mode)
    {
        if (!Modes)
        {
            return false;
        }

        CurrentMode = mode;
        return true;
    }

    public string? Name(Guid scheme) => scheme == Balanced ? "Balanced" : "High performance";

    public uint BaseClock() => Base;

    public uint Base = 2200;

    public bool Mains() => Plugged;

    public bool Plugged = true;

    private Action? _switched;

    /// <summary>Whoever begins to listen is called at once, on another thread: Windows does the same.</summary>
    public event Action? Switched
    {
        add
        {
            _switched += value;
            ThreadPool.QueueUserWorkItem(_ => value?.Invoke());
        }

        remove => _switched -= value;
    }

    /// <summary>Another program puts a plan in force - the same one again, as powercfg does, or another.</summary>
    public void Switch(Guid scheme)
    {
        Scheme = scheme;
        _switched?.Invoke();
    }

    public Dictionary<(Guid, Guid, bool), uint> Copy() => new(Values);
}
