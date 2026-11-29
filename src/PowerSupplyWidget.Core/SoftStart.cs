namespace PowerSupplyWidget.Core;

/// <summary>How voltage increases are spread out in time. <see cref="StepVolts"/> ≤ 0 disables ramping.</summary>
public sealed record RampSettings(double StepVolts, TimeSpan Dwell)
{
    /// <summary>Measured on a 66309D driving a capacitive 12 V load: no overshoot, no OVP trips.</summary>
    public static RampSettings Default { get; } = new(0.25, TimeSpan.FromMilliseconds(5));

    public static RampSettings Off { get; } = new(0, TimeSpan.Zero);

    public bool Enabled => StepVolts > 0;
}

/// <summary>
/// Raises output voltage gradually instead of in one jump.
/// </summary>
/// <remarks>
/// A large step into a capacitive load makes the supply deliver a big inrush current, hit its
/// current limit and overshoot when it returns to constant voltage. On a 66309D with a 12 V load,
/// a 1 → 12 V step peaked near 13 V and tripped OVP set at 13 V. Ramped in 0.25 V / 5 ms steps,
/// the peak was 12.01 V. All methods run on the controller thread, so they may block.
/// </remarks>
public static class SoftStart
{
    /// <summary>
    /// Sets a channel's voltage, ramping when the output is on and the voltage goes up.
    /// Decreases, and changes while the output is off, are applied in one step.
    /// </summary>
    public static void SetVoltage(
        IPowerSupply supply,
        int channel,
        double from,
        double to,
        bool outputOn,
        RampSettings ramp
    )
    {
        if (outputOn && ramp.Enabled && double.IsFinite(from) && to - from > ramp.StepVolts)
            Ramp(supply, [(channel, Math.Max(from, 0), to)], ramp);
        else
            supply.SetVoltage(channel, to);
    }

    /// <summary>
    /// Switches an output on without a voltage jump: every energized channel is set to 0 V,
    /// the output is switched on, and all of them ramp together to their setpoints.
    /// </summary>
    /// <param name="channels">Every channel the switch energizes, with its target voltage.</param>
    public static void TurnOn(
        IPowerSupply supply,
        int outputChannel,
        IReadOnlyList<(int Channel, double Target)> channels,
        RampSettings ramp
    )
    {
        if (!ramp.Enabled)
        {
            supply.SetOutput(outputChannel, true);
            return;
        }
        foreach (var (channel, _) in channels)
            supply.SetVoltage(channel, 0);
        supply.SetOutput(outputChannel, true);
        Ramp(supply, channels.Select(c => (c.Channel, 0.0, c.Target)).ToList(), ramp);
    }

    private static void Ramp(
        IPowerSupply supply,
        IReadOnlyList<(int Channel, double From, double To)> channels,
        RampSettings ramp
    )
    {
        var steps = (int)
            Math.Ceiling(channels.Max(c => Math.Max(c.To - c.From, 0)) / ramp.StepVolts);
        for (var i = 1; i <= steps; i++)
        {
            foreach (var (channel, from, to) in channels)
            {
                if (to <= from)
                    continue;
                // Each channel moves by at most one step; channels with less to go finish early.
                var v = Math.Min(from + i * ramp.StepVolts, to);
                if (i == 1 || v > from + (i - 1) * ramp.StepVolts)
                    supply.SetVoltage(channel, Math.Round(v, 4));
            }
            if (i < steps)
                Thread.Sleep(ramp.Dwell);
        }
        // Land exactly on the targets (also covers channels that were not ramped).
        foreach (var (channel, _, to) in channels)
            supply.SetVoltage(channel, to);
    }
}
