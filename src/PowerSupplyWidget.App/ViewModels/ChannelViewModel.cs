using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.App.ViewModels;

public enum StatusKind
{
    Neutral,
    Good,
    Caution,
    Critical,
}

/// <summary>State and commands for one output channel's widget.</summary>
public sealed partial class ChannelViewModel : ObservableObject
{
    private readonly SupplyViewModel _supply;
    private readonly Queue<double> _history = new();
    private readonly Queue<double> _voltageHistory = new();
    private readonly int _historyCapacity;
    private Func<Task>? _pendingAction;
    private Action? _pendingDeclined;
    private ChannelState? _state;
    private readonly DispatcherTimer _errorTimeout = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DispatcherTimer _confirmArming = new() { Interval = TimeSpan.FromSeconds(1) };

    public ChannelViewModel(SupplyViewModel supply, ChannelInfo info, int historyCapacity)
    {
        _supply = supply;
        Info = info;
        _historyCapacity = Math.Max(historyCapacity, 2);
        var id = supply.Supply.Identity;
        Title = supply.Supply.Channels.Count > 1 ? $"{id.Model} · {info.Name}" : id.Model;
        if (supply.IsSimulated)
            Title += " (sim)";
        ToolTip =
            $"{id.Manufacturer} {id.Model}  S/N {id.SerialNumber}\n{id.Address}\n"
            + $"{info.Name}: 0–{info.MaxVoltage:0.#} V, 0–{info.MaxCurrent:0.###} A";
        OutputToolTip =
            supply.Supply.OutputsCoupled && supply.Supply.Channels.Count > 1
                ? "Switches all outputs of this supply together"
                : "Switch output";
        _errorTimeout.Tick += (_, _) =>
        {
            _errorTimeout.Stop();
            ErrorMessage = null;
        };
        _confirmArming.Tick += (_, _) =>
        {
            _confirmArming.Stop();
            IsConfirmArmed = true;
        };
    }

    public ChannelInfo Info { get; }

    /// <summary>The supply this channel belongs to (supply-wide settings such as soft start).</summary>
    public SupplyViewModel Supply => _supply;

    public string Title { get; }

    public string ToolTip { get; }

    public string OutputToolTip { get; }

    /// <summary>Stable key for remembering this widget's position.</summary>
    public string Key => $"{_supply.Supply.Identity.Key}:{Info.Index}";

