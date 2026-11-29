using PowerSupplyWidget.Core;
using PowerSupplyWidget.Drivers.Keysight;

namespace PowerSupplyWidget.Tests;

public class Keysight663xxTests
{
    private const string StatusQuery =
        "STAT:OPER:COND?;:STAT:QUES:COND?;:OUTP?;:CURR:PROT:STAT?;"
        + ":VOLT:PROT?;:VOLT:PROT:STAT?;:VOLT?;CURR?;:VOLT2?;CURR2?";

    private static readonly InstrumentIdentity Identity = InstrumentIdentity.Parse(
        "Agilent Technologies,66309D,US12345678,A.03.01",
        "GPIB0::5::INSTR"
    );

    private static FakeScpiTransport CreateTransport()
    {
        var io = new FakeScpiTransport();
        io.Responses["VOLT? MAX;CURR? MAX"] = "+1.535000E+01;+3.071000E+00";
        io.Responses["VOLT2? MAX;CURR2? MAX"] = "+1.228000E+01;+1.535000E+00";
        io.Responses["MEAS:VOLT?;:MEAS:CURR?"] = "+3.300120E+00;+1.234000E-01";
        io.Responses["MEAS:VOLT2?;:MEAS:CURR2?"] = "+1.800000E+00;+9.910000E+37";
        io.Responses["VOLT:PROT? MAX"] = "+2.200000E+01";
        io.Responses["*OPC?"] = "1";
        return io;
    }

