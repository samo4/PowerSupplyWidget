using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Tests;

public class EngineeringValueTests
{
    [Theory]
    [InlineData("3.3", "V", 3.3)]
    [InlineData("3,3", "V", 3.3)]
    [InlineData(" 5 V ", "V", 5)]
    [InlineData("500m", "A", 0.5)]
    [InlineData("250 mA", "A", 0.25)]
    [InlineData("20uA", "A", 20e-6)]
    public void Parses_what_people_type(string text, string unit, double expected)
    {
        Assert.True(EngineeringValue.TryParse(text, unit, out var value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    [InlineData("NaN")]
    public void Rejects_garbage(string text) =>
        Assert.False(EngineeringValue.TryParse(text, "V", out _));

    [Theory]
    [InlineData(0.12345, "123.45 mA")]
    [InlineData(1.5, "1.500 A")]
    [InlineData(double.NaN, "—")]
    public void Formats_current(double amps, string expected) =>
        Assert.Equal(expected, EngineeringValue.FormatCurrent(amps));
}

public class OvpPolicyTests
{
    private static readonly ChannelInfo Out1 = new(1, "Out 1", 15, 3, MaxOvp: 22);
    private static readonly ChannelInfo Out2 = new(2, "Out 2", 12, 1.5);
    private readonly OvpPolicy _policy = new(margin: 0.5);

    private static ChannelState State(double setpoint, bool ovpOn, double ovp, int channel = 1) =>
        new(
            channel,
            setpoint,
            0.5,
            0,
            0,
            false,
            CurrentLimitMode.Fuse,
            RegulationState.Off,
            null,
            ovpOn,
            ovp
        );

    [Theory]
    [InlineData(3.0, false)] // below OVP: no prompt
    [InlineData(4.5, false)] // no fixed "safe voltage" any more
    [InlineData(12.0, true)]
    [InlineData(5.5, true)] // exactly at the level trips too
    [InlineData(5.2, true)] // below the level, but less than the margin of headroom
    [InlineData(5.0, false)] // exactly the margin of headroom
    public void Setpoint_is_judged_against_ovp_only(double requested, bool prompts)
    {
        var review = _policy.ReviewSetpoint(Out1, State(1.8, true, 5.5), requested);
        Assert.Equal(prompts, review.NeedsConfirmation);
    }

    [Fact]
    public void Raise_goes_to_requested_plus_margin()
    {
        var raise = Assert.Single(_policy.ReviewSetpoint(Out1, State(3.3, true, 4), 12).Raises);
        Assert.Equal(new OvpReview.Raise(1, 12, 4, 12.5), raise);
    }

    [Fact]
    public void Disabled_or_missing_ovp_never_prompts()
    {
        Assert.False(_policy.ReviewSetpoint(Out1, State(5, false, 4), 14).NeedsConfirmation);
        Assert.False(
            _policy.ReviewSetpoint(Out2, State(5, true, double.NaN, 2), 11).NeedsConfirmation
        );
    }

    [Fact]
    public void Ovp_is_capped_at_its_maximum_and_rejected_beyond()
    {
        var wide = new ChannelInfo(1, "Out", 30, 3, MaxOvp: 22);
        Assert.Equal(22, _policy.ReviewSetpoint(wide, State(20, true, 21), 21.8).Raises[0].RaiseTo);

        var review = _policy.ReviewSetpoint(wide, State(20, true, 21), 22);
        Assert.NotNull(review.Problem);
        Assert.False(review.NeedsConfirmation);
    }

    [Fact]
    public void Output_on_checks_every_energized_channel()
    {
        // 12 V left above OVP 5.5 V (e.g. from the front panel): switching on would trip.
        var review = _policy.ReviewOutputOn([
            (Out1, State(12, true, 5.5)),
            (Out2, State(5, true, double.NaN, 2)),
        ]);
        var raise = Assert.Single(review.Raises);
        Assert.Equal(12.5, raise.RaiseTo);

        Assert.False(_policy.ReviewOutputOn([(Out1, State(3.3, true, 5.5))]).NeedsConfirmation);
    }
}

public class InstrumentIdentityTests
{
    [Fact]
    public void Parses_idn()
    {
        var id = InstrumentIdentity.Parse(
            "Agilent Technologies,66309D,US123,A.03.01\n",
            "GPIB0::5::INSTR"
        );
        Assert.Equal("66309D", id.Model);
        Assert.Equal("US123", id.SerialNumber);
        Assert.Equal("66309D:US123", id.Key);
    }
}
