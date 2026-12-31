namespace Mcd.Core.Processor;

/// <summary>
/// Tells a processor that stays too hot from one that has touched the limit.
/// </summary>
/// <remarks>
/// A processor touches it at every start of a program, and that is what the
/// turbo is for. Staying there means that the cooling cannot carry it.
/// </remarks>
public sealed class HeatGuard
{
    /// <summary>Above this it is too hot, in degrees Celsius.</summary>
    public const double Limit = 95;

    /// <summary>For longer than this it is too long.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Readings further apart than this say nothing about the time between them.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);

    /// <summary>The first and the last reading of the stretch of heat there is now.</summary>
    private (TimeSpan From, TimeSpan To)? _hot;

    /// <summary>Takes one reading. True once it has been too hot for too long.</summary>
    /// <param name="at">When it was read, by a clock that is never set back.</param>
    public bool TooLong(double degrees, TimeSpan at)
    {
        if (degrees <= Limit)
        {
            _hot = null;
            return false;
        }

        TimeSpan from = _hot is { } hot && at - hot.To <= Gap ? hot.From : at;
        bool fired = at - from > Patience;
        _hot = fired ? null : (from, at);
        return fired;
    }

    /// <summary>Starts the count again.</summary>
    public void Forget() => _hot = null;
}
