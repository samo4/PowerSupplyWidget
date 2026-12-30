using System.IO;
using System.Reflection;
using System.Text;
using PowerSupplyWidget.Agents;

namespace PowerSupplyWidget.App;

/// <summary>Entry point: the widget, or with <c>--mcp</c> the bridge that agents start.</summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--mcp", StringComparer.OrdinalIgnoreCase))
            RunBridgeAsync(AgentPipe.Name(ParseSimulateArg(args) > 0)).GetAwaiter().GetResult();
        else
            App.Main();
    }

    /// <summary>MCP on stdin/stdout; each tool call goes to the running widget.</summary>
    private static async Task RunBridgeAsync(string pipeName)
    {
        // Console.In/Out would use the console code page; MCP is UTF-8.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8);
        var version = typeof(Program)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?? "0";
        using var server = new McpServer(
            output,
            (tool, arguments, cancellation) =>
                AgentPipe.CallAsync(pipeName, tool, arguments, cancellation),
            version
        );
        await server.RunAsync(input);
    }

    /// <returns>Number of simulated supplies; 0 = real instruments.</returns>
    public static int ParseSimulateArg(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.Equals("--simulate", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (
                arg.StartsWith("--simulate=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg["--simulate=".Length..], out var n)
            )
                return Math.Clamp(n, 0, 8);
        }
        return 0;
    }
}
