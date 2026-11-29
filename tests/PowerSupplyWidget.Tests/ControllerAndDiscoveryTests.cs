using PowerSupplyWidget.Core;
using PowerSupplyWidget.Drivers.Keysight;
using PowerSupplyWidget.Drivers.Simulation;

namespace PowerSupplyWidget.Tests;

public class PowerSupplyControllerTests
{
    private static PowerSupplyController Create() =>
        new(new SimulatedPowerSupply(), TimeSpan.FromMilliseconds(20));

    [Fact]
    public async Task Commands_run_and_polls_publish_state()
    {
        using var controller = Create();
        var seen = new TaskCompletionSource<ControllerUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        controller.Updated += (_, u) =>
        {
            if (u.States is { } s && s[0].OutputEnabled && s[0].VoltageSetpoint == 2.5)
                seen.TrySetResult(u);
        };
        controller.Start();

        await controller.InvokeAsync(s => s.SetVoltage(1, 2.5));
        await controller.InvokeAsync(s => s.SetOutput(1, true));

        var update = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConnectionStatus.Connected, update.Status);
    }

    [Fact]
    public async Task Command_failures_reach_the_caller()
    {
        using var controller = Create();
        controller.Start();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            controller.InvokeAsync(s => s.SetVoltage(1, 100))
        );
    }

    [Fact]
    public async Task Fuse_mode_trips_both_outputs_on_overcurrent()
    {
        using var controller = Create();
        var tripped = new TaskCompletionSource<ControllerUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        controller.Updated += (_, u) =>
        {
            if (u.States?.All(s => s.IsTripped) == true)
                tripped.TrySetResult(u);
        };
        controller.Start();

        await controller.InvokeAsync(s =>
        {
            s.SetLimitMode(1, CurrentLimitMode.Fuse);
            s.SetCurrent(1, 0.01); // 3.3 V into 22 ohm draws 150 mA
            s.SetOutput(1, true);
        });

        var update = await tripped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(update.States!, s => Assert.False(s.OutputEnabled));
    }
}

public class InstrumentDiscoveryTests
{
    private sealed class FakeBus(Dictionary<string, FakeScpiTransport> instruments) : IInstrumentBus
    {
        public IReadOnlyList<string> FindResources(string pattern) => [.. instruments.Keys];

        public IScpiTransport Open(string address, TimeSpan timeout) =>
            instruments.TryGetValue(address, out var t)
                ? t
                : throw new IOException("Resource not found");
    }

    [Fact]
    public void Binds_supported_instruments_and_reports_the_rest()
    {
        var psu = new FakeScpiTransport("GPIB0::5::INSTR");
        psu.Responses["*IDN?"] = "Agilent Technologies,66311B,US1,A.01";
        psu.Responses["VOLT? MAX;CURR? MAX"] = "15.35;3.07";
        psu.Responses["VOLT:PROT? MAX"] = "22";
        var dmm = new FakeScpiTransport("GPIB0::22::INSTR");
        dmm.Responses["*IDN?"] = "HEWLETT-PACKARD,34401A,0,11-5-2";
        var bus = new FakeBus(new() { [psu.Address] = psu, [dmm.Address] = dmm });

        var result = new InstrumentDiscovery(bus, [new Keysight663xxFactory()]).Discover(
            ["GPIB?*INSTR", "GPIB0::9::INSTR"],
            TimeSpan.FromSeconds(1)
        );

        var supply = Assert.Single(result.Supplies);
        Assert.Equal("66311B", supply.Identity.Model);
        Assert.Single(supply.Channels);
        Assert.True(dmm.Disposed);
        Assert.Contains(result.Problems, p => p.Contains("34401A", StringComparison.Ordinal));
        Assert.Contains(result.Problems, p =>
            p.Contains("GPIB0::9::INSTR", StringComparison.Ordinal)
        );
    }
}
