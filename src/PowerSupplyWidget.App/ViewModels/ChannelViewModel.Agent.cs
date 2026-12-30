using PowerSupplyWidget.Agents;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.App.ViewModels;

/// <summary>
/// The widget's commands as agents use them: same checks, but on freshly read state, with
/// failures thrown instead of shown, and with every OVP increase confirmed by the user.
/// </summary>
public sealed partial class ChannelViewModel
{
    /// <summary>Shorter than the usual 60 s tool timeout, so the agent gets a clear answer.</summary>
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(45);

    /// <summary>What a command would do, given the state at the time it was planned.</summary>
    /// <param name="Reason">Completes "would trip OVP" in the question; null = a plain raise.</param>
    private sealed record AgentPlan(
        Action<IPowerSupply> Action,
        OvpReview Review,
        string? Reason = null,
        string ConfirmButton = "Raise OVP"
    );

    internal Task AgentSetVoltageAsync(double volts, CancellationToken cancellation) =>
        RunForAgentAsync(
            () =>
            {
                Refuse(VoltageProblem(volts));
                return new AgentPlan(
                    SetVoltageSoftly(volts),
                    _supply.Policy.ReviewSetpoint(Info, _state, volts),
                    DescribeSetVoltage(volts),
                    "Raise OVP & set"
                );
            },
            cancellation
        );

    internal Task AgentSetCurrentAsync(double amps, CancellationToken cancellation) =>
        RunForAgentAsync(
            () =>
            {
                Refuse(CurrentProblem(amps));
                return new AgentPlan(s => s.SetCurrent(Info.Index, amps), OvpReview.None);
            },
            cancellation
        );

    internal Task AgentSetOutputAsync(bool on, CancellationToken cancellation) =>
        RunForAgentAsync(
            () =>
            {
                if (!on)
                    return new AgentPlan(s => s.SetOutput(Info.Index, false), OvpReview.None);
                if (IsTripped)
                    Refuse($"{TripMessage}. Call clear_protection first.");
                if (IsOutputOn)
                    return null; // a soft start would drop a live output to 0 V
                return new AgentPlan(
                    TurnOnSoftly(),
                    _supply.Policy.ReviewOutputOn(
                        _supply.ChannelsEnergizedBy(this).Select(c => (c.Info, c.State))
                    ),
                    "Turning the output on",
                    "Raise OVP & turn on"
                );
            },
            cancellation
        );

    internal Task AgentSetOvpAsync(double volts, CancellationToken cancellation)
    {
        // The question shows two decimals, so that is also all that can be asked for.
        var level = Math.Round(volts, 2);
        return RunForAgentAsync(
            () =>
            {
                Refuse(HasOvp ? OvpProblem(level) : "This channel has no OVP");
                var review = OvpPolicy.ReviewOvpChange(Info, _state, level);
                return new AgentPlan(
                    review.NeedsConfirmation
                        ? _ => { } // the raise itself is all there is to do
                        : s => s.SetOverVoltageProtection(Info.Index, level),
                    review
                );
            },
            cancellation
        );
    }

    internal Task AgentSetLimitModeAsync(CurrentLimitMode mode, CancellationToken cancellation) =>
        RunForAgentAsync(
            () => new AgentPlan(s => s.SetLimitMode(Info.Index, mode), OvpReview.None),
            cancellation
        );

    internal Task AgentClearProtectionAsync(CancellationToken cancellation) =>
        RunForAgentAsync(
            () => new AgentPlan(s => s.ResetProtection(Info.Index), OvpReview.None),
            cancellation
        );

    private static void Refuse(string? problem)
    {
        if (problem is not null)
            throw new AgentException(problem);
    }

    /// <param name="plan">Called on fresh state; null means there is nothing to do.</param>
    private async Task RunForAgentAsync(Func<AgentPlan?> plan, CancellationToken cancellation)
    {
        var confirmed = OvpReview.None;
        if (await TryRunAsync(plan, confirmed, cancellation) is not { } pending)
            return;

        // The gate is free while the user decides, so an agent can still switch the output off.
        await ConfirmByUserAsync(pending, cancellation);
        confirmed = pending.Review;

        // Planned again, because the state may have changed since. Only what the user saw counts.
        if (await TryRunAsync(plan, confirmed, cancellation) is not null)
            throw new AgentException(
                "The supply's state changed while waiting for the user. Nothing was changed; "
                    + "read the state and try again."
            );
    }

    /// <returns>Null when done, or the plan if it raises OVP in a way not yet confirmed.</returns>
    private async Task<AgentPlan?> TryRunAsync(
        Func<AgentPlan?> plan,
        OvpReview confirmed,
        CancellationToken cancellation
    )
    {
        await _supply.AgentGate.WaitAsync(cancellation);
        try
        {
            // The update this publishes is queued to the UI thread before this await resumes on
            // it, so the properties read by the plan are current.
            await _supply.Controller.RefreshAsync();
            cancellation.ThrowIfCancellationRequested();
            if (plan() is not { } planned)
                return null;
            Refuse(planned.Review.Problem);
            if (
                planned.Review.NeedsConfirmation
                && !planned.Review.Raises.SequenceEqual(confirmed.Raises)
            )
                return planned;
            await _supply.Controller.InvokeAsync(RaiseOvpThen(planned.Review, planned.Action));
            return null;
        }
        finally
        {
            _supply.AgentGate.Release();
        }
    }

    /// <summary>Returns once the user accepted in the widget; throws in every other case.</summary>
    private async Task ConfirmByUserAsync(AgentPlan plan, CancellationToken cancellation)
    {
        // Never swap the question under a user who is about to answer another one.
        if (IsConfirming)
            throw new AgentException(
                "The widget is already waiting for the user to answer another confirmation."
            );

        var answer = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var details = DescribeRaises(plan.Review);
        AskConfirmation(
            "Agent asks to raise OVP",
            plan.Reason is null ? details : $"{plan.Reason} would trip OVP.\n\n{details}",
            plan.ConfirmButton,
            () =>
            {
                answer.TrySetResult(true);
                return Task.CompletedTask;
            },
            () => answer.TrySetResult(false)
        );

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(ConfirmationTimeout);
        await Task.WhenAny(answer.Task, Task.Delay(Timeout.Infinite, timeout.Token));
        if (!answer.Task.IsCompleted)
        {
            CancelConfirm();
            cancellation.ThrowIfCancellationRequested();
            throw new AgentException(
                "The user did not answer the OVP confirmation in time. Nothing was changed."
            );
        }
        if (!await answer.Task)
            throw new AgentException(
                "The confirmation was closed without being accepted. Nothing was changed."
            );
    }
}
