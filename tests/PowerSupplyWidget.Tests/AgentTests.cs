using System.Text.Json;
using System.Text.Json.Nodes;
using PowerSupplyWidget.Agents;
using PowerSupplyWidget.Core;
using PowerSupplyWidget.Drivers.Simulation;

namespace PowerSupplyWidget.Tests;

public class McpServerTests
{
    private static async Task<List<JsonNode>> Exchange(
        AgentCallHandler handler,
        params string[] lines
    )
    {
        using var output = new StringWriter();
        using var server = new McpServer(output, handler, "1.0");
        await server.RunAsync(new StringReader(string.Join("\n", lines)));
        return output
            .ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!)
            .ToList();
    }

    private static Task<JsonNode?> Echo(string tool, JsonElement args, CancellationToken _) =>
        tool == "fail"
            ? throw new AgentException("refused")
            : Task.FromResult<JsonNode?>(new JsonObject { ["tool"] = tool });

    [Fact]
    public async Task Handshake_and_tool_list()
    {
        var replies = await Exchange(
            Echo,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":"b","method":"tools/list"}"""
        );

        Assert.Equal(2, replies.Count);
        Assert.Equal("2025-06-18", (string?)replies[0]["result"]!["protocolVersion"]);
        Assert.Equal("b", (string?)replies[1]["id"]);
        var tools = replies[1]["result"]!["tools"]!.AsArray();
        var voltage = tools.Single(t => (string?)t!["name"] == AgentTools.SetVoltage)!;
        Assert.Equal(
            ["channel", "volts"],
            voltage["inputSchema"]!["required"]!.AsArray().Select(r => (string?)r)
        );
        Assert.Equal(10, tools.Count);
    }

    [Fact]
    public async Task Tool_failures_are_results_and_bad_input_is_an_error()
    {
        var replies = await Exchange(
            Echo,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ok","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"fail"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"nope"}""",
            "not json"
        );

        Assert.False((bool)replies[0]["result"]!["isError"]!);
        Assert.True((bool)replies[1]["result"]!["isError"]!);
        Assert.Equal("refused", (string?)replies[1]["result"]!["content"]![0]!["text"]);
        Assert.Equal(-32601, (int)replies[2]["error"]!["code"]!);
        Assert.Equal(-32700, (int)replies[3]["error"]!["code"]!);
    }

    [Fact]
    public async Task A_waiting_call_can_be_cancelled_and_does_not_block_others()
    {
        var cancelled = false;
        async Task<JsonNode?> Handler(string tool, JsonElement args, CancellationToken ct)
        {
            if (tool != "wait")
                return null;
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled = true;
            }
            return null;
        }

        var replies = await Exchange(
            Handler,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"wait"}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"other"}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}"""
        );

        Assert.True(cancelled);
        Assert.Equal(2, (int)Assert.Single(replies)["id"]!);
    }
}

public sealed class AgentPipeTests : IDisposable
{
    private readonly string _name = $"PowerSupplyWidget.Test.{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    [Fact]
    public async Task Results_and_errors_reach_the_caller()
    {
        _ = AgentPipe.ServeAsync(
            _name,
            (tool, args, _) =>
                tool == "fail"
                    ? throw new AgentException("declined → no")
                    : Task.FromResult<JsonNode?>(args.GetProperty("volts").GetDouble()),
            _stop.Token
        );
        using var args = JsonDocument.Parse("""{"volts":3.3}""");

        var result = await AgentPipe.CallAsync(_name, "ok", args.RootElement, default);
        Assert.Equal(3.3, result!.GetValue<double>());
        var ex = await Assert.ThrowsAsync<AgentException>(() =>
            AgentPipe.CallAsync(_name, "fail", default, default)
        );
        Assert.Equal("declined → no", ex.Message);
    }

    [Fact]
    public async Task Abandoning_a_call_cancels_it_in_the_widget()
    {
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        _ = AgentPipe.ServeAsync(
            _name,
            async (_, _, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
            _stop.Token
        );

        using var abandon = new CancellationTokenSource();
        var call = AgentPipe.CallAsync(_name, "wait", default, abandon.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await abandon.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Says_so_when_the_widget_is_not_running()
    {
        var ex = await Assert.ThrowsAsync<AgentException>(() =>
            AgentPipe.CallAsync(_name, "get_state", default, default)
        );
        Assert.Contains("not running", ex.Message, StringComparison.Ordinal);
    }
}

public class AgentSafetyTests
{
    private static readonly ChannelInfo Channel = new(1, "Out 1", 15, 3, MaxOvp: 22);

    private static ChannelState State(double ovp, bool enabled = true) =>
        new(
            1,
            3.3,
            0.5,
            0,
            0,
            false,
            CurrentLimitMode.Fuse,
            RegulationState.Off,
            null,
            enabled,
            ovp
        );

    [Theory]
    [InlineData(5, 5.01, true)]
    [InlineData(5, 5, false)]
    [InlineData(5, 4, false)]
    [InlineData(double.NaN, 4, true)]
    public void Any_ovp_increase_needs_confirmation(double current, double requested, bool asks)
    {
        Assert.Equal(
            asks,
            OvpPolicy.ReviewOvpChange(Channel, State(current), requested).NeedsConfirmation
        );
        Assert.Equal(
            asks,
            OvpPolicy.ReviewOvpChange(Channel, State(current, false), requested).NeedsConfirmation
        );
    }

    [Fact]
    public void Unknown_state_needs_confirmation() =>
        Assert.True(OvpPolicy.ReviewOvpChange(Channel, null, 4).NeedsConfirmation);

    [Fact]
    public async Task Refresh_sees_earlier_commands_and_refuses_while_paused()
    {
        using var controller = new PowerSupplyController(
            new SimulatedPowerSupply(),
            TimeSpan.FromMinutes(1)
        );
        controller.Start();

        _ = controller.InvokeAsync(s => s.SetVoltage(1, 2.5));
        await controller.RefreshAsync();
        Assert.Equal(2.5, controller.Last!.States![0].VoltageSetpoint);

        await controller.PauseAsync();
        await Assert.ThrowsAsync<InstrumentException>(controller.RefreshAsync);
    }
}
