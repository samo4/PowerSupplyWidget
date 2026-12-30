using System.Windows.Threading;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.App.ViewModels;

/// <summary>
/// One connected instrument: owns its controller and fans updates out to per-channel view models
/// on the UI thread.
/// </summary>
public sealed class SupplyViewModel : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<RampSettings>? _rampChanged;
    private int _pendingUpdate;

    public SupplyViewModel(
        PowerSupplyController controller,
        OvpPolicy policy,
        RampSettings ramp,
        int chartSamples,
        bool isSimulated,
        Action<RampSettings>? rampChanged = null
    )
    {
        Controller = controller;
        Policy = policy;
        Ramp = ramp;
        _rampChanged = rampChanged;
        RampOptions = RampOption.Presets(ramp.StepVolts, SelectRamp);
        IsSimulated = isSimulated;
        _dispatcher = Dispatcher.CurrentDispatcher;
        Channels = controller
            .Supply.Channels.Select(c => new ChannelViewModel(this, c, chartSamples))
            .ToList();
        controller.Updated += OnUpdated;
    }

    public PowerSupplyController Controller { get; }

    public OvpPolicy Policy { get; }

    /// <summary>
    /// How voltage increases are ramped to avoid overshoot into capacitive loads. Read when an
    /// action starts, so a change applies to the next action.
    /// </summary>
    public RampSettings Ramp { get; private set; }

    /// <summary>Choices for the "Soft start" menu (shared by all of this supply's widgets).</summary>
    public IReadOnlyList<RampOption> RampOptions { get; }

    /// <summary>
    /// Held by agent commands while they read the state, check it and act on it, so commands
    /// sent in parallel can't act on each other's outdated state.
    /// </summary>
    internal SemaphoreSlim AgentGate { get; } = new(1, 1);

    private void SelectRamp(RampOption option)
    {
        foreach (var o in RampOptions)
        {
            o.IsSelected = ReferenceEquals(o, option);
            o.RefreshSelection();
        }
        Ramp = Ramp with { StepVolts = option.StepVolts };
        _rampChanged?.Invoke(Ramp);
    }

    public bool IsSimulated { get; }

    public IPowerSupply Supply => Controller.Supply;

    public IReadOnlyList<ChannelViewModel> Channels { get; }

    public event EventHandler? StateChanged;

    public bool AnyOutputOn => Channels.Any(c => c.IsOutputOn);

    /// <summary>Channels that switching <paramref name="channel"/>'s output on would energize.</summary>
    public IEnumerable<ChannelViewModel> ChannelsEnergizedBy(ChannelViewModel channel) =>
        Supply.OutputsCoupled ? Channels : [channel];

    /// <summary>
    /// Voltage targets of the channels switching <paramref name="channel"/> on would energize,
    /// for a soft turn-on. Channels whose setpoint is not known yet are left out.
    /// </summary>
    public IReadOnlyList<(int Channel, double Target)> TurnOnTargets(ChannelViewModel channel) =>
        ChannelsEnergizedBy(channel)
            .Where(c => double.IsFinite(c.VoltageSetpoint))
            .Select(c => (c.Info.Index, c.VoltageSetpoint))
            .ToList();

    public void Start() => Controller.Start();

    /// <summary>Puts the supply in fuse mode unless that would trip an output that is limiting now.</summary>
    public async Task ApplyDefaultFuseModeAsync()
    {
        IReadOnlyList<int> skipped = [];
        try
        {
            await Controller.InvokeAsync(s => skipped = s.EnsureFuseMode());
        }
        catch (Exception ex)
        {
            foreach (var channel in Channels)
                channel.ReportError($"Fuse mode not set: {ex.Message}");
            return;
        }
        foreach (var channel in Channels.Where(c => skipped.Contains(c.Info.Index)))
            channel.ReportError("Left in current-limit mode: output is limiting now");
    }

    private void OnUpdated(object? sender, ControllerUpdate update)
    {
        // Coalesce: if the UI is behind, only the latest update matters.
        if (Interlocked.Exchange(ref _pendingUpdate, 1) == 1)
            return;
        _dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _pendingUpdate, 0);
            var latest = Controller.Last ?? update;
            foreach (var channel in Channels)
            {
                var state = latest.States?.FirstOrDefault(s => s.Channel == channel.Info.Index);
                channel.Apply(state, latest.Status, latest.Message);
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Dispose()
    {
        Controller.Updated -= OnUpdated;
        foreach (var channel in Channels)
            channel.CancelConfirmCommand.Execute(null); // answers an agent that is waiting
        Controller.Dispose();
    }
}
