namespace PowerSupplyWidget.Core;

/// <summary>Identity of a connected instrument, parsed from *IDN? or supplied by a driver.</summary>
public sealed record InstrumentIdentity(
    string Manufacturer,
    string Model,
    string SerialNumber,
    string Firmware,
    string Address
)
{
    /// <summary>Stable key used to remember per-instrument UI settings (e.g. widget positions).</summary>
    public string Key => $"{Model}:{SerialNumber}";

    /// <summary>Parses a standard IEEE 488.2 *IDN? response: "maker,model,serial,firmware".</summary>
    public static InstrumentIdentity Parse(string idn, string address)
    {
        var parts = idn.Trim().Split(',', StringSplitOptions.TrimEntries);
        string Part(int i) => i < parts.Length ? parts[i] : string.Empty;
        return new InstrumentIdentity(Part(0), Part(1), Part(2), Part(3), address);
    }
}

/// <summary>Static description of one output channel.</summary>
/// <param name="MaxOvp">
/// Highest programmable over-voltage protection level; NaN if the channel has no OVP,
/// +∞ if it has OVP but the limit is unknown.
/// </param>
public sealed record ChannelInfo(
    int Index,
    string Name,
    double MaxVoltage,
    double MaxCurrent,
    double MaxOvp = double.NaN
)
{
    public bool HasOvp => !double.IsNaN(MaxOvp);
}

/// <summary>How the supply reacts when the load demands more than the current setting.</summary>
public enum CurrentLimitMode
{
    /// <summary>Classic constant-current: the supply regulates current and stays on.</summary>
    ConstantCurrent,

    /// <summary>Over-current protection: the output trips off, like a fuse.</summary>
    Fuse,
}

/// <summary>What the channel is doing right now.</summary>
public enum RegulationState
{
    Off,
    ConstantVoltage,
    ConstantCurrent,
    Unregulated,
    Tripped,
}

/// <summary>Snapshot of one channel, produced by a poll.</summary>
public sealed record ChannelState(
    int Channel,
    double VoltageSetpoint,
    double CurrentSetpoint,
    double MeasuredVoltage,
    double MeasuredCurrent,
    bool OutputEnabled,
    CurrentLimitMode LimitMode,
    RegulationState Regulation,
    string? Fault,
    bool OvpEnabled = false,
    double OvpLevel = double.NaN
)
{
    public bool IsTripped => Regulation == RegulationState.Tripped;
}
