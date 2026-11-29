using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PowerSupplyWidget.Core;

namespace PowerSupplyWidget.App.Controls;

/// <summary>
/// Numeric entry for an instrument setpoint, behaving like a bench supply's knob + keypad:
/// <list type="bullet">
/// <item>Shows the instrument's value (<see cref="Value"/>) whenever you are not editing.</item>
/// <item>One click selects the whole value, so typing replaces it.</item>
/// <item>Enter, Tab or clicking elsewhere applies; Esc cancels. A typed value is never silently dropped.</item>
/// <item>↑/↓ or the mouse wheel step the digit at the caret (whole value selected: <see cref="DefaultStep"/>)
/// and apply after a short pause, like turning a knob.</item>
/// <item>While edited but not applied, <see cref="IsPending"/> is set; unparsable text sets <see cref="IsInvalid"/>.</item>
/// </list>
/// </summary>
public sealed class SetpointBox : TextBox
{
    private static readonly TimeSpan StepCommitDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>After applying, ignore stale poll results for this long so the box doesn't flicker.</summary>
    private static readonly TimeSpan HoldAfterCommit = TimeSpan.FromMilliseconds(900);

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(SetpointBox),
        new PropertyMetadata(double.NaN, (d, _) => ((SetpointBox)d).OnValueChanged())
    );

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit),
        typeof(string),
        typeof(SetpointBox),
        new PropertyMetadata("V")
    );

    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(
        nameof(Decimals),
        typeof(int),
        typeof(SetpointBox),
        new PropertyMetadata(3, (d, _) => ((SetpointBox)d).OnValueChanged())
    );

    public static readonly DependencyProperty DefaultStepProperty = DependencyProperty.Register(
        nameof(DefaultStep),
        typeof(double),
        typeof(SetpointBox),
        new PropertyMetadata(0.1)
    );

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(SetpointBox),
        new PropertyMetadata(double.PositiveInfinity)
    );

    public static readonly DependencyProperty CommitCommandProperty = DependencyProperty.Register(
        nameof(CommitCommand),
        typeof(ICommand),
        typeof(SetpointBox)
    );

    private static readonly DependencyPropertyKey IsPendingKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsPending),
            typeof(bool),
            typeof(SetpointBox),
            new PropertyMetadata(false)
        );

    public static readonly DependencyProperty IsPendingProperty = IsPendingKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsInvalidKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsInvalid),
            typeof(bool),
            typeof(SetpointBox),
            new PropertyMetadata(false)
        );

    public static readonly DependencyProperty IsInvalidProperty = IsInvalidKey.DependencyProperty;

    private readonly DispatcherTimer _stepCommit = new() { Interval = StepCommitDelay };
    private readonly DispatcherTimer _hold = new() { Interval = HoldAfterCommit };
    private bool _settingText;

    public SetpointBox()
    {
        _stepCommit.Tick += (_, _) =>
        {
            _stepCommit.Stop();
            Commit();
        };
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            // Show whatever the instrument really has now (also covers a cancelled confirmation).
            if (!IsPending)
                ShowValue(Value);
        };
    }

    /// <summary>The instrument's current setpoint (bind one-way).</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Unit accepted as a typed suffix, e.g. "V" or "A".</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    public int Decimals
    {
        get => (int)GetValue(DecimalsProperty);
        set => SetValue(DecimalsProperty, value);
    }

    /// <summary>Step for ↑/↓ when the caret isn't on a specific digit.</summary>
    public double DefaultStep
    {
        get => (double)GetValue(DefaultStepProperty);
        set => SetValue(DefaultStepProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>Executed with the new value (a <see cref="double"/>) when the user applies.</summary>
    public ICommand? CommitCommand
    {
        get => (ICommand?)GetValue(CommitCommandProperty);
        set => SetValue(CommitCommandProperty, value);
    }

    public bool IsPending
    {
        get => (bool)GetValue(IsPendingProperty);
        private set => SetValue(IsPendingKey, value);
    }

    public bool IsInvalid
    {
        get => (bool)GetValue(IsInvalidProperty);
        private set => SetValue(IsInvalidKey, value);
    }

    private void OnValueChanged()
    {
        if (!IsPending && !_hold.IsEnabled)
            ShowValue(Value);
    }

    private string Format(double value) =>
        double.IsFinite(value)
            ? value.ToString("F" + Decimals, CultureInfo.InvariantCulture)
            : string.Empty;

    private void ShowValue(double value)
    {
        // Replacing Text drops the selection; if the whole value was selected (e.g. right after
        // Enter), keep it selected so typing again replaces it instead of inserting into it.
        var wasAllSelected =
            IsKeyboardFocused && (Text.Length == 0 || SelectionLength == Text.Length);
        _settingText = true;
        Text = Format(value);
        _settingText = false;
        if (wasAllSelected)
            SelectAll();
        IsPending = false;
        IsInvalid = false;
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (_settingText)
            return;
        IsPending = Text != Format(Value);
        IsInvalid = false;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // First click selects everything (WPF would otherwise drop a caret and deselect).
        if (!IsKeyboardFocusWithin)
        {
            Focus();
            SelectAll();
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        SelectAll();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _stepCommit.Stop();
        if (IsPending)
            Commit();
        else if (IsInvalid)
            ShowValue(Value);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                _stepCommit.Stop();
                Commit();
                SelectAll();
                return;
            case Key.Escape:
                e.Handled = true;
                _stepCommit.Stop();
                ShowValue(Value);
                Keyboard.ClearFocus();
                return;
            case Key.Up:
            case Key.Down:
                e.Handled = true;
                Step(e.Key == Key.Up ? 1 : -1);
                return;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        // Only while editing, so scrolling past a widget never changes a setpoint.
        if (IsKeyboardFocusWithin)
        {
            e.Handled = true;
            Step(Math.Sign(e.Delta));
            return;
        }
        base.OnMouseWheel(e);
    }

    private void Commit()
    {
        if (!EngineeringValue.TryParse(Text, Unit, out var value) || value < 0)
        {
            IsInvalid = true;
            return;
        }
        value = Math.Round(value, Decimals);
        ShowValue(value);
        _hold.Stop();
        _hold.Start();
        if (CommitCommand is { } command && command.CanExecute(value))
            command.Execute(value);
    }

    private void Step(int direction)
    {
        if (!EngineeringValue.TryParse(Text, Unit, out var current))
            current = Value;
        if (!double.IsFinite(current))
            return;

        var text = Text;
        var fromEnd = text.Length - CaretIndex;
        var step = SelectionLength == text.Length ? DefaultStep : StepAtCaret(text, CaretIndex);
        var next = Math.Clamp(Math.Round(current + direction * step, Decimals), 0, Maximum);

        _settingText = true;
        Text = Format(next);
        _settingText = false;
        IsPending = Text != Format(Value);
        IsInvalid = false;
        // Keep the caret on the same digit (counted from the right, so it survives 9.9 → 10.0).
        CaretIndex = Math.Clamp(Text.Length - fromEnd, 0, Text.Length);

        _stepCommit.Stop();
        _stepCommit.Start();
    }

    /// <summary>Weight of the digit just left of the caret: in "12.345" with the caret after 3 → 0.1.</summary>
    private double StepAtCaret(string text, int caret)
    {
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
            dot = text.Length;
        var i = caret - 1;
        if (i >= 0 && i < text.Length && text[i] == '.')
            i--; // caret right after the dot: use the units digit
        if (i < 0 || i >= text.Length || !char.IsAsciiDigit(text[i]))
            return DefaultStep;
        var exponent = i < dot ? dot - i - 1 : -(i - dot);
        return Math.Pow(10, exponent);
    }
}
