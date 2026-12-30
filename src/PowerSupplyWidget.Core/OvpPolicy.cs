namespace PowerSupplyWidget.Core;

/// <summary>Outcome of checking an action against the supply's OVP settings.</summary>
/// <param name="Raises">OVP levels to raise (after confirmation) before the action.</param>
/// <param name="Problem">The action cannot be done at all (e.g. beyond the OVP range).</param>
public sealed record OvpReview(IReadOnlyList<OvpReview.Raise> Raises, string? Problem)
{
    public bool NeedsConfirmation => Problem is null && Raises.Count > 0;

    /// <summary>An OVP level that must be raised first.</summary>
    /// <param name="Voltage">The voltage that would reach the current OVP level.</param>
    /// <param name="CurrentOvp">OVP level in force now.</param>
    /// <param name="RaiseTo">Proposed new OVP level.</param>
    public sealed record Raise(int Channel, double Voltage, double CurrentOvp, double RaiseTo);

    public static OvpReview None { get; } = new([], null);
}

/// <summary>
/// Uses the supply's own over-voltage protection as the safety reference: an action that would
/// leave a channel with less than <see cref="Margin"/> of headroom below its OVP level (and so
/// risk tripping it) needs explicit confirmation, and OVP is then raised to the voltage +
/// <see cref="Margin"/> before the action runs.
/// </summary>
/// <remarks>Channels without OVP, or with OVP switched off, are never blocked.</remarks>
public sealed class OvpPolicy(double margin = 1.0)
{
    public double Margin { get; } = margin;

    /// <summary>Checks changing a channel's setpoint to <paramref name="requested"/> volts.</summary>
    public OvpReview ReviewSetpoint(ChannelInfo channel, ChannelState? state, double requested) =>
        Review([(channel, state, requested)]);

    /// <summary>
    /// Checks switching outputs on: pass every channel the switch energizes (all of them on
    /// supplies with coupled outputs), each at its current setpoint.
    /// </summary>
    public OvpReview ReviewOutputOn(
        IEnumerable<(ChannelInfo Channel, ChannelState? State)> channels
    ) => Review(channels.Select(c => (c.Channel, c.State, c.State?.VoltageSetpoint ?? double.NaN)));

    /// <summary>
    /// Checks setting the OVP level itself on behalf of someone other than the user: any increase
    /// needs confirmation, also from an unknown level. Lowering it does not.
    /// </summary>
    public static OvpReview ReviewOvpChange(
        ChannelInfo channel,
        ChannelState? state,
        double requested
    )
    {
        var current = state?.OvpLevel ?? double.NaN;
        return requested <= current
            ? OvpReview.None
            : new OvpReview(
                [
                    new OvpReview.Raise(
                        channel.Index,
                        state?.VoltageSetpoint ?? double.NaN,
                        current,
                        requested
                    ),
                ],
                null
            );
    }

    private OvpReview Review(
        IEnumerable<(ChannelInfo Channel, ChannelState? State, double Volts)> items
    )
    {
        var raises = new List<OvpReview.Raise>();
        foreach (var (channel, state, volts) in items)
        {
            if (!channel.HasOvp || state is not { OvpEnabled: true } || double.IsNaN(volts))
                continue;
            var ovp = state.OvpLevel;
            // Being just below the trip level is not enough: overshoot on a voltage step and
            // OVP tolerance trip it anyway. Require at least the margin as headroom.
            if (double.IsNaN(ovp) || ovp - volts >= Margin - 1e-9)
                continue;

            var target = Math.Round(Math.Min(volts + Margin, channel.MaxOvp), 2);
            if (target <= volts)
                return new OvpReview([], $"OVP can't be set above {channel.MaxOvp:0.##} V");
            raises.Add(new OvpReview.Raise(channel.Index, volts, ovp, target));
        }
        return raises.Count == 0 ? OvpReview.None : new OvpReview(raises, null);
    }
}
