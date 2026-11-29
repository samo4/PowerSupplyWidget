namespace PowerSupplyWidget.Core;

/// <summary>Line-oriented SCPI I/O to a single instrument (GPIB, USB-TMC, LAN, ...).</summary>
public interface IScpiTransport : IDisposable
{
    string Address { get; }

    void Write(string command);

    string Read();

    string Query(string command)
    {
        Write(command);
        return Read().Trim();
    }

    /// <summary>Device clear: aborts pending I/O and empties the instrument's buffers.</summary>
    void Clear();

    /// <summary>Releases remote lockout so the front panel works again (GPIB GTL).</summary>
    void GoToLocal();
}

/// <summary>Enumerates and opens instruments on some bus (VISA, raw sockets, a simulator, ...).</summary>
public interface IInstrumentBus
{
    IReadOnlyList<string> FindResources(string pattern);

    IScpiTransport Open(string address, TimeSpan timeout);
}
