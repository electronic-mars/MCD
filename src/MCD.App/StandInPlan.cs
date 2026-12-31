#if SELFTEST
using Mcd.Core.Processor;
using Mcd.Interop.Machine;

namespace Mcd.App;

/// <summary>
/// A power plan in memory for a trial run: the real one is the whole
/// machine's, and what is written into it outlives the run.
/// </summary>
internal sealed class StandInPlan : IPowerPlan
{
    private static readonly Guid Scheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private readonly Dictionary<(Guid Setting, bool Mains), uint> _values = [];
    private Guid _mode = PowerPlan.Balanced;

    private StandInPlan(uint boost, uint p, uint e)
    {
        foreach (bool mains in (bool[])[true, false])
        {
            _values[(PowerPlan.Boost, mains)] = boost;
            _values[(PowerPlan.MaxFrequencyFast, mains)] = p;
            _values[(PowerPlan.MaxFrequency, mains)] = e;
        }
    }

    /// <summary>The one MCD_PLAN asks for: the turbo and the two ceilings, as in "2,0,0".</summary>
    public static StandInPlan? Asked() =>
        Environment.GetEnvironmentVariable("MCD_PLAN")?.Split(',') is [var boost, var p, var e]
            ? new StandInPlan(uint.Parse(boost), uint.Parse(p), uint.Parse(e))
            : null;

    public Guid? Active() => Scheme;

    public uint? Read(Guid scheme, Guid setting, bool mains) =>
        scheme == Scheme && _values.TryGetValue((setting, mains), out uint value) ? value : null;

    public bool Write(Guid scheme, Guid setting, bool mains, uint value)
    {
        _values[(setting, mains)] = value;
        return true;
    }

    public bool Apply(Guid scheme) => true;

    public Guid? Mode() => _mode;

    public bool SetMode(Guid mode)
    {
        _mode = mode;
        return true;
    }

    public string? Name(Guid scheme) => "Balanced";

    public uint BaseClock() => 2200;

    public bool Mains() => true;

    public event Action? Switched
    {
        add { }
        remove { }
    }
}
#endif
