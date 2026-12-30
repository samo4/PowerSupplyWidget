using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PowerSupplyWidget.App.Services;

public sealed record WidgetPosition(double Left, double Top);

/// <summary>User settings, stored as JSON in %LOCALAPPDATA%\PowerSupplyWidget\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Set by <see cref="UseSimulationFolder"/> before anything is loaded.</summary>
    public static string Folder { get; private set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerSupplyWidget"
        );

    public static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>Keeps a simulated instance from overwriting the settings of the real one.</summary>
    public static void UseSimulationFolder() => Folder = Path.Combine(Folder, "simulation");

    /// <summary>
    /// Lets local agents control the supplies (see README). Raising OVP always needs the user's
    /// confirmation in the widget, whatever this says.
    /// </summary>
    public bool AgentAccess { get; set; } = true;

    /// <summary>
    /// On connect, switch supplies to fuse mode (over-current protection) instead of
    /// constant-current limiting. Skipped for an output that is on and limiting right now,
    /// because switching would trip it.
    /// </summary>
    public bool DefaultFuseMode { get; set; } = true;

    /// <summary>When a setpoint would reach the OVP level, OVP is raised to setpoint + this margin.</summary>
    public double OvpMargin { get; set; } = 1.0;

    /// <summary>
    /// Voltage increases with the output on, and switching on, ramp in steps of this size
    /// (0 = jump straight to the new voltage). Prevents overshoot into capacitive loads.
    /// </summary>
    public double RampStepVolts { get; set; } = 0.25;

    /// <summary>
    /// Ramp step chosen per supply in the widget menu, keyed by model:serial. Overrides
    /// <see cref="RampStepVolts"/> for that supply.
    /// </summary>
    public Dictionary<string, double> RampStepBySupply { get; set; } = [];

    /// <summary>Pause between ramp steps.</summary>
    public int RampDwellMs { get; set; } = 5;

    /// <summary>VISA patterns and/or explicit addresses to scan.</summary>
    public List<string> Resources { get; set; } = ["GPIB?*INSTR"];

    public int PollIntervalMs { get; set; } = 250;

    /// <summary>Mains frequency; measurements integrate over one cycle to reject ripple.</summary>
    public double PowerLineHz { get; set; } = 50;

    /// <summary>How many samples the current chart keeps.</summary>
    public int ChartSamples { get; set; } = 150;

    /// <summary>Full-featured control app (e.g. HP663xxCtrl.exe) opened from the menu.</summary>
    public string? FullAppPath { get; set; }

    public Dictionary<string, WidgetPosition> WidgetPositions { get; set; } = [];

    /// <summary>Channels (model:serial:channel) whose widget the user switched off in the tray menu.</summary>
    public List<string> HiddenWidgets { get; set; } = [];

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(FilePath),
                    JsonOptions
                ) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Settings unreadable, using defaults: {ex.Message}");
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not save settings: {ex.Message}");
        }
    }
}
