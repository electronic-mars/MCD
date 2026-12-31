using Mcd.Sensors.Contracts;
using Mcd.Sensors.Providers;

namespace Mcd.Sensors;

/// <summary>How hot the processor is, out of everything that is measured.</summary>
public static class ProcessorHeat
{
    /// <summary>Whether a sensor gives the temperature of the whole processor.</summary>
    /// <remarks>
    /// The firmware's thermal zone goes by the processor's name on the bar and
    /// does not count here: it is asked every ten seconds only, and where in
    /// the machine it measures is the firmware's own business.
    /// </remarks>
    public static bool Measures(SensorDescriptor sensor) =>
        sensor is { Kind: SensorKind.Temperature, Group: HardwareGroup.Cpu, Prominent: true }
        && !sensor.Key.Value.StartsWith(AcpiThermalProvider.ProviderId + "/", StringComparison.Ordinal);

    /// <summary>The hottest of those, or null when none was read this time.</summary>
    public static double? Of(IEnumerable<SensorDescriptor> catalog, SensorSnapshot snapshot) =>
        catalog
            .Where(Measures)
            .Select(d => snapshot[d.Key])
            .Where(r => r.Quality == Quality.Fresh && r.HasValue)
            .Max(r => (double?)r.Value);
}
