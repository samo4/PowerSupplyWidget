using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PowerSupplyWidget.Agents;

/// <summary>
/// A minimal Model Context Protocol server over newline-delimited JSON-RPC (the stdio transport).
/// It only offers tools, and passes each call to a handler.
/// </summary>
public sealed class McpServer(TextWriter output, AgentCallHandler handler, string version)
    : IDisposable
{
    private static readonly string[] ProtocolVersions =
    [
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    ];

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;

    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    public void Dispose() => _writing.Dispose();

    /// <summary>Serves until the client closes its end, which cancels calls still running.</summary>
    public async Task RunAsync(TextReader input)
    {
        using var closed = new CancellationTokenSource();
        var calls = new List<Task>();
        while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            calls.RemoveAll(t => t.IsCompleted);
            // Tool calls run concurrently; everything else completes before the next line is read.
            if (await DispatchAsync(line, closed.Token).ConfigureAwait(false) is { } call)
                calls.Add(call);
        }
        await closed.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(calls).ConfigureAwait(false);
    }

    /// <returns>The tool call it started, if any.</returns>
    private async Task<Task?> DispatchAsync(string line, CancellationToken closed)
    {
        JsonElement message;
        try
        {
            using var document = JsonDocument.Parse(line);
            message = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            await SendErrorAsync(null, ParseError, ex.Message).ConfigureAwait(false);
            return null;
        }

        if (
            message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("method", out var m)
            || m.ValueKind != JsonValueKind.String
        )
        {
            await SendErrorAsync(null, InvalidRequest, "Expected a JSON-RPC request")
                .ConfigureAwait(false);
            return null;
        }

        var method = m.GetString();
        message.TryGetProperty("params", out var parameters);
        if (!message.TryGetProperty("id", out var id))
        {
            if (
                method == "notifications/cancelled"
                && Property(parameters, "requestId") is { } cancelled
                && _running.TryGetValue(cancelled.GetRawText(), out var running)
            )
            {
                try
                {
                    await running.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { } // it just finished
            }
            return null;
        }

        switch (method)
        {
            case "initialize":
                var requested = Property(parameters, "protocolVersion")
                    is { ValueKind: JsonValueKind.String } v
                    ? v.GetString()
                    : null;
                await SendResultAsync(
                        id,
                        new JsonObject
                        {
                            ["protocolVersion"] = ProtocolVersions.Contains(requested)
                                ? requested
                                : ProtocolVersions[0],
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["serverInfo"] = new JsonObject
                            {
                                ["name"] = "power-supply-widget",
                                ["version"] = version,
                            },
                            ["instructions"] = AgentTools.Instructions,
                        }
                    )
                    .ConfigureAwait(false);
                return null;
            case "ping":
                await SendResultAsync(id, new JsonObject()).ConfigureAwait(false);
                return null;
            case "tools/list":
                await SendResultAsync(id, new JsonObject { ["tools"] = AgentTools.Describe() })
                    .ConfigureAwait(false);
                return null;
            case "tools/call":
                return CallToolAsync(id, parameters, closed);
            default:
                await SendErrorAsync(id, MethodNotFound, $"Unknown method {method}")
                    .ConfigureAwait(false);
                return null;
        }
    }

    private async Task CallToolAsync(
        JsonElement id,
        JsonElement parameters,
        CancellationToken closed
    )
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(closed);
        var key = id.GetRawText();
        _running[key] = cancellation;
        string text;
        var failed = false;
        try
        {
            var tool = Property(parameters, "name") is { ValueKind: JsonValueKind.String } name
                ? name.GetString()!
                : throw new AgentException("Missing tool name");
            var result = await handler(
                    tool,
                    Property(parameters, "arguments") ?? default,
                    cancellation.Token
                )
                .ConfigureAwait(false);
            text = result?.ToJsonString() ?? "{}";
        }
        catch (Exception ex)
        {
            text = ex.Message;
            failed = true;
        }
        finally
        {
            _running.TryRemove(key, out _);
        }

        if (cancellation.IsCancellationRequested)
            return; // MCP: a cancelled request gets no response
        await SendResultAsync(
                id,
                new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = text }
                    ),
                    ["isError"] = failed,
                }
            )
            .ConfigureAwait(false);
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : null;

    private Task SendResultAsync(JsonElement id, JsonObject result) =>
        SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            }
        );

    private Task SendErrorAsync(JsonElement? id, int code, string message) =>
        SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id is { } known ? JsonNode.Parse(known.GetRawText()) : null,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
            }
        );

    private async Task SendAsync(JsonObject message)
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            await output.WriteAsync(message.ToJsonString() + "\n").ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException) { } // the client is gone; the read loop ends on its own
        finally
        {
            _writing.Release();
        }
    }
}
