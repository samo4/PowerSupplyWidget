using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PowerSupplyWidget.App.ViewModels;

/// <summary>One choice in the widget's "Soft start" menu.</summary>
public sealed partial class RampOption : ObservableObject
{
    private RampOption(double stepVolts, string label, Action<RampOption> select)
    {
        StepVolts = stepVolts;
        Label = label;
        SelectCommand = new RelayCommand(() => select(this));
    }

    /// <summary>
    /// Measured on a 66309D over GPIB: each ramp step takes about 31 ms (command, error check,
    /// dwell), so the time to reach a voltage is set mainly by the step count.
    /// </summary>
    private const double SecondsPerStep = 0.031;

    /// <summary>Ramp step in volts; 0 means no ramp.</summary>
    public double StepVolts { get; }

    public string Label { get; }

    public ICommand SelectCommand { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// Re-announces <see cref="IsSelected"/>: a checkable menu item flips its own check on click,
    /// which must be corrected even when the value itself did not change.
    /// </summary>
    public void RefreshSelection() => OnPropertyChanged(nameof(IsSelected));

    /// <summary>The menu presets, plus <paramref name="current"/> if it is not one of them.</summary>
    public static List<RampOption> Presets(double current, Action<RampOption> select)
    {
        var steps = new List<double> { 0, 0.1, 0.25, 0.5, 1.0 };
        if (!steps.Any(s => Math.Abs(s - current) < 1e-9))
            steps.Add(current);
        return steps
            .OrderBy(s => s)
            .Select(s => new RampOption(s, Describe(s), select)
            {
                IsSelected = Math.Abs(s - current) < 1e-9,
            })
            .ToList();
    }

    private static string Describe(double step)
    {
        if (step <= 0)
            return "Off (jump straight to the new voltage)";
        var seconds = 12 / step * SecondsPerStep;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:0.##} V steps (≈{1:0.#} s to 12 V)",
            step,
            seconds
        );
    }
}
