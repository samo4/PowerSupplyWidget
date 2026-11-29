using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Tests;

public class SoftStartTests
{
    private static readonly RampSettings Ramp = new(0.25, TimeSpan.Zero);

    /// <summary>Records the calls a driver receives.</summary>
    private sealed class RecordingSupply : IPowerSupply
    {
        public List<string> Calls { get; } = [];

        public InstrumentIdentity Identity { get; } = new("Test", "T1", "1", "1", "TEST");

        public IReadOnlyList<ChannelInfo> Channels { get; } =
        [new(1, "Out 1", 15, 3, MaxOvp: 22), new(2, "Out 2", 12, 1.5)];

        public bool OutputsCoupled => true;

        public bool LimitModeCoupled => true;

        public IReadOnlyList<ChannelState> ReadState() => [];

        public void SetVoltage(int channel, double volts) =>
            Calls.Add(FormattableString.Invariant($"V{channel} {volts:0.###}"));

        public void SetCurrent(int channel, double amps) => Calls.Add($"I{channel} {amps}");

        public void SetOutput(int channel, bool enabled) => Calls.Add(enabled ? "ON" : "OFF");

        public void SetLimitMode(int channel, CurrentLimitMode mode) => Calls.Add($"MODE {mode}");

        public void SetOverVoltageProtection(int channel, double volts) =>
            Calls.Add($"OVP{channel} {volts}");

        public void ClearProtection(int channel) => Calls.Add("CLEAR");

        public void ReturnToLocal() { }

        public void Dispose() { }
    }

    [Fact]
    public void Increase_with_output_on_ramps_in_steps_and_lands_on_target()
    {
        var psu = new RecordingSupply();

        SoftStart.SetVoltage(psu, 1, from: 1, to: 2, outputOn: true, Ramp);

        Assert.Equal(["V1 1.25", "V1 1.5", "V1 1.75", "V1 2", "V1 2"], psu.Calls);
    }

    [Theory]
    [InlineData(5.0, 3.0, true)] // decrease
    [InlineData(1.0, 12.0, false)] // output off
    [InlineData(1.0, 1.2, true)] // smaller than one step
    public void Other_changes_are_a_single_step(double from, double to, bool outputOn)
    {
        var psu = new RecordingSupply();

        SoftStart.SetVoltage(psu, 1, from, to, outputOn, Ramp);

        Assert.Equal([FormattableString.Invariant($"V1 {to:0.###}")], psu.Calls);
    }

    [Fact]
    public void Turn_on_starts_every_energized_channel_at_zero_and_ramps_them_together()
    {
        var psu = new RecordingSupply();

        SoftStart.TurnOn(psu, 1, [(1, 0.75), (2, 0.5)], Ramp);

        Assert.Equal(
            [
                "V1 0",
                "V2 0",
                "ON",
                "V1 0.25",
                "V2 0.25",
                "V1 0.5",
                "V2 0.5",
                "V1 0.75",
                "V1 0.75",
                "V2 0.5",
            ],
            psu.Calls
        );
    }

    [Fact]
    public void Reset_leaves_the_output_off_and_only_clears_protection()
    {
        var psu = new RecordingSupply();

        psu.ResetProtection(1);

        Assert.Equal(["OFF", "CLEAR"], psu.Calls);
    }

    [Fact]
    public void Disabled_ramp_behaves_like_the_plain_driver()
    {
        var psu = new RecordingSupply();

        SoftStart.SetVoltage(psu, 1, 1, 12, true, RampSettings.Off);
        SoftStart.TurnOn(psu, 1, [(1, 12)], RampSettings.Off);

        Assert.Equal(["V1 12", "ON"], psu.Calls);
    }
}
