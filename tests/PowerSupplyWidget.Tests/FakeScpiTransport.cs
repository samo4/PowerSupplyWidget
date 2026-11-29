using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Tests;

/// <summary>Scripted SCPI endpoint: answers queries from a table and records every command.</summary>
internal sealed class FakeScpiTransport(string address = "GPIB0::5::INSTR") : IScpiTransport
{
    private string? _pendingQuery;

    public Dictionary<string, string> Responses { get; } =
        new(StringComparer.OrdinalIgnoreCase) { ["SYST:ERR?"] = "+0,\"No error\"" };

    public Queue<string> ErrorQueue { get; } = new();

    public List<string> Sent { get; } = [];

    public bool Disposed { get; private set; }

    public string Address { get; } = address;

    public void Write(string command)
    {
        Sent.Add(command);
        _pendingQuery = command.Contains('?', StringComparison.Ordinal) ? command : null;
    }

    public string Read()
    {
        var query = _pendingQuery ?? throw new InvalidOperationException("Read without query");
        _pendingQuery = null;
        if (query == "SYST:ERR?" && ErrorQueue.TryDequeue(out var error))
            return error;
        return Responses.TryGetValue(query, out var response)
            ? response
            : throw new InvalidOperationException($"No scripted response for '{query}'");
    }

    public void Clear() { }

    public void GoToLocal() { }

    public void Dispose() => Disposed = true;
}
