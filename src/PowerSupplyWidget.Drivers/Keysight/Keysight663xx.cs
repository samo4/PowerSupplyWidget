using System.Diagnostics;
using System.Globalization;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Drivers.Keysight;

/// <summary>
/// HP / Agilent / Keysight 663xxB/D mobile-communications DC sources
/// (66309B/D and 66319B/D: two outputs; 66311B/D and 66321B/D: one output).
/// </summary>
/// <remarks>
/// On these units a single OUTPut switch and a single CURRent:PROTection (OCP) setting cover
/// both outputs, so the driver reports <see cref="OutputsCoupled"/> and
/// <see cref="LimitModeCoupled"/>. Initialisation never touches output state or setpoints.
/// </remarks>
public sealed class Keysight663xx : IPowerSupply
{
    private const double OverrangeReading = 9e37; // overflow is reported as 9.91E+37
    private const double SampleInterval = 15.6e-6; // fastest digitizer interval, seconds

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly TimeSpan OvpConfirmTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OvpSettleTime = TimeSpan.FromMilliseconds(100);

    private readonly IScpiTransport _io;
    private readonly bool _dual;
    private string? _lastFault;

    public Keysight663xx(
        IScpiTransport transport,
        InstrumentIdentity identity,
        double powerLineHz = 50
    )
    {
        _io = transport;
        Identity = identity;
        _dual = HasSecondOutput(identity.Model);

        _io.Clear();
        _io.Write("*CLS");
        DrainErrors();

        // Integrate output-1 readings over exactly one power-line cycle with a flat window:
        // this cancels mains ripple and keeps each reading ~20 ms. Output 2 sampling is fixed.
        var points = (int)Math.Round(1.0 / (powerLineHz * SampleInterval));
        _io.Write("ABOR");
        _io.Write(
            string.Create(Invariant, $"SENS:SWE:POIN {points};TINT {SampleInterval:E3};OFFS:POIN 0")
        );
        _io.Write(":SENS:WIND RECT");
        _io.Write("TRIG:ACQ:SOUR INT;COUNT:VOLT 1;:TRIG:ACQ:COUNT:CURR 1");
        ThrowOnError("configure measurement");

        var channels = new List<ChannelInfo> { ReadLimits(1, _dual ? "Out 1" : "Out") };
        if (_dual)
            channels.Add(ReadLimits(2, "Out 2"));
        Channels = channels;
    }

    public InstrumentIdentity Identity { get; }

    public IReadOnlyList<ChannelInfo> Channels { get; }

    public bool OutputsCoupled => true;

    public bool LimitModeCoupled => true;

    public static bool Supports(InstrumentIdentity identity) =>
        identity.Model.ToUpperInvariant()
            is "66309B"
                or "66309D"
                or "66319B"
                or "66319D"
                or "66311B"
                or "66311D"
                or "66321B"
                or "66321D";

