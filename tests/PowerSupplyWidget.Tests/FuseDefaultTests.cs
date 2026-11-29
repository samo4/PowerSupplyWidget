using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Tests;

public class FuseDefaultTests
{
    /// <summary>A supply whose reported state is set by the test; records mode changes.</summary>
    private sealed class StateSupply(bool coupled, params ChannelState[] states) : IPowerSupply
    {
        public List<string> Calls { get; } = [];

        public InstrumentIdentity Identity { get; } = new("Test", "T1", "1", "1", "TEST");

        public IReadOnlyList<ChannelInfo> Channels { get; } =
        [new(1, "Out 1", 15, 3, MaxOvp: 22), new(2, "Out 2", 12, 1.5)];

        public bool OutputsCoupled => coupled;

        public bool LimitModeCoupled => coupled;

        public IReadOnlyList<ChannelState> ReadState() => states;

        public void SetLimitMode(int channel, CurrentLimitMode mode) =>
            Calls.Add($"MODE{channel} {mode}");

        public void SetVoltage(int channel, double volts) { }

        public void SetCurrent(int channel, double amps) { }

        public void SetOutput(int channel, bool enabled) { }

        public void SetOverVoltageProtection(int channel, double volts) { }

        public void ClearProtection(int channel) { }

        public void ReturnToLocal() { }

        public void Dispose() { }
    }

    private static ChannelState State(
        int channel,
        CurrentLimitMode mode,
        bool on = false,
        RegulationState regulation = RegulationState.Off
    ) => new(channel, 3.3, 0.5, 0, 0, on, mode, regulation, null);

    [Fact]
    public void Coupled_supply_in_cc_is_switched_once()
    {
        var psu = new StateSupply(
            coupled: true,
            State(1, CurrentLimitMode.ConstantCurrent),
            State(2, CurrentLimitMode.ConstantCurrent)
        );

        Assert.Empty(psu.EnsureFuseMode());
        Assert.Equal(["MODE1 Fuse"], psu.Calls);
    }

    [Fact]
    public void Already_in_fuse_mode_sends_nothing()
    {
        var psu = new StateSupply(
            true,
            State(1, CurrentLimitMode.Fuse),
            State(2, CurrentLimitMode.Fuse)
        );

        Assert.Empty(psu.EnsureFuseMode());
        Assert.Empty(psu.Calls);
    }

    [Fact]
    public void Output_that_is_limiting_now_is_not_tripped()
    {
        var psu = new StateSupply(
            coupled: true,
            State(1, CurrentLimitMode.ConstantCurrent, on: true, RegulationState.ConstantVoltage),
            State(2, CurrentLimitMode.ConstantCurrent, on: true, RegulationState.ConstantCurrent)
        );

        Assert.Equal([2], psu.EnsureFuseMode());
        Assert.Empty(psu.Calls);
    }

    [Fact]
    public void Independent_channels_are_decided_one_by_one()
    {
        var psu = new StateSupply(
            coupled: false,
            State(1, CurrentLimitMode.ConstantCurrent),
            State(2, CurrentLimitMode.ConstantCurrent, on: true, RegulationState.ConstantCurrent)
        );

        Assert.Equal([2], psu.EnsureFuseMode());
        Assert.Equal(["MODE1 Fuse"], psu.Calls);
    }
}
