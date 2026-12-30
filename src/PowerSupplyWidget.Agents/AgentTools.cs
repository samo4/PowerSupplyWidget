using System.Text.Json.Nodes;

namespace PowerSupplyWidget.Agents;

/// <summary>What agents can do, as advertised over MCP. The widget implements each one.</summary>
public static class AgentTools
{
    public const string GetState = "get_state";
    public const string SetVoltage = "set_voltage";
    public const string SetCurrent = "set_current";
    public const string SetOutput = "set_output";
    public const string SetOvp = "set_ovp";
    public const string SetLimitMode = "set_limit_mode";
    public const string ClearProtection = "clear_protection";
    public const string SetSoftStart = "set_soft_start";
    public const string SetWidgetVisible = "set_widget_visible";
    public const string Rescan = "rescan";

    public const string Instructions =
        "Controls real bench power supplies through the Power Supply Widget running on this "
        + "computer. Call get_state first to get channel ids, limits and settings. Anything that "
        + "raises over-voltage protection (OVP) opens a confirmation in the widget that only the "
        + "user can accept; the call waits for the answer. If it is declined or times out, "
        + "nothing was changed: talk to the user, and don't look for a way around it.";

    private const string OvpNote =
        " If this needs a higher OVP level, the user must confirm in the widget; the call waits "
        + "up to 45 s for that.";

    public static JsonArray Describe() =>
        [
            Tool(
                GetState,
                "Read every channel: id, limits, setpoints, measurements, output, OVP, trips.",
                readOnly: true
            ),
            ChannelTool(
                SetVoltage,
                "Set a channel's voltage. Increases are ramped while the output is on." + OvpNote,
                false,
                ("volts", Number("Voltage setpoint in volts"))
            ),
            ChannelTool(
                SetCurrent,
                "Set a channel's current limit (the trip level in fuse mode).",
                false,
                ("amps", Number("Current in amperes"))
            ),
            ChannelTool(
                SetOutput,
                "Switch an output on (with soft start) or off. On supplies with coupled_outputs "
                    + "this switches all outputs together. A tripped output needs "
                    + "clear_protection first."
                    + OvpNote,
                false,
                ("on", Boolean("true = on, false = off"))
            ),
            ChannelTool(
                SetOvp,
                "Set and enable over-voltage protection. Must be above the voltage setpoint. "
                    + "Lowering applies at once; raising needs the user's confirmation in the "
                    + "widget, which the call waits for (up to 45 s).",
                false,
                ("volts", Number("OVP level in volts (0.01 V resolution)"))
            ),
            ChannelTool(
                SetLimitMode,
                "Choose what happens at the current limit.",
                false,
                (
                    "mode",
                    new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("fuse", "constant_current"),
                        ["description"] = "fuse = trip the output off; constant_current = regulate",
                    }
                )
            ),
            ChannelTool(
                ClearProtection,
                "Switch the output off and clear a protection trip.",
                false
            ),
            ChannelTool(
                SetSoftStart,
                "Choose the ramp step for voltage increases, for the whole supply.",
                false,
                ("step_volts", Number("One of soft_start_options from get_state; 0 = no ramp"))
            ),
            ChannelTool(
                SetWidgetVisible,
                "Show or hide a channel's widget on the user's screen (remembered).",
                false,
                ("visible", Boolean("true = show, false = hide"))
            ),
            Tool(
                Rescan,
                "Reconnect and search for instruments again. Outputs keep their state.",
                readOnly: false
            ),
        ];

    private static JsonObject Number(string description) =>
        new() { ["type"] = "number", ["description"] = description };

    private static JsonObject Boolean(string description) =>
        new() { ["type"] = "boolean", ["description"] = description };

    /// <summary>A tool for one channel.</summary>
    private static JsonObject ChannelTool(
        string name,
        string description,
        bool readOnly,
        params (string Name, JsonObject Schema)[] parameters
    )
    {
        var properties = new JsonObject
        {
            ["channel"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Channel id from get_state, e.g. 66309D:MY43000000:1",
            },
        };
        foreach (var (key, schema) in parameters)
            properties[key] = schema;
        return Tool(name, description, readOnly, properties);
    }

    /// <summary>A tool without parameters.</summary>
    private static JsonObject Tool(string name, string description, bool readOnly) =>
        Tool(name, description, readOnly, new JsonObject());

    private static JsonObject Tool(
        string name,
        string description,
        bool readOnly,
        JsonObject properties
    ) =>
        new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray([
                    .. properties.Select(p => (JsonNode)JsonValue.Create(p.Key)),
                ]),
                ["additionalProperties"] = false,
            },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly },
        };
}
