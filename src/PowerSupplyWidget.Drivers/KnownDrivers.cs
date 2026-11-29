using PowerSupplyWidget.Core;
using PowerSupplyWidget.Drivers.Keysight;

namespace PowerSupplyWidget.Drivers;

/// <summary>Every driver the app knows about. Add new power supply families here.</summary>
public static class KnownDrivers
{
    public static IReadOnlyList<IPowerSupplyDriverFactory> Create(double powerLineHz) =>
        [new Keysight663xxFactory(powerLineHz)];
}
