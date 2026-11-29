using System.Globalization;

namespace PowerSupplyWidget.Core;

/// <summary>Parses and formats values the way people type them: "3.3", "3,3 V", "500m", "250 mA".</summary>
public static class EngineeringValue
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static bool TryParse(string? text, string unit, out double value)
    {
        value = double.NaN;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var s = text.Trim().Replace(',', '.').Replace(" ", "", StringComparison.Ordinal);
        if (s.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
            s = s[..^unit.Length];

        var scale = 1.0;
        if (s.Length > 0)
        {
            switch (s[^1])
            {
                case 'm':
                    scale = 1e-3;
                    break;
                case 'u':
                case 'µ':
                    scale = 1e-6;
                    break;
                case 'k':
                    scale = 1e3;
                    break;
            }
            if (scale != 1.0)
                s = s[..^1];
        }

        if (!double.TryParse(s, NumberStyles.Float, Invariant, out var parsed))
            return false;
        if (!double.IsFinite(parsed))
            return false;
        value = parsed * scale;
        return true;
    }

    public static string FormatVoltage(double volts) =>
        double.IsFinite(volts) ? volts.ToString("0.000", Invariant) : "—";

    /// <summary>Formats a current with a unit, switching to mA below 1 A.</summary>
    public static string FormatCurrent(double amps)
    {
        if (!double.IsFinite(amps))
            return "—";
        return Math.Abs(amps) < 1.0
            ? (amps * 1e3).ToString("0.00", Invariant) + " mA"
            : amps.ToString("0.000", Invariant) + " A";
    }
}
