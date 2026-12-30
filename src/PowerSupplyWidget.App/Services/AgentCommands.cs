using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using PowerSupplyWidget.Agents;
using PowerSupplyWidget.App.ViewModels;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.App.Services;

/// <summary>What agent commands need from the application shell.</summary>
internal interface IAgentHost
{
    bool AgentAccess { get; }

    IReadOnlyList<SupplyViewModel> Supplies { get; }

    /// <summary>Why instruments were skipped in the last scan.</summary>
    IReadOnlyList<string> ScanProblems { get; }

    /// <summary>The scan in progress, or a completed task.</summary>
    Task ScanCompleted { get; }

    Task RescanAsync();

    bool IsWidgetVisible(ChannelViewModel channel);

    void SetWidgetVisible(ChannelViewModel channel, bool visible);
}

/// <summary>Carries out <see cref="AgentTools"/> calls. Runs on the UI thread.</summary>
internal sealed class AgentCommands(IAgentHost host)
{
    public async Task<JsonNode?> RunAsync(
        string tool,
        JsonElement arguments,
        CancellationToken cancellation
    )
    {
        if (!host.AgentAccess)
            throw new AgentException("The user has switched agent access off in the settings.");

        if (tool != AgentTools.GetState)
            Trace.TraceInformation($"Agent: {tool} {arguments}");
        try
        {
            await host.ScanCompleted;
            return await RunToolAsync(tool, arguments, cancellation);
        }
        catch (Exception ex)
        {
            Trace.TraceInformation($"Agent: {tool} failed: {ex.Message}");
            throw;
        }
    }

    private async Task<JsonNode?> RunToolAsync(
        string tool,
        JsonElement arguments,
        CancellationToken cancellation
    )
    {
        switch (tool)
        {
            case AgentTools.GetState:
                return await DescribeAllAsync();
            case AgentTools.Rescan:
                await host.RescanAsync();
                return await DescribeAllAsync();
        }

        var id = Argument(arguments, "channel", JsonValueKind.String).GetString();
        var channel = host.Supplies.SelectMany(s => s.Channels).FirstOrDefault(c => c.Key == id)
            ?? throw new AgentException($"No channel \"{id}\". Use an id from get_state.");

        switch (tool)
        {
            case AgentTools.SetVoltage:
                await channel.AgentSetVoltageAsync(Number(arguments, "volts"), cancellation);
                break;
            case AgentTools.SetCurrent:
                await channel.AgentSetCurrentAsync(Number(arguments, "amps"), cancellation);
                break;
            case AgentTools.SetOutput:
                await channel.AgentSetOutputAsync(Boolean(arguments, "on"), cancellation);
                break;
            case AgentTools.SetOvp:
                await channel.AgentSetOvpAsync(Number(arguments, "volts"), cancellation);
                break;
            case AgentTools.SetLimitMode:
                var mode = Argument(arguments, "mode", JsonValueKind.String).GetString() switch
                {
                    "fuse" => CurrentLimitMode.Fuse,
                    "constant_current" => CurrentLimitMode.ConstantCurrent,
                    _ => throw new AgentException("mode must be fuse or constant_current"),
                };
                await channel.AgentSetLimitModeAsync(mode, cancellation);
                break;
            case AgentTools.ClearProtection:
                await channel.AgentClearProtectionAsync(cancellation);
                break;
            case AgentTools.SetSoftStart:
                SetSoftStart(channel.Supply, Number(arguments, "step_volts"));
                break;
            case AgentTools.SetWidgetVisible:
                host.SetWidgetVisible(channel, Boolean(arguments, "visible"));
                break;
            default:
                throw new AgentException($"Unknown tool {tool}");
        }
        return await DescribeAsync(channel.Supply);
    }

