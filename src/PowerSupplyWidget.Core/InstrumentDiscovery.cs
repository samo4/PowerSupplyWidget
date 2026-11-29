using System.Diagnostics;

namespace PowerSupplyWidget.Core;

public sealed record DiscoveryResult(
    IReadOnlyList<IPowerSupply> Supplies,
    IReadOnlyList<string> Problems
);

/// <summary>Finds instruments on a bus and binds each to the first driver that claims it.</summary>
public sealed class InstrumentDiscovery(
    IInstrumentBus bus,
    IReadOnlyList<IPowerSupplyDriverFactory> factories
)
{
    /// <param name="resources">
    /// VISA patterns (e.g. "GPIB?*INSTR") and/or explicit addresses (e.g. "GPIB0::5::INSTR").
    /// </param>
    public DiscoveryResult Discover(IEnumerable<string> resources, TimeSpan timeout)
    {
        var supplies = new List<IPowerSupply>();
        var problems = new List<string>();

        foreach (var address in Expand(resources, problems))
        {
            IScpiTransport? transport = null;
            try
            {
                transport = bus.Open(address, timeout);
                var identity = InstrumentIdentity.Parse(transport.Query("*IDN?"), address);
                var factory = factories.FirstOrDefault(f => f.CanHandle(identity));
                if (factory is null)
                {
                    problems.Add($"{address}: unsupported instrument {identity.Model}");
                    transport.Dispose();
                    continue;
                }
                supplies.Add(factory.Create(transport, identity));
            }
            catch (Exception ex)
            {
                Trace.TraceInformation($"Discovery skipped {address}: {ex.Message}");
                problems.Add($"{address}: {ex.Message}");
                transport?.Dispose();
            }
        }

        return new DiscoveryResult(supplies, problems);
    }

    private IEnumerable<string> Expand(IEnumerable<string> resources, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            IReadOnlyList<string> addresses;
            if (
                resource.Contains('?', StringComparison.Ordinal)
                || resource.Contains('*', StringComparison.Ordinal)
            )
            {
                try
                {
                    addresses = bus.FindResources(resource);
                }
                catch (Exception ex)
                {
                    problems.Add($"{resource}: {ex.Message}");
                    continue;
                }
            }
            else
            {
                addresses = [resource];
            }

            foreach (var address in addresses)
            {
                if (seen.Add(address))
                    yield return address;
            }
        }
    }
}
