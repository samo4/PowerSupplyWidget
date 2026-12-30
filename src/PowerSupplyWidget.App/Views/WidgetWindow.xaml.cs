using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PowerSupplyWidget.App.Interop;
using PowerSupplyWidget.App.ViewModels;

namespace PowerSupplyWidget.App.Views;

/// <summary>What a widget needs from the application shell.</summary>
public interface IWidgetHost
{
    bool IsExiting { get; }

    void OpenFullApp();

    void Quit();

    void SavePosition(string key, Point position);

    /// <summary>Shows or hides a widget and remembers the choice for the next start.</summary>
    void SetWidgetVisible(WidgetWindow widget, bool visible);

    /// <summary>Brings up a widget in which an agent waits for the user's confirmation.</summary>
    void ShowAgentRequest(WidgetWindow widget);
}

public partial class WidgetWindow : Window
{
    private const double SnapDistance = 16;

    private readonly IWidgetHost _host;

    public WidgetWindow(ChannelViewModel viewModel, IWidgetHost host)
    {
        InitializeComponent();
        DataContext = ViewModel = viewModel;
        _host = host;
        ContextMenu = (ContextMenu)Resources["WidgetMenu"];
        viewModel.PropertyChanged += (_, e) =>
        {
            // Put focus on Cancel: Enter then can't confirm by accident, Esc still cancels.
            if (e.PropertyName == nameof(ChannelViewModel.IsConfirming) && viewModel.IsConfirming)
            {
                if (viewModel.IsAgentConfirmation)
                {
                    // Make it visible, but don't take the keyboard from whatever the user is doing.
                    _host.ShowAgentRequest(this);
                }
                else
                {
                    Activate();
                    Dispatcher.BeginInvoke(() => CancelConfirmButton.Focus());
                }
            }
            if (e.PropertyName == nameof(ChannelViewModel.IsEditingOvp) && viewModel.IsEditingOvp)
            {
                Activate();
                Dispatcher.BeginInvoke(() => OvpBox.Focus());
            }
            if (
                e.PropertyName
                is nameof(ChannelViewModel.IsOutputOn)
                    or nameof(ChannelViewModel.IsTripped)
            )
            {
                UpdateStatusRail();
            }
        };
    }

    public ChannelViewModel ViewModel { get; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        // A tool window: no taskbar button and no Alt+Tab entry. The tray icon stands for the app.
        var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle);
        ex = (ex | NativeMethods.WsExToolWindow) & ~(nint)NativeMethods.WsExAppWindow;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, ex);

        var corner = NativeMethods.DwmwcpRound;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DwmwaWindowCornerPreference,
            ref corner,
            sizeof(int)
        );
        UpdateStatusRail();
    }

    /// <summary>
    /// Minimizes to the tray icon. Unlike hiding it from the menu, this is not remembered.
    /// </summary>
    public void Minimize() => Hide();

    /// <summary>Shows the widget, also when it was hidden or minimized.</summary>
    public void ShowRestored()
    {
        Show();
        WindowState = WindowState.Normal;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // Minimized by the shell: without a taskbar button, Windows would leave a title bar stub
        // in the bottom-left corner of the desktop.
        if (WindowState == WindowState.Minimized)
        {
            Minimize();
            WindowState = WindowState.Normal;
        }
    }

    /// <summary>
    /// The status rail on the left edge carries the output state: hidden = off, green = on,
    /// red = protection tripped. Uses the theme's status colours, so it suits light and dark.
    /// </summary>
    private void UpdateStatusRail()
    {
        var brushKey =
            ViewModel.IsTripped ? "SystemFillColorCriticalBrush"
            : ViewModel.IsOutputOn ? "SystemFillColorSuccessBrush"
            : null;
        StatusRail.Background = (brushKey is null ? null : TryFindResource(brushKey) as Brush)
            ?? Brushes.Transparent;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled)
            return;
        Keyboard.ClearFocus();
        DragMove();
        SnapToWorkArea();
        _host.SavePosition(ViewModel.Key, new Point(Left, Top));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_host.IsExiting)
        {
            // Alt+F4 hides; the tray icon brings it back.
            e.Cancel = true;
            _host.SetWidgetVisible(this, false);
        }
    }

    /// <summary>Pulls the widget flush against a screen edge when dropped close to it.</summary>
    private void SnapToWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
            return;

        var fromDevice = target.TransformFromDevice;
        var topLeft = fromDevice.Transform(new Point(info.Work.Left, info.Work.Top));
        var bottomRight = fromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom));

        if (Math.Abs(Left - topLeft.X) < SnapDistance)
            Left = topLeft.X;
        if (Math.Abs(Left + ActualWidth - bottomRight.X) < SnapDistance)
            Left = bottomRight.X - ActualWidth;
        if (Math.Abs(Top - topLeft.Y) < SnapDistance)
            Top = topLeft.Y;
        if (Math.Abs(Top + ActualHeight - bottomRight.Y) < SnapDistance)
            Top = bottomRight.Y - ActualHeight;
    }

    private void OnMenuButton(object sender, RoutedEventArgs e)
    {
        ContextMenu.PlacementTarget = (UIElement)sender;
        ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ContextMenu.DataContext = ViewModel;
        ContextMenu.IsOpen = true;
    }

    private void OnOpenFullApp(object sender, RoutedEventArgs e) => _host.OpenFullApp();

    private void OnMinimize(object sender, RoutedEventArgs e) => Minimize();

    private void OnHide(object sender, RoutedEventArgs e) => _host.SetWidgetVisible(this, false);

    private void OnExit(object sender, RoutedEventArgs e) => _host.Quit();
}
