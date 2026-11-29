using System.Diagnostics;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Drivers.Simulation;

/// <summary>
/// A 66309-like dual-output supply driving resistive loads, with periodic current bursts on
/// output 1 so the chart has something to show. Used for UI work without hardware (--simulate).
/// </summary>
public sealed class SimulatedPowerSupply : IPowerSupply
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _noise = new(42);
    private readonly Channel[] _channels;
    private bool _outputOn;
    private bool _fuse;
    private string? _fault;
    private double _ovpLevel = 4.0; // output 1 only, like the real 66309
    private bool _ovpEnabled = true;

    public SimulatedPowerSupply(string serial = "SIM0001")
    {
        Identity = new InstrumentIdentity("Simulated", "66309D", serial, "SIM", $"SIM::{serial}");
        Channels = [new(1, "Out 1", 15, 3, MaxOvp: 22), new(2, "Out 2", 12, 1.5)];
        _channels =
        [
            new()
            {
                Voltage = 3.3,
                Current = 0.5,
                LoadOhms = 22,
            },
            new()
            {
                Voltage = 1.8,
                Current = 0.1,
                LoadOhms = 100,
            },
        ];
    }

    public InstrumentIdentity Identity { get; }

    public IReadOnlyList<ChannelInfo> Channels { get; }

    public bool OutputsCoupled => true;

    public bool LimitModeCoupled => true;

    public IReadOnlyList<ChannelState> ReadState()
    {
        Thread.Sleep(30); // pretend the bus takes time
        var t = _clock.Elapsed.TotalSeconds;
        var result = new List<ChannelState>(_channels.Length);
        for (var i = 0; i < _channels.Length; i++)
        {
            var ch = _channels[i];
            // Output 1: 300 ms burst every 2 s, like a radio transmitting.
            var load = i == 0 && t % 2.0 < 0.3 ? ch.LoadOhms / 4 : ch.LoadOhms;
            double v = 0,
                a = 0;
            var regulation = RegulationState.Off;

            if (_fault is not null)
            {
                regulation = RegulationState.Tripped;
            }
            else if (_outputOn && i == 0 && _ovpEnabled && ch.Voltage >= _ovpLevel)
            {
                _fault = "OVP";
                _outputOn = false;
                regulation = RegulationState.Tripped;
            }
            else if (_outputOn)
            {
                v = ch.Voltage;
                a = v / load;
                regulation = RegulationState.ConstantVoltage;
                if (a > ch.Current)
                {
                    if (_fuse)
                    {
                        _fault = i == 0 ? "OCP" : "OCP2";
                        _outputOn = false;
                        regulation = RegulationState.Tripped;
                        v = a = 0;
                    }
                    else
                    {
                        a = ch.Current;
                        v = a * load;
                        regulation = RegulationState.ConstantCurrent;
                    }
                }
            }

            result.Add(
                new ChannelState(
                    i + 1,
                    ch.Voltage,
                    ch.Current,
                    v + Noise(0.0005),
                    a + Noise(0.00005),
                    _outputOn,
                    _fuse ? CurrentLimitMode.Fuse : CurrentLimitMode.ConstantCurrent,
                    regulation,
                    _fault,
                    i == 0 && _ovpEnabled,
                    i == 0 ? _ovpLevel : double.NaN
                )
            );
        }

        // A trip on one output turns both off; reflect that consistently in this snapshot.
        return _fault is null
            ? result
            : result.ConvertAll(s =>
                s with
                {
                    Regulation = RegulationState.Tripped,
                    Fault = _fault,
                    OutputEnabled = false,
                }
            );
    }

    public void SetVoltage(int channel, double volts)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volts, Channels[channel - 1].MaxVoltage);
        ArgumentOutOfRangeException.ThrowIfNegative(volts);
        _channels[channel - 1].Voltage = volts;
    }

    public void SetCurrent(int channel, double amps)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amps, Channels[channel - 1].MaxCurrent);
        ArgumentOutOfRangeException.ThrowIfNegative(amps);
        _channels[channel - 1].Current = amps;
    }

    public void SetOutput(int channel, bool enabled) => _outputOn = enabled;

    public void SetLimitMode(int channel, CurrentLimitMode mode) =>
        _fuse = mode == CurrentLimitMode.Fuse;

    public void SetOverVoltageProtection(int channel, double volts)
    {
        if (!Channels[channel - 1].HasOvp)
            throw new NotSupportedException("This output has no over-voltage protection");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volts, Channels[channel - 1].MaxOvp);
        _ovpLevel = volts;
        _ovpEnabled = true;
    }

    public void ClearProtection(int channel) => _fault = null;

    public void ReturnToLocal() { }

    public void Dispose() { }

    private double Noise(double amplitude) => (_noise.NextDouble() - 0.5) * 2 * amplitude;

    private sealed class Channel
    {
        public double Voltage { get; set; }
        public double Current { get; set; }
        public double LoadOhms { get; init; }
    }
}
