using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PowerSupplyWidget.Agents;

/// <summary>Runs one tool call and returns its JSON result; failures are thrown.</summary>
public delegate Task<JsonNode?> AgentCallHandler(
    string tool,
    JsonElement arguments,
    CancellationToken cancellation
);

/// <summary>A call that was refused or failed, with a message meant for the agent.</summary>
public sealed class AgentException : Exception
{
    public AgentException() { }

    public AgentException(string message)
        : base(message) { }

    public AgentException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>
/// The link between the running widget and agent bridges: a named pipe that only the current
/// user can open. One connection carries one call, as a line of JSON each way:
/// <c>{"tool":"set_voltage","arguments":{…}}</c> → <c>{"ok":true,"result":…}</c> or
/// <c>{"ok":false,"error":"…"}</c>. Closing the connection early cancels the call.
/// </summary>
public static class AgentPipe
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The simulator has its own pipe, so an agent can't mistake one for the other.</summary>
    public static string Name(bool simulated) =>
        simulated ? "PowerSupplyWidget.Agent.Simulation" : "PowerSupplyWidget.Agent";

    /// <summary>Serves calls until cancelled.</summary>
    public static async Task ServeAsync(
        string pipeName,
        AgentCallHandler handler,
        CancellationToken cancellation
    )
    {
        while (!cancellation.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
                );
                await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                // Not awaited: "output off" must get through while another call waits for the user.
                _ = HandleAsync(pipe, handler, cancellation);
            }
            catch (Exception ex)
            {
                if (pipe is not null)
                    await pipe.DisposeAsync().ConfigureAwait(false);
                if (cancellation.IsCancellationRequested)
                    return;
                Trace.TraceWarning($"Agent pipe: {ex.Message}");
                await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task HandleAsync(
        NamedPipeServerStream pipe,
        AgentCallHandler handler,
        CancellationToken cancellation
    )
    {
        try
        {
            await using var _ = pipe.ConfigureAwait(false);
            using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            using var reader = new StreamReader(pipe, Utf8, false, 1024, leaveOpen: true);
            var line = await reader.ReadLineAsync(call.Token).ConfigureAwait(false);
            if (line is null)
                return;

            var watch = CancelOnDisconnectAsync(reader, call);
            JsonObject response;
            try
            {
                using var request = JsonDocument.Parse(line);
                var tool = request.RootElement.GetProperty("tool").GetString() ?? string.Empty;
                request.RootElement.TryGetProperty("arguments", out var arguments);
                response = new JsonObject
                {
                    ["ok"] = true,
                    ["result"] = await handler(tool, arguments, call.Token).ConfigureAwait(false),
                };
            }
            catch (Exception ex)
            {
                response = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }

            if (!call.IsCancellationRequested)
            {
                var bytes = Utf8.GetBytes(response.ToJsonString() + "\n");
                await pipe.WriteAsync(bytes, call.Token).ConfigureAwait(false);
            }
            // The client closes after reading the answer; closing first could discard it.
            await watch.WaitAsync(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is IOException or OperationCanceledException or TimeoutException)
        {
            // The client is gone or we are shutting down; there is no one to answer.
        }
    }

    private static async Task CancelOnDisconnectAsync(
        StreamReader reader,
        CancellationTokenSource call
    )
    {
        try
        {
            while (await reader.ReadLineAsync(call.Token).ConfigureAwait(false) is not null) { }
            await call.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            try
            {
                await call.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Sends one call to the running widget.</summary>
    public static async Task<JsonNode?> CallAsync(
        string pipeName,
        string tool,
        JsonElement arguments,
        CancellationToken cancellation
    )
    {
        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        await using var _ = pipe.ConfigureAwait(false);
        try
        {
            await pipe.ConnectAsync(2000, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AgentException(
                "Power Supply Widget is not running. Ask the user to start it."
            );
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new AgentException(
                "Power Supply Widget runs as another user or with different privileges.",
                ex
            );
        }

        var request = new JsonObject { ["tool"] = tool };
        if (arguments.ValueKind == JsonValueKind.Object)
            request["arguments"] = JsonObject.Create(arguments);
        await pipe.WriteAsync(Utf8.GetBytes(request.ToJsonString() + "\n"), cancellation)
            .ConfigureAwait(false);

        using var reader = new StreamReader(pipe, Utf8, false, 1024, leaveOpen: true);
        var line = await reader.ReadLineAsync(cancellation).ConfigureAwait(false)
            ?? throw new AgentException(
                "Power Supply Widget closed before answering. Read the state before continuing."
            );
        var response = JsonNode.Parse(line)!.AsObject();
        if (response["ok"]?.GetValue<bool>() != true)
            throw new AgentException(response["error"]?.GetValue<string>() ?? "Unknown error");
        return response["result"]?.DeepClone();
    }
}