    private static bool HasSecondOutput(string model) =>
        model.StartsWith("66309", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("66319", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<ChannelState> ReadState()
    {
        var status = Split(
            _io.Query(
                "STAT:OPER:COND?;:STAT:QUES:COND?;:OUTP?;:CURR:PROT:STAT?;"
                    + ":VOLT:PROT?;:VOLT:PROT:STAT?;:VOLT?;CURR?"
                    + (_dual ? ";:VOLT2?;CURR2?" : "")
            ),
            _dual ? 10 : 8
        );
        var oper = (OperationStatus)ParseInt(status[0]);
        var ques = (QuestionableStatus)ParseInt(status[1]);
        var outputOn = ParseInt(status[2]) != 0;
        var limitMode =
            ParseInt(status[3]) != 0 ? CurrentLimitMode.Fuse : CurrentLimitMode.ConstantCurrent;
        var ovpLevel = ParseDouble(status[4]);
        var ovpEnabled = ParseInt(status[5]) != 0;
        var fault = DescribeFault(ques);

        var m1 = Split(_io.Query("MEAS:VOLT?;:MEAS:CURR?"), 2);
        var result = new List<ChannelState>(2)
        {
            new(
                1,
                ParseDouble(status[6]),
                ParseDouble(status[7]),
                ParseReading(m1[0]),
                ParseReading(m1[1]),
                outputOn,
                limitMode,
                Regulation(1, outputOn, fault, oper, ques),
                fault,
                ovpEnabled,
                ovpLevel
            ),
        };

        if (_dual)
        {
            var m2 = Split(_io.Query("MEAS:VOLT2?;:MEAS:CURR2?"), 2);
            result.Add(
                new(
                    2,
                    ParseDouble(status[8]),
                    ParseDouble(status[9]),
                    ParseReading(m2[0]),
                    ParseReading(m2[1]),
                    outputOn,
                    limitMode,
                    Regulation(2, outputOn, fault, oper, ques),
                    fault
                )
            );
        }

        LogFaultChange(fault, result);
        return result;
    }

    /// <summary>Writes protection trips (and their clearing) to the trace log with the full state.</summary>
    private void LogFaultChange(string? fault, List<ChannelState> states)
    {
        if (fault == _lastFault)
            return;
        _lastFault = fault;
        var detail = string.Join(
            " | ",
            states.Select(s =>
                string.Create(
                    Invariant,
                    $"out{s.Channel}: set {s.VoltageSetpoint:0.###} V / {s.CurrentSetpoint:0.###} A, "
                        + $"meas {s.MeasuredVoltage:0.###} V, OVP {(s.OvpEnabled ? s.OvpLevel.ToString("0.##", Invariant) : "off")}"
                )
            )
        );
        Trace.TraceWarning(
            fault is null
                ? $"{Identity.Model}: protection clear ({detail})"
                : $"{Identity.Model}: TRIPPED {fault} ({detail})"
        );
    }

    public void SetVoltage(int channel, double volts)
    {
        var info = Channel(channel);
        ArgumentOutOfRangeException.ThrowIfNegative(volts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volts, info.MaxVoltage);
        Send(string.Create(Invariant, $"VOLT{Suffix(channel)} {volts:G6}"));
    }

    public void SetCurrent(int channel, double amps)
    {
        var info = Channel(channel);
        ArgumentOutOfRangeException.ThrowIfNegative(amps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amps, info.MaxCurrent);
        Send(string.Create(Invariant, $"CURR{Suffix(channel)} {amps:G6}"));
    }

    public void SetOutput(int channel, bool enabled)
    {
        _ = Channel(channel);
        Send(enabled ? "OUTP ON" : "OUTP OFF");
    }

    public void SetLimitMode(int channel, CurrentLimitMode mode)
    {
        _ = Channel(channel);
        Send(mode == CurrentLimitMode.Fuse ? "CURR:PROT:STAT ON" : "CURR:PROT:STAT OFF");
    }

    public void SetOverVoltageProtection(int channel, double volts)
    {
        var info = Channel(channel);
        if (!info.HasOvp)
            throw new NotSupportedException($"{info.Name} has no over-voltage protection");
        ArgumentOutOfRangeException.ThrowIfNegative(volts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volts, info.MaxOvp);
        Send(string.Create(Invariant, $"VOLT:PROT {volts:G6}"));
        Send("VOLT:PROT:STAT ON");
        ConfirmOvp(volts);
    }

    /// <summary>
    /// Returns only once the instrument reports the new OVP level as in force. Callers raise OVP
    /// and then the voltage; without this wait the voltage could change while the protection
    /// circuit still holds the old (lower) level, and trip.
    /// </summary>
    private void ConfirmOvp(double volts)
    {
        _ = _io.Query("*OPC?"); // all previous commands fully processed
        var tolerance = 0.05 + volts * 0.005;
        var deadline =
            Stopwatch.GetTimestamp() + (long)(OvpConfirmTimeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var parts = Split(_io.Query("VOLT:PROT?;:VOLT:PROT:STAT?"), 2);
            var level = ParseDouble(parts[0]);
            var enabled = ParseInt(parts[1]) != 0;
            if (enabled && Math.Abs(level - volts) <= tolerance)
            {
                Trace.TraceInformation($"{Identity.Model}: OVP confirmed at {level:0.###} V");
                break;
            }
            if (Stopwatch.GetTimestamp() > deadline)
            {
                throw new InstrumentException(
                    $"OVP reads back {level:0.###} V ({(enabled ? "on" : "off")}), "
                        + $"expected {volts:0.###} V — voltage not changed"
                );
            }
            Thread.Sleep(20);
        }
        // Let the analog OVP comparator settle on its new reference before anything else moves.
        Thread.Sleep(OvpSettleTime);
    }

    public void ClearProtection(int channel)
    {
        _ = Channel(channel);
        Send("OUTP:PROT:CLE");
    }

    public void ReturnToLocal() => _io.GoToLocal();

    public void Dispose() => _io.Dispose();

    private ChannelInfo ReadLimits(int channel, string name)
    {
        var s = Suffix(channel);
        var parts = Split(_io.Query($"VOLT{s}? MAX;CURR{s}? MAX"), 2);
        // Only output 1 has programmable over-voltage protection on this family.
        var maxOvp = channel == 1 ? ReadMaxOvp() : double.NaN;
        return new ChannelInfo(channel, name, ParseDouble(parts[0]), ParseDouble(parts[1]), maxOvp);
    }

    private double ReadMaxOvp()
    {
        try
        {
            return ParseDouble(_io.Query("VOLT:PROT? MAX"));
        }
        catch (Exception ex) when (ex is InstrumentException or IOException)
        {
            // Older firmware may not answer the MAX form; OVP still exists, limit unknown.
            _io.Clear();
            DrainErrors();
            return double.PositiveInfinity;
        }
    }

    private ChannelInfo Channel(int channel) =>
        Channels.FirstOrDefault(c => c.Index == channel)
        ?? throw new ArgumentOutOfRangeException(nameof(channel), channel, "No such output");

    private static string Suffix(int channel) => channel == 1 ? string.Empty : "2";

    private void Send(string command)
    {
        // Every state-changing command goes to the log (polling queries don't), so a trip can be
        // traced back to exactly what was sent before it.
        Trace.TraceInformation($"{Identity.Model} <- {command}");
        _io.Write(command);
        ThrowOnError(command);
    }

    private void ThrowOnError(string context)
    {
        var error = _io.Query("SYST:ERR?");
        if (!IsNoError(error))
        {
            DrainErrors();
            throw new InstrumentException($"{Identity.Model} rejected '{context}': {error}");
        }
    }

    private void DrainErrors()
    {
        for (var i = 0; i < 32 && !IsNoError(_io.Query("SYST:ERR?")); i++) { }
    }

    private static bool IsNoError(string response) =>
        response.StartsWith("+0,", StringComparison.Ordinal)
        || response.StartsWith("0,", StringComparison.Ordinal);

    private static RegulationState Regulation(
        int channel,
        bool outputOn,
        string? fault,
        OperationStatus oper,
        QuestionableStatus ques
    )
    {
        if (fault is not null)
            return RegulationState.Tripped;
        if (!outputOn)
            return RegulationState.Off;
        if (channel == 1)
        {
            if ((oper & (OperationStatus.CcPositive | OperationStatus.CcNegative)) != 0)
                return RegulationState.ConstantCurrent;
            if (ques.HasFlag(QuestionableStatus.Unregulated))
                return RegulationState.Unregulated;
            return RegulationState.ConstantVoltage;
        }
        if (oper.HasFlag(OperationStatus.Cc2))
            return RegulationState.ConstantCurrent;
        if (ques.HasFlag(QuestionableStatus.Unregulated2))
            return RegulationState.Unregulated;
        return RegulationState.ConstantVoltage;
    }

    private static string? DescribeFault(QuestionableStatus ques)
    {
        var parts = new List<string>();
        if (ques.HasFlag(QuestionableStatus.OverCurrent))
            parts.Add("OCP");
        if (ques.HasFlag(QuestionableStatus.OverCurrent2))
            parts.Add("OCP2");
        if (ques.HasFlag(QuestionableStatus.OverVoltage))
            parts.Add("OVP");
        if (ques.HasFlag(QuestionableStatus.OverTemperature))
            parts.Add("Over-temp");
        if (ques.HasFlag(QuestionableStatus.RemoteInhibit))
            parts.Add("Inhibit");
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private string[] Split(string response, int expected)
    {
        var parts = response.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length != expected)
            throw new InstrumentException(
                $"{Identity.Model}: expected {expected} values, got '{response}'"
            );
        return parts;
    }

    private static int ParseInt(string s) => (int)ParseDouble(s);

    private static double ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, Invariant, out var v)
            ? v
            : throw new InstrumentException($"Not a number: '{s}'");

    private static double ParseReading(string s)
    {
        var v = ParseDouble(s);
        return v > OverrangeReading ? double.PositiveInfinity : v;
    }

    [Flags]
    private enum OperationStatus
    {
        Cv = 256,
        Cv2 = 512,
        CcPositive = 1024,
        CcNegative = 2048,
        Cc2 = 4096,
    }

    [Flags]
    private enum QuestionableStatus
    {
        OverVoltage = 1,
        OverCurrent = 2,
        OverTemperature = 16,
        Unregulated2 = 256,
        RemoteInhibit = 512,
        Unregulated = 1024,
        OverCurrent2 = 4096,
    }
}

public sealed class Keysight663xxFactory(double powerLineHz = 50) : IPowerSupplyDriverFactory
{
    public bool CanHandle(InstrumentIdentity identity) => Keysight663xx.Supports(identity);

    public IPowerSupply Create(IScpiTransport transport, InstrumentIdentity identity) =>
        new Keysight663xx(transport, identity, powerLineHz);
}
