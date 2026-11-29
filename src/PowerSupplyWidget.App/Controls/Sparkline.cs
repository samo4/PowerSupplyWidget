using System.Windows;
using System.Windows.Media;

namespace PowerSupplyWidget.App.Controls;

/// <summary>
/// A tiny, dependency-free chart: <see cref="Values"/> as a filled area and, optionally,
/// <see cref="SecondaryValues"/> as a lighter line. Both start at the bottom and use the full
/// height, each on its own fixed scale.
/// </summary>
/// <remarks>
/// Fixed scales give more resolution than auto-scaling and make the picture meaningful: e.g.
/// voltage scaled to its setpoint sits on the top edge in steady state (so only start-up and
/// dips show), and current scaled so its limit is at 90% shows how close the load is to the
/// limit. Values beyond a scale are clipped to the edge. A NaN scale falls back to auto-scaling.
/// </remarks>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = Register<IReadOnlyList<double>?>(
        nameof(Values),
        null
    );

    public static readonly DependencyProperty ScaleProperty = Register(nameof(Scale), double.NaN);

    public static readonly DependencyProperty ReferenceLevelProperty = Register(
        nameof(ReferenceLevel),
        double.NaN
    );

    public static readonly DependencyProperty SecondaryValuesProperty =
        Register<IReadOnlyList<double>?>(nameof(SecondaryValues), null);

    public static readonly DependencyProperty SecondaryScaleProperty = Register(
        nameof(SecondaryScale),
        double.NaN
    );

    public static readonly DependencyProperty CapacityProperty = Register(nameof(Capacity), 150);

    public static readonly DependencyProperty StrokeProperty = Register<Brush>(
        nameof(Stroke),
        Brushes.DodgerBlue
    );

    public static readonly DependencyProperty SecondaryOpacityProperty = Register(
        nameof(SecondaryOpacity),
        0.45
    );

    /// <summary>Primary series (e.g. current), drawn as a filled area.</summary>
    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    /// <summary>Value drawn at the top edge for the primary series; NaN = visible maximum.</summary>
    public double Scale
    {
        get => (double)GetValue(ScaleProperty);
        set => SetValue(ScaleProperty, value);
    }

    /// <summary>Optional faint dashed line at this primary value (e.g. the current limit).</summary>
    public double ReferenceLevel
    {
        get => (double)GetValue(ReferenceLevelProperty);
        set => SetValue(ReferenceLevelProperty, value);
    }

    /// <summary>Optional secondary series (e.g. voltage), drawn as a lighter line.</summary>
    public IReadOnlyList<double>? SecondaryValues
    {
        get => (IReadOnlyList<double>?)GetValue(SecondaryValuesProperty);
        set => SetValue(SecondaryValuesProperty, value);
    }

    /// <summary>Value drawn at the top edge for the secondary series; NaN = visible maximum.</summary>
    public double SecondaryScale
    {
        get => (double)GetValue(SecondaryScaleProperty);
        set => SetValue(SecondaryScaleProperty, value);
    }

    /// <summary>Number of samples the full width represents; new data enters from the right.</summary>
    public int Capacity
    {
        get => (int)GetValue(CapacityProperty);
        set => SetValue(CapacityProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>Opacity of the secondary line relative to <see cref="Stroke"/>.</summary>
    public double SecondaryOpacity
    {
        get => (double)GetValue(SecondaryOpacityProperty);
        set => SetValue(SecondaryOpacityProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double w = ActualWidth,
            h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        // Plot area: 1 px inside the edges so lines at 0 and at full scale stay visible.
        const double top = 1;
        var bottom = h - 1;

        // Theme brushes may be unfreezable (they track resources), so work on snapshots.
        var stroke = Stroke.CloneCurrentValue();
        var primary = Values;
        var primaryScale = ResolveScale(Scale, primary, 1e-3);

        if (primary is { Count: >= 2 })
        {
            var fill = Faded(stroke, 0.18);
            var pen = Pen(stroke, 1.5);
            drawingContext.DrawGeometry(
                fill,
                null,
                Build(primary, w, top, bottom, primaryScale, true)
            );
            drawingContext.DrawGeometry(
                null,
                pen,
                Build(primary, w, top, bottom, primaryScale, false)
            );
        }

        if (double.IsFinite(ReferenceLevel) && ReferenceLevel > 0 && ReferenceLevel <= primaryScale)
        {
            var y = Math.Round(bottom - ReferenceLevel / primaryScale * (bottom - top)) + 0.5;
            var pen = Pen(Faded(stroke, 0.35), 1, dashed: true);
            drawingContext.DrawLine(pen, new Point(0, y), new Point(w, y));
        }

        var secondary = SecondaryValues;
        if (secondary is { Count: >= 2 })
        {
            var scale = ResolveScale(SecondaryScale, secondary, 1.0);
            var pen = Pen(Faded(stroke, SecondaryOpacity), 1.25);
            drawingContext.DrawGeometry(null, pen, Build(secondary, w, top, bottom, scale, false));
        }
    }

    private static double ResolveScale(double scale, IReadOnlyList<double>? values, double floor)
    {
        if (double.IsFinite(scale) && scale > 0)
            return scale;
        var max = floor;
        if (values is not null)
        {
            foreach (var v in values)
            {
                if (double.IsFinite(v) && v > max)
                    max = v;
            }
        }
        return max;
    }

    /// <summary>Maps values (0..scale, clipped) into the vertical range [top, bottom].</summary>
    private StreamGeometry Build(
        IReadOnlyList<double> values,
        double width,
        double top,
        double bottom,
        double scale,
        bool filled
    )
    {
        var step = width / Math.Max(Capacity - 1, 1);
        var x0 = width - (values.Count - 1) * step;
        Point At(int i)
        {
            var v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, scale) : 0;
            return new Point(x0 + i * step, bottom - v / scale * (bottom - top));
        }

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            if (filled)
            {
                g.BeginFigure(new Point(x0, bottom + 1), true, true);
                g.LineTo(At(0), false, false);
            }
            else
            {
                g.BeginFigure(At(0), false, false);
            }
            for (var i = 1; i < values.Count; i++)
                g.LineTo(At(i), !filled, true);
            if (filled)
                g.LineTo(new Point(width, bottom + 1), false, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Brush Faded(Brush brush, double opacity)
    {
        var copy = brush.CloneCurrentValue();
        copy.Opacity = opacity;
        if (copy.CanFreeze)
            copy.Freeze();
        return copy;
    }

    private static Pen Pen(Brush brush, double thickness, bool dashed = false)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
        if (dashed)
            pen.DashStyle = new DashStyle([3, 3], 0);
        if (pen.CanFreeze)
            pen.Freeze();
        return pen;
    }

    private static DependencyProperty Register<T>(string name, T defaultValue) =>
        DependencyProperty.Register(
            name,
            typeof(T),
            typeof(Sparkline),
            new FrameworkPropertyMetadata(
                defaultValue,
                FrameworkPropertyMetadataOptions.AffectsRender
            )
        );
}
