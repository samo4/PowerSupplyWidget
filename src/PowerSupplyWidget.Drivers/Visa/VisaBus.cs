using System.Text;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.Drivers.Visa;

/// <summary>Instrument bus backed by the system VISA library (GPIB, USB-TMC, TCPIP, ...).</summary>
public sealed class VisaBus : IInstrumentBus, IDisposable
{
    private readonly uint _resourceManager;
    private bool _disposed;

    public VisaBus()
    {
        try
        {
            VisaNative.Check(
                VisaNative.viOpenDefaultRM(out _resourceManager),
                0,
                "viOpenDefaultRM"
            );
        }
        catch (DllNotFoundException ex)
        {
            throw new VisaException(
                "No VISA library found. Install Keysight IO Libraries Suite or NI-VISA.",
                ex
            );
        }
    }

    public IReadOnlyList<string> FindResources(string pattern)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var buffer = new byte[256];
        var status = VisaNative.viFindRsrc(
            _resourceManager,
            pattern,
            out var list,
            out var count,
            buffer
        );
        if (status == VisaNative.ErrorResourceNotFound)
            return [];
        VisaNative.Check(status, _resourceManager, $"viFindRsrc({pattern})");

        try
        {
            var result = new List<string>((int)count) { VisaNative.ReadCString(buffer) };
            for (var i = 1; i < count; i++)
            {
                Array.Clear(buffer);
                VisaNative.Check(VisaNative.viFindNext(list, buffer), list, "viFindNext");
                result.Add(VisaNative.ReadCString(buffer));
            }
            return result;
        }
        finally
        {
            _ = VisaNative.viClose(list);
        }
    }

    public IScpiTransport Open(string address, TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var ms = (uint)timeout.TotalMilliseconds;
        VisaNative.Check(
            VisaNative.viOpen(_resourceManager, address, 0, ms, out var session),
            _resourceManager,
            $"Open {address}"
        );
        try
        {
            VisaNative.Check(
                VisaNative.viSetAttribute(session, VisaNative.AttrTimeout, ms),
                session,
                "Set timeout"
            );
            _ = VisaNative.viSetAttribute(session, VisaNative.AttrTermChar, '\n');
            _ = VisaNative.viSetAttribute(session, VisaNative.AttrTermCharEnabled, 1);
            return new VisaTransport(session, address);
        }
        catch
        {
            _ = VisaNative.viClose(session);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _ = VisaNative.viClose(_resourceManager);
    }
}

internal sealed class VisaTransport(uint session, string address) : IScpiTransport
{
    private const int ChunkSize = 4096;
    private readonly byte[] _chunk = new byte[ChunkSize];
    private bool _disposed;

    public string Address { get; } = address;

    public void Write(string command)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bytes = Encoding.ASCII.GetBytes(command + "\n");
        VisaNative.Check(
            VisaNative.viWrite(session, bytes, (uint)bytes.Length, out _),
            session,
            $"Write '{command}'"
        );
    }

    public string Read()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sb = new StringBuilder();
        int status;
        do
        {
            status = VisaNative.viRead(session, _chunk, ChunkSize, out var read);
            VisaNative.Check(status, session, "Read");
            sb.Append(Encoding.ASCII.GetString(_chunk, 0, (int)read));
        } while (status == VisaNative.SuccessMaxCount);
        return sb.ToString();
    }

    public void Clear() => VisaNative.Check(VisaNative.viClear(session), session, "Device clear");

    public void GoToLocal() =>
        // Only meaningful on GPIB; other interfaces return an error we can ignore.
        _ = VisaNative.viGpibControlREN(session, VisaNative.GpibRenAddressGoToLocal);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _ = VisaNative.viClose(session);
    }
}