    [Fact]
    public void Initialisation_never_changes_outputs_or_setpoints()
    {
        var io = CreateTransport();

        using var psu = new Keysight663xx(io, Identity);

        Assert.DoesNotContain(io.Sent, c =>
            c.StartsWith("OUTP ", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("VOLT ", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("CURR ", StringComparison.OrdinalIgnoreCase)
            || c.Contains("*RST", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(2, psu.Channels.Count);
        Assert.Equal(15.35, psu.Channels[0].MaxVoltage, 3);
        Assert.Equal(1.535, psu.Channels[1].MaxCurrent, 3);
        Assert.Equal(22, psu.Channels[0].MaxOvp);
        Assert.False(psu.Channels[1].HasOvp);
    }

    [Fact]
    public void Measurement_integrates_one_mains_cycle()
    {
        var io = CreateTransport();

        using var _ = new Keysight663xx(io, Identity, powerLineHz: 50);

        // 20 ms / 15.6 us = 1282 samples
        Assert.Contains(io.Sent, c =>
            c.StartsWith("SENS:SWE:POIN 1282;", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void ReadState_decodes_status_setpoints_and_measurements()
    {
        var io = CreateTransport();
        // CV on both outputs, output on, OCP (fuse) enabled.
        io.Responses[StatusQuery] =
            "+256;+0;1;1;+5.500000E+00;1;+3.300000E+00;+5.000000E-01;+1.800000E+00;+1.000000E-01";
        using var psu = new Keysight663xx(io, Identity);

        var states = psu.ReadState();

        var out1 = states[0];
        Assert.Equal(RegulationState.ConstantVoltage, out1.Regulation);
        Assert.Equal(CurrentLimitMode.Fuse, out1.LimitMode);
        Assert.True(out1.OutputEnabled);
        Assert.Equal(3.3, out1.VoltageSetpoint, 6);
        Assert.Equal(0.1234, out1.MeasuredCurrent, 6);
        Assert.Null(out1.Fault);
        Assert.True(out1.OvpEnabled);
        Assert.Equal(5.5, out1.OvpLevel, 6);
        Assert.True(double.IsNaN(states[1].OvpLevel)); // output 2 has no OVP
        Assert.Equal(RegulationState.ConstantVoltage, states[1].Regulation);
        Assert.True(double.IsPositiveInfinity(states[1].MeasuredCurrent)); // 9.91E+37 = overrange
    }

    [Theory]
    [InlineData(1024, 0, true, 1, RegulationState.ConstantCurrent)]
    [InlineData(256 | 4096, 0, true, 2, RegulationState.ConstantCurrent)]
    [InlineData(256, 2, true, 1, RegulationState.Tripped)]
    [InlineData(256, 0, false, 1, RegulationState.Off)]
    public void ReadState_maps_regulation(
        int oper,
        int ques,
        bool outputOn,
        int channel,
        RegulationState expected
    )
    {
        var io = CreateTransport();
        io.Responses[StatusQuery] = $"{oper};{ques};{(outputOn ? 1 : 0)};0;22;0;3.3;0.5;1.8;0.1";
        using var psu = new Keysight663xx(io, Identity);

        var state = psu.ReadState()[channel - 1];

        Assert.Equal(expected, state.Regulation);
        if (expected == RegulationState.Tripped)
            Assert.Equal("OCP", state.Fault);
    }

    [Fact]
    public void Setters_address_the_right_output()
    {
        var io = CreateTransport();
        using var psu = new Keysight663xx(io, Identity);
        io.Sent.Clear();

        psu.SetVoltage(1, 3.3);
        psu.SetVoltage(2, 5);
        psu.SetCurrent(2, 0.25);
        psu.SetLimitMode(1, CurrentLimitMode.Fuse);
        psu.SetOutput(2, true);
        psu.ClearProtection(1);

        var commands = io.Sent.Where(c => c != "SYST:ERR?").ToList();
        Assert.Equal(
            ["VOLT 3.3", "VOLT2 5", "CURR2 0.25", "CURR:PROT:STAT ON", "OUTP ON", "OUTP:PROT:CLE"],
            commands
        );
    }

    [Fact]
    public void Ovp_is_programmed_then_confirmed_by_readback()
    {
        var io = CreateTransport();
        io.Responses["VOLT:PROT?;:VOLT:PROT:STAT?"] = "+5.500000E+00;1";
        using var psu = new Keysight663xx(io, Identity);
        io.Sent.Clear();

        psu.SetOverVoltageProtection(1, 5.5);

        Assert.Equal(
            ["VOLT:PROT 5.5", "VOLT:PROT:STAT ON", "*OPC?", "VOLT:PROT?;:VOLT:PROT:STAT?"],
            io.Sent.Where(c => c != "SYST:ERR?").ToList()
        );
        Assert.Throws<NotSupportedException>(() => psu.SetOverVoltageProtection(2, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => psu.SetOverVoltageProtection(1, 30));
    }

    [Fact]
    public void Ovp_that_does_not_read_back_blocks_the_caller()
    {
        var io = CreateTransport();
        io.Responses["VOLT:PROT?;:VOLT:PROT:STAT?"] = "+4.000000E+00;1"; // stuck at old level
        using var psu = new Keysight663xx(io, Identity);

        var ex = Assert.Throws<InstrumentException>(() => psu.SetOverVoltageProtection(1, 12.5));
        Assert.Contains("voltage not changed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Out_of_range_setpoint_is_rejected_before_reaching_the_instrument()
    {
        var io = CreateTransport();
        using var psu = new Keysight663xx(io, Identity);
        io.Sent.Clear();

        Assert.Throws<ArgumentOutOfRangeException>(() => psu.SetVoltage(2, 13));
        Assert.Throws<ArgumentOutOfRangeException>(() => psu.SetCurrent(1, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => psu.SetVoltage(3, 1));
        Assert.Empty(io.Sent);
    }

    [Fact]
    public void Instrument_error_surfaces_as_exception()
    {
        var io = CreateTransport();
        using var psu = new Keysight663xx(io, Identity);
        io.ErrorQueue.Enqueue("-222,\"Data out of range\"");

        var ex = Assert.Throws<InstrumentException>(() => psu.SetVoltage(1, 1));
        Assert.Contains("Data out of range", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("66309D", true)]
    [InlineData("66311B", true)]
    [InlineData("E3631A", false)]
    public void Factory_claims_supported_models(string model, bool expected)
    {
        var identity = Identity with { Model = model };
        Assert.Equal(expected, new Keysight663xxFactory().CanHandle(identity));
    }
}
