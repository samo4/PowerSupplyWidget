using System.Runtime.InteropServices;
using System.Text;

namespace PowerSupplyWidget.Drivers.Visa;

/// <summary>
/// Minimal P/Invoke surface of the VISA C library (visa64.dll / visa32.dll), which is installed by
/// Keysight IO Libraries, NI-VISA, R&amp;S VISA, etc. Using the C API directly avoids depending on a
/// VISA.NET shared-components version that matches the installed vendor stack.
/// </summary>
internal static partial class VisaNative
{
    private const string Library = "visa";

    public const int Success = 0;
    public const int SuccessMaxCount = 0x3FFF0006;
    public const int ErrorResourceNotFound = unchecked((int)0xBFFF0011);

    public const uint AttrTimeout = 0x3FFF001A;
    public const uint AttrTermChar = 0x3FFF0018;
    public const uint AttrTermCharEnabled = 0x3FFF0038;
    public const ushort GpibRenAddressGoToLocal = 6;

    static VisaNative()
    {
        NativeLibrary.SetDllImportResolver(
            typeof(VisaNative).Assembly,
            static (name, assembly, path) =>
                name == Library
                    ? NativeLibrary.Load(
                        Environment.Is64BitProcess ? "visa64.dll" : "visa32.dll",
                        assembly,
                        path
                    )
                    : IntPtr.Zero
        );
    }

    [LibraryImport(Library)]
    public static partial int viOpenDefaultRM(out uint resourceManager);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int viFindRsrc(
        uint resourceManager,
        string expression,
        out uint findList,
        out uint count,
        [Out] byte[] description
    );

    [LibraryImport(Library)]
    public static partial int viFindNext(uint findList, [Out] byte[] description);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int viOpen(
        uint resourceManager,
        string resourceName,
        uint accessMode,
        uint openTimeout,
        out uint session
    );

    [LibraryImport(Library)]
    public static partial int viClose(uint handle);

    [LibraryImport(Library)]
    public static partial int viSetAttribute(uint handle, uint attribute, nuint value);

    [LibraryImport(Library)]
    public static partial int viWrite(uint session, byte[] buffer, uint count, out uint written);

    [LibraryImport(Library)]
    public static partial int viRead(uint session, [Out] byte[] buffer, uint count, out uint read);

    [LibraryImport(Library)]
    public static partial int viClear(uint session);

    [LibraryImport(Library)]
    public static partial int viGpibControlREN(uint session, ushort mode);

    [LibraryImport(Library)]
    private static partial int viStatusDesc(uint handle, int status, [Out] byte[] description);

    public static string Describe(uint handle, int status)
    {
        var buffer = new byte[256];
        _ = viStatusDesc(handle, status, buffer);
        var text = ReadCString(buffer);
        return string.IsNullOrEmpty(text) ? $"VISA status 0x{status:X8}" : text;
    }

    public static string ReadCString(byte[] buffer)
    {
        var end = Array.IndexOf(buffer, (byte)0);
        return Encoding.ASCII.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }

    /// <summary>Throws for negative (error) status codes; positive codes are warnings/success.</summary>
    public static void Check(int status, uint handle, string operation)
    {
        if (status < 0)
            throw new VisaException(status, $"{operation}: {Describe(handle, status)}");
    }
}

public sealed class VisaException : IOException
{
    public VisaException() { }

    public VisaException(string message)
        : base(message) { }

    public VisaException(string message, Exception innerException)
        : base(message, innerException) { }

    public VisaException(int status, string message)
        : base(message) => Status = status;

    public int Status { get; }
}