    private static void SetSoftStart(SupplyViewModel supply, double step)
    {
        var option = supply.RampOptions.FirstOrDefault(o => Math.Abs(o.StepVolts - step) < 1e-9)
            ?? throw new AgentException(
                "step_volts must be one of "
                    + JsonSerializer.Serialize(supply.RampOptions.Select(o => o.StepVolts))
            );
        option.SelectCommand.Execute(null);
    }

    private async Task<JsonNode> DescribeAllAsync()
    {
        var supplies = new JsonArray();
        foreach (var supply in host.Supplies.ToList())
            supplies.Add(await DescribeAsync(supply));
        return new JsonObject
        {
            ["supplies"] = supplies,
            ["scan_problems"] = new JsonArray([
                .. host.ScanProblems.Select(p => (JsonNode)JsonValue.Create(p)),
            ]),
        };
    }

    private async Task<JsonNode> DescribeAsync(SupplyViewModel supply)
    {
        string? error = null;
        try
        {
            await supply.Controller.RefreshAsync();
        }
        catch (Exception ex)
        {
            error = ex.Message; // the last known values are still useful
        }

        var identity = supply.Supply.Identity;
        return new JsonObject
        {
            ["model"] = identity.Model,
            ["serial"] = identity.SerialNumber,
            ["address"] = identity.Address,
            ["simulated"] = supply.IsSimulated,
            ["error"] = error is null ? null : $"Values may be outdated: {error}",
            ["coupled_outputs"] = supply.Supply.OutputsCoupled,
            ["coupled_limit_mode"] = supply.Supply.LimitModeCoupled,
            ["soft_start_step_volts"] = supply.Ramp.StepVolts,
            ["soft_start_options"] = new JsonArray([
                .. supply.RampOptions.Select(o => (JsonNode)JsonValue.Create(o.StepVolts)),
            ]),
            ["channels"] = new JsonArray([.. supply.Channels.Select(Describe)]),
        };
    }

    private JsonNode Describe(ChannelViewModel channel)
    {
        var info = channel.Info;
        var result = new JsonObject
        {
            ["channel"] = channel.Key,
            ["name"] = info.Name,
            ["max_volts"] = Finite(info.MaxVoltage),
            ["max_amps"] = Finite(info.MaxCurrent),
            ["has_ovp"] = info.HasOvp,
            ["max_ovp_volts"] = Finite(info.MaxOvp),
            ["widget_visible"] = host.IsWidgetVisible(channel),
            ["awaiting_user_confirmation"] = channel.IsConfirming,
        };
        if (channel.State is not { } state)
            return result;

        result["output_on"] = state.OutputEnabled;
        result["regulation"] = state.Regulation.ToString();
        result["trip"] = state.IsTripped ? state.Fault : null;
        result["set_volts"] = Finite(state.VoltageSetpoint);
        result["set_amps"] = Finite(state.CurrentSetpoint);
        result["measured_volts"] = Finite(state.MeasuredVoltage);
        result["measured_amps"] = Finite(state.MeasuredCurrent);
        result["limit_mode"] =
            state.LimitMode == CurrentLimitMode.Fuse ? "fuse" : "constant_current";
        result["ovp_enabled"] = state.OvpEnabled;
        result["ovp_volts"] = Finite(state.OvpLevel);
        return result;
    }

    /// <summary>JSON has no NaN or infinity; both mean "unknown" here.</summary>
    private static JsonValue? Finite(double value) =>
        double.IsFinite(value) ? JsonValue.Create(Math.Round(value, 6)) : null;

    private static double Number(JsonElement arguments, string name) =>
        Argument(arguments, name, JsonValueKind.Number).GetDouble();

    private static bool Boolean(JsonElement arguments, string name) =>
        Argument(arguments, name, JsonValueKind.True, JsonValueKind.False).GetBoolean();

    private static JsonElement Argument(
        JsonElement arguments,
        string name,
        params JsonValueKind[] kinds
    ) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value)
        && kinds.Contains(value.ValueKind)
            ? value
            : throw new AgentException($"Missing or invalid argument \"{name}\"");
}
