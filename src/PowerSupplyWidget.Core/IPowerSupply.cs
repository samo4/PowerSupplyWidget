namespace PowerSupplyWidget.Core;

/// <summary>
/// A power supply driver. Implementations do blocking I/O and are NOT thread-safe:
/// they are owned by a single <see cref="PowerSupplyController"/>, which serializes access.
/// </summary>
/// <remarks>
/// The surface intentionally covers only what the widget needs. Richer drivers (e.g. the
/// 66309D with its DVM and data logger) can grow extra interfaces later without touching this one.
/// </remarks>
public interface IPowerSupply : IDisposable
{
    InstrumentIdentity Identity { get; }

    IReadOnlyList<ChannelInfo> Channels { get; }

    /// <summary>True when one output switch controls all channels (e.g. HP/Agilent 66309).</summary>
    bool OutputsCoupled { get; }

    /// <summary>True when the CC/fuse choice applies to all channels at once.</summary>
    bool LimitModeCoupled { get; }

    /// <summary>Reads setpoints, measurements and status of every channel.</summary>
    IReadOnlyList<ChannelState> ReadState();

    void SetVoltage(int channel, double volts);

    void SetCurrent(int channel, double amps);

    void SetOutput(int channel, bool enabled);

    void SetLimitMode(int channel, CurrentLimitMode mode);

    /// <summary>Sets and enables over-voltage protection. Only for channels with <see cref="ChannelInfo.HasOvp"/>.</summary>
    void SetOverVoltageProtection(int channel, double volts);

    /// <summary>Re-arms the output after a protection trip.</summary>
    void ClearProtection(int channel);

    /// <summary>Returns the front panel to local control without changing the outputs.</summary>
    void ReturnToLocal();
}

public static class PowerSupplyExtensions
{
    /// <summary>
    /// Recovers from a protection trip into a safe state: output OFF, protection cleared.
    /// The output is not switched back on; that is a separate, deliberate action.
    /// </summary>
    /// <remarks>
    /// Clearing protection on its own restores the pre-trip output state, i.e. re-applies the
    /// voltage in one jump, which can trip again at once. Switching off first prevents that.
    /// </remarks>
    public static void ResetProtection(this IPowerSupply supply, int channel)
    {
        supply.SetOutput(channel, false);
        supply.ClearProtection(channel);
    }

    /// <summary>
    /// Switches every channel that is in constant-current mode to fuse mode, except where that
    /// would trip a live output: a channel that is on and currently limiting current is left alone.
    /// </summary>
    /// <returns>Channels that were left in constant-current mode for that reason.</returns>
    public static IReadOnlyList<int> EnsureFuseMode(this IPowerSupply supply)
    {
        var states = supply.ReadState();
        var skipped = new List<int>();
        var toSwitch = states.Where(s => s.LimitMode == CurrentLimitMode.ConstantCurrent).ToList();
        if (toSwitch.Count == 0)
            return skipped;

        // On supplies with one shared CC/fuse setting, any limiting channel blocks the switch.
        var limiting = toSwitch
            .Where(s => s.OutputEnabled && s.Regulation == RegulationState.ConstantCurrent)
            .Select(s => s.Channel)
            .ToList();
        if (supply.LimitModeCoupled)
        {
            if (limiting.Count > 0)
                return limiting;
            supply.SetLimitMode(toSwitch[0].Channel, CurrentLimitMode.Fuse);
            return skipped;
        }

        foreach (var state in toSwitch)
        {
            if (limiting.Contains(state.Channel))
                skipped.Add(state.Channel);
            else
                supply.SetLimitMode(state.Channel, CurrentLimitMode.Fuse);
        }
        return skipped;
    }
}

/// <summary>Creates a driver for an instrument that answered *IDN?.</summary>
public interface IPowerSupplyDriverFactory
{
    bool CanHandle(InstrumentIdentity identity);

    IPowerSupply Create(IScpiTransport transport, InstrumentIdentity identity);
}

/// <summary>Raised when an instrument reports an error or answers with something unexpected.</summary>
public sealed class InstrumentException : Exception
{
    public InstrumentException() { }

    public InstrumentException(string message)
        : base(message) { }

    public InstrumentException(string message, Exception innerException)
        : base(message, innerException) { }
}