    public int HistoryCapacity => _historyCapacity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoltageChartScale))]
    public partial double VoltageSetpoint { get; private set; } = double.NaN;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentChartScale))]
    public partial double CurrentSetpoint { get; private set; } = double.NaN;

    /// <summary>Chart: the voltage setpoint is the top edge, so steady state is a line on top.</summary>
    public double VoltageChartScale => VoltageSetpoint > 0 ? VoltageSetpoint : double.NaN;

    /// <summary>Chart: the current limit / fuse level sits at 90% of the height.</summary>
    public double CurrentChartScale => CurrentSetpoint > 0 ? CurrentSetpoint / 0.9 : double.NaN;

    /// <summary>Programmed OVP level (also while OVP is switched off); NaN if unknown.</summary>
    [ObservableProperty]
    public partial double OvpLevel { get; private set; } = double.NaN;

    [ObservableProperty]
    public partial bool IsEditingOvp { get; private set; }

    public bool HasOvp => Info.HasOvp;

    /// <summary>"OVP 5.50 V", "OVP off", or empty when the channel has no OVP.</summary>
    [ObservableProperty]
    public partial string OvpText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string MeasuredVoltage { get; private set; } = "—";

    [ObservableProperty]
    public partial string MeasuredCurrent { get; private set; } = "—";

    [ObservableProperty]
    public partial string PeakCurrent { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<double>? CurrentHistory { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<double>? VoltageHistory { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleOutputCommand))]
    public partial bool IsConnected { get; private set; }

    [ObservableProperty]
    public partial bool IsOutputOn { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LimitLabel))]
    public partial bool IsFuse { get; private set; }

    public string LimitLabel => IsFuse ? "Fuse" : "Limit";

    [ObservableProperty]
    public partial bool IsTripped { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "…";

    [ObservableProperty]
    public partial StatusKind StatusKind { get; private set; }

    [ObservableProperty]
    public partial string? TripMessage { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial bool IsConfirming { get; private set; }

    /// <summary>The open confirmation was asked for by an agent, not by a click here.</summary>
    public bool IsAgentConfirmation { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial bool IsConfirmArmed { get; private set; }

    [ObservableProperty]
    public partial string ConfirmTitle { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmButtonText { get; private set; } = string.Empty;

    internal void Apply(ChannelState? state, ConnectionStatus status, string? message)
    {
        IsConnected = status == ConnectionStatus.Connected && state is not null;

        if (state is not null)
        {
            _state = state;
            VoltageSetpoint = state.VoltageSetpoint;
            CurrentSetpoint = state.CurrentSetpoint;
            OvpLevel = state.OvpLevel;
            OvpText =
                !Info.HasOvp ? string.Empty
                : state.OvpEnabled ? $"OVP {state.OvpLevel:0.00} V"
                : "OVP off";
            IsOutputOn = state.OutputEnabled;
            IsFuse = state.LimitMode == CurrentLimitMode.Fuse;
            IsTripped = state.IsTripped;
            TripMessage = state.IsTripped ? $"Tripped: {state.Fault}" : null;
        }

        if (status == ConnectionStatus.Connected && state is not null)
        {
            var showReadings = state.OutputEnabled;
            MeasuredVoltage = showReadings
                ? EngineeringValue.FormatVoltage(state.MeasuredVoltage)
                : "0.000";
            MeasuredCurrent = showReadings
                ? EngineeringValue.FormatCurrent(state.MeasuredCurrent)
                : "0.00 mA";
            PushHistory(
                showReadings ? state.MeasuredCurrent : 0,
                showReadings ? state.MeasuredVoltage : 0
            );
            (StatusText, StatusKind) = state.Regulation switch
            {
                RegulationState.ConstantVoltage => ("CV", StatusKind.Good),
                RegulationState.ConstantCurrent => ("CC", StatusKind.Caution),
                RegulationState.Unregulated => ("UNREG", StatusKind.Caution),
                RegulationState.Tripped => ("TRIP", StatusKind.Critical),
                _ => ("OFF", StatusKind.Neutral),
            };
        }
        else if (status == ConnectionStatus.Paused)
        {
            (StatusText, StatusKind) = ("PAUSED", StatusKind.Neutral);
        }
        else
        {
            (StatusText, StatusKind) = ("NO COMM", StatusKind.Critical);
            if (message is not null)
                ShowError(message);
        }
    }

    private void PushHistory(double amps, double volts)
    {
        var snapshot = Push(_history, amps);
        CurrentHistory = snapshot;
        VoltageHistory = Push(_voltageHistory, volts);
        PeakCurrent = "peak " + EngineeringValue.FormatCurrent(snapshot.Max());
    }

    private double[] Push(Queue<double> history, double value)
    {
        history.Enqueue(double.IsFinite(value) ? value : 0);
        while (history.Count > _historyCapacity)
            history.Dequeue();
        return history.ToArray();
    }

    /// <summary>Latest polled state of this channel.</summary>
    internal ChannelState? State => _state;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task ToggleOutput()
    {
        var turnOn = !IsOutputOn;
        if (!turnOn)
            return Run(s => s.SetOutput(Info.Index, false));

        var review = _supply.Policy.ReviewOutputOn(
            _supply.ChannelsEnergizedBy(this).Select(c => (c.Info, c.State))
        );
        return Guarded(review, TurnOnSoftly(), "Turning the output on", "Raise OVP & turn on");
    }

    [RelayCommand]
    private Task ApplyVoltage(double volts)
    {
        if (VoltageProblem(volts) is { } problem)
        {
            ShowError(problem);
            return Task.CompletedTask;
        }

        var review = _supply.Policy.ReviewSetpoint(Info, _state, volts);
        return Guarded(
            review,
            SetVoltageSoftly(volts),
            DescribeSetVoltage(volts),
            "Raise OVP & set"
        );
    }

    private string DescribeSetVoltage(double volts) =>
        $"Setting {EngineeringValue.FormatVoltage(volts)} V"
        + (IsOutputOn ? " (output is ON)" : string.Empty);

    private string? VoltageProblem(double volts) =>
        volts >= 0 && volts <= Info.MaxVoltage ? null : $"Range is 0–{Info.MaxVoltage:0.###} V";

    private string? CurrentProblem(double amps) =>
        amps >= 0 && amps <= Info.MaxCurrent ? null : $"Range is 0–{Info.MaxCurrent:0.###} A";

    private string? OvpProblem(double volts)
    {
        if (!(volts > 0 && volts <= Info.MaxOvp))
            return $"OVP range is 0–{Info.MaxOvp:0.##} V";
        return double.IsFinite(VoltageSetpoint) && volts <= VoltageSetpoint
            ? $"OVP must be above the setpoint ({EngineeringValue.FormatVoltage(VoltageSetpoint)} V)"
            : null;
    }

    /// <summary>
    /// Runs <paramref name="action"/>, first asking to raise OVP wherever the action would reach it.
    /// OVP is raised (and confirmed by the driver) before the action is sent.
    /// </summary>
    private Task Guarded(
        OvpReview review,
        Action<IPowerSupply> action,
        string what,
        string confirmButton
    )
    {
        if (review.Problem is not null)
        {
            ShowError(review.Problem);
            return Task.CompletedTask;
        }
        if (!review.NeedsConfirmation)
            return Run(action);

        AskConfirmation(
            "Over-voltage protection",
            $"{what} would trip OVP.\n\n{DescribeRaises(review)}",
            confirmButton,
            () => Run(RaiseOvpThen(review, action))
        );
        return Task.CompletedTask;
    }

    private static Action<IPowerSupply> RaiseOvpThen(
        OvpReview review,
        Action<IPowerSupply> action
    ) =>
        s =>
        {
            foreach (var r in review.Raises)
                s.SetOverVoltageProtection(r.Channel, r.RaiseTo);
            action(s);
        };

    private string DescribeRaises(OvpReview review) =>
        string.Join(
            "\n",
            review.Raises.Select(r =>
                $"{ChannelName(r.Channel)}: OVP {r.CurrentOvp:0.00} V → {r.RaiseTo:0.00} V"
            )
        );

    private string ChannelName(int index) =>
        _supply.Supply.Channels.FirstOrDefault(c => c.Index == index)?.Name ?? $"Out {index}";

    [RelayCommand]
    private Task ApplyCurrent(double amps)
    {
        if (CurrentProblem(amps) is { } problem)
        {
            ShowError(problem);
            return Task.CompletedTask;
        }
        return Run(s => s.SetCurrent(Info.Index, amps));
    }

    [RelayCommand]
    private Task ToggleLimitMode()
    {
        var mode = IsFuse ? CurrentLimitMode.ConstantCurrent : CurrentLimitMode.Fuse;
        return Run(s => s.SetLimitMode(Info.Index, mode));
    }

    [RelayCommand(CanExecute = nameof(HasOvp))]
    private void EditOvp()
    {
        ClearError();
        IsEditingOvp = true;
    }

    [RelayCommand]
    private void CloseOvpEditor() => IsEditingOvp = false;

    /// <summary>Sets (and enables) OVP. Refuses levels that would trip at the current setpoint.</summary>
    [RelayCommand]
    private Task ApplyOvp(double volts)
    {
        if (OvpProblem(volts) is { } problem)
        {
            ShowError(problem);
            return Task.CompletedTask;
        }
        ClearError();
        return Run(s => s.SetOverVoltageProtection(Info.Index, volts));
    }

    /// <summary>Output off and protection cleared; switching on again is a separate click.</summary>
    [RelayCommand]
    private Task ClearProtection() => Run(s => s.ResetProtection(Info.Index));

    /// <summary>Switch on at 0 V and ramp up, so a capacitive load can't cause an overshoot.</summary>
    private Action<IPowerSupply> TurnOnSoftly()
    {
        var targets = _supply.TurnOnTargets(this);
        var ramp = _supply.Ramp;
        return s => SoftStart.TurnOn(s, Info.Index, targets, ramp);
    }

    /// <summary>Ramp increases while the output is on; everything else is a single step.</summary>
    private Action<IPowerSupply> SetVoltageSoftly(double volts)
    {
        var from = VoltageSetpoint;
        var outputOn = IsOutputOn;
        var ramp = _supply.Ramp;
        return s => SoftStart.SetVoltage(s, Info.Index, from, volts, outputOn, ramp);
    }

    [RelayCommand(CanExecute = nameof(IsConfirmArmed))]
    private async Task Confirm()
    {
        var action = _pendingAction;
        _pendingDeclined = null;
        CancelConfirm();
        if (action is not null)
            await action();
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        var declined = _pendingDeclined;
        _pendingAction = null;
        _pendingDeclined = null;
        _confirmArming.Stop();
        IsConfirming = false;
        declined?.Invoke();
    }

    /// <param name="agentDeclined">
    /// Set when an agent asks: called if the confirmation closes without being accepted.
    /// </param>
    private void AskConfirmation(
        string title,
        string message,
        string button,
        Func<Task> action,
        Action? agentDeclined = null
    )
    {
        CancelConfirm(); // one at a time; an agent waiting on the old one gets its answer
        _pendingAction = action;
        _pendingDeclined = agentDeclined;
        IsAgentConfirmation = agentDeclined is not null;
        // An agent's question can appear under the mouse just as the user clicks something else.
        IsConfirmArmed = !IsAgentConfirmation;
        if (IsAgentConfirmation)
            _confirmArming.Start();
        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmButtonText = button;
        IsConfirming = true;
    }

    private async Task Run(Action<IPowerSupply> action)
    {
        try
        {
            await _supply.Controller.InvokeAsync(action);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void ClearError()
    {
        _errorTimeout.Stop();
        ErrorMessage = null;
    }

    /// <summary>Shows a message in this widget's status line.</summary>
    internal void ReportError(string message) => ShowError(message);

    private void ShowError(string message)
    {
        ErrorMessage = message;
        _errorTimeout.Stop();
        _errorTimeout.Start();
    }
}
