using System.Collections.Immutable;
using Mcd.Sensors;
using Mcd.Sensors.Contracts;
using Shouldly;

namespace Mcd.Tests.Sensors;

/// <summary>Which of the readings says how hot the processor is.</summary>
public sealed class ProcessorHeatTests
{
    private readonly List<SensorDescriptor> _catalog = [];
    private readonly Dictionary<SensorKey, SensorReading> _readings = [];

    [Fact]
    public void TheHottestReadingOfTheWholeProcessorIsTaken()
    {
        Add("cpu", 91);
        Add("hwinfo", 97);

        Hottest().ShouldBe(97);
    }

    [Fact]
    public void ASingleCoreAnotherPartAndTheThermalZoneAreNotTheProcessor()
    {
        Add("cpu", 80);
        Add("cpu", 99, slot: "core-max", prominent: false);
        Add("nvml", 99, group: HardwareGroup.Gpu);
        Add("acpi", 99);
        Add("cpu", 99, slot: "power", kind: SensorKind.Power);

        Hottest().ShouldBe(80);
    }

    [Fact]
    public void AValueKeptFromBeforeIsNotAReading()
    {
        Add("cpu", 99, quality: Quality.Stale);

        Hottest().ShouldBeNull();

        // Though there is something that measures it.
        _catalog.ShouldContain(d => ProcessorHeat.Measures(d));
    }

    private double? Hottest() => ProcessorHeat.Of(
        _catalog,
        new SensorSnapshot(
            _readings.ToImmutableDictionary(),
            ImmutableDictionary<SensorKey, ImmutableArray<double>>.Empty,
            DateTimeOffset.UnixEpoch));

    private void Add(
        string provider,
        double value,
        HardwareGroup group = HardwareGroup.Cpu,
        string slot = "package",
        SensorKind kind = SensorKind.Temperature,
        bool prominent = true,
        Quality quality = Quality.Fresh)
    {
        SensorKey key = SensorKey.Make(provider, "part", kind, slot);
        _catalog.Add(new SensorDescriptor(key, kind, group, "part", "Part", "°C", Prominent: prominent));
        _readings[key] = new SensorReading(value, quality);
    }
}
