using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using PowerSupplyWidget.Agents;
using PowerSupplyWidget.App.Services;
using PowerSupplyWidget.App.ViewModels;
using PowerSupplyWidget.App.Views;
using PowerSupplyWidget.Core;
using PowerSupplyWidget.Drivers;
using PowerSupplyWidget.Drivers.Simulation;
using PowerSupplyWidget.Drivers.Visa;

namespace PowerSupplyWidget.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001",
    Justification = "Lives for the whole process; resources are released in Quit()."
)]
public partial class App : Application, IWidgetHost, IAgentHost
{
    private const double WidgetGap = 8;

    private readonly List<SupplyViewModel> _supplies = [];
    private readonly List<WidgetWindow> _widgets = [];
    private readonly List<WidgetWindow> _autoPlaced = [];
    private AppSettings _settings = new();
    private Mutex? _singleInstance;
    private TrayIcon? _tray;
    private VisaBus? _bus;
    private int _simulatedSupplies;
    private bool _fullAppRunning;
    private Task _scan = Task.CompletedTask;
    private IReadOnlyList<string> _scanProblems = [];
    private readonly CancellationTokenSource _agentPipe = new();
    private DateTime _lastErrorNotification = DateTime.MinValue;

    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A simulated instance touches no instruments, so it may run next to the real one.
        _simulatedSupplies = Program.ParseSimulateArg(e.Args);
        var isSimulation = _simulatedSupplies > 0;
        if (isSimulation)
            AppSettings.UseSimulationFolder();

        _singleInstance = new Mutex(
            true,
            @"Local\PowerSupplyWidget.SingleInstance" + (isSimulation ? ".Simulation" : ""),
            out var isFirst
        );
        if (!isFirst)
        {
            // Two instances would fight over the same instruments.
            MessageBox.Show(
                "Power Supply Widget is already running (see the notification area).",
                "Power Supply Widget"
            );
            Shutdown();
            return;
        }

        Directory.CreateDirectory(AppSettings.Folder);
        Trace.Listeners.Add(
            new TextWriterTraceListener(Path.Combine(AppSettings.Folder, "log.txt"))
            {
                TraceOutputOptions = TraceOptions.DateTime,
            }
        );
        Trace.AutoFlush = true;
        // Version comes from the release tag; the exe time identifies local builds.
        // (Assembly.Location is empty in a single-file exe, so use the process path.)
        var version = typeof(App)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        var build = File.GetLastWriteTime(Environment.ProcessPath ?? AppContext.BaseDirectory);
        Trace.TraceInformation(
            $"Started {DateTime.Now:O} (version {version}, build {build:yyyy-MM-dd HH:mm:ss})"
        );
        DispatcherUnhandledException += OnUnhandledException;
        _settings = AppSettings.Load();
        _settings.Save(); // materialize defaults so the file is discoverable and editable

        _tray = new TrayIcon(BuildTrayMenu());
        _tray.LeftClick += (_, _) => ToggleWidgets();
        _ = ScanAsync();

        var agents = new AgentCommands(this);
        _ = AgentPipe.ServeAsync(
            AgentPipe.Name(isSimulation),
            (tool, arguments, cancellation) =>
                Dispatcher
                    .InvokeAsync(() => agents.RunAsync(tool, arguments, cancellation))
                    .Task.Unwrap(),
            _agentPipe.Token
        );
    }

    bool IAgentHost.AgentAccess => _settings.AgentAccess;

    IReadOnlyList<SupplyViewModel> IAgentHost.Supplies => _supplies;

    IReadOnlyList<string> IAgentHost.ScanProblems => _scanProblems;

    Task IAgentHost.ScanCompleted => _scan;

    Task IAgentHost.RescanAsync() => ScanAsync();

    bool IAgentHost.IsWidgetVisible(ChannelViewModel channel) =>
        _widgets.Any(w => w.ViewModel == channel && w.IsVisible);

    void IAgentHost.SetWidgetVisible(ChannelViewModel channel, bool visible)
    {
        if (_widgets.Find(w => w.ViewModel == channel) is { } widget)
            SetWidgetVisible(widget, visible);
    }

    public void ShowAgentRequest(WidgetWindow widget)
    {
        if (!widget.IsVisible)
        {
            widget.ShowRestored();
            if (_autoPlaced.Contains(widget))
                ArrangeAutoPlaced();
        }
        _tray?.ShowNotification(
            "An agent asks to raise OVP",
            $"{widget.ViewModel.Title}: confirm or cancel in the widget."
        );
    }

    private ContextMenu BuildTrayMenu()
    {
        MenuItem Item(string header, Action onClick)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => onClick();
            return item;
        }

        var menu = new ContextMenu();
        // Channel list with show/hide check marks, rebuilt each time the menu opens.
        menu.Opened += (_, _) => RefreshChannelItems(menu);
        menu.Items.Add(Item("Show / hide widgets", ToggleWidgets));
        menu.Items.Add(Item("Rescan instruments", () => _ = ScanAsync()));
        menu.Items.Add(Item("Open full control app…", OpenFullApp));
        menu.Items.Add(Item("Edit settings…", OpenSettingsFile));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", Quit));
        return menu;
    }

    /// <summary>Joins a scan already in progress: two at once would add every supply twice.</summary>
    private Task ScanAsync() => _scan.IsCompleted ? _scan = RunScanAsync() : _scan;

    private async Task RunScanAsync()
    {
        CloseAllWidgets();
        _tray?.SetToolTip("Power Supply Widget — scanning…");

        var settings = _settings;
        var simulated = _simulatedSupplies;
        var (supplies, problems) = await Task.Run(() => Discover(settings, simulated));

        _scanProblems = problems;

        var policy = new OvpPolicy(settings.OvpMargin);
        var ramp = new RampSettings(
            settings.RampStepVolts,
            TimeSpan.FromMilliseconds(Math.Max(settings.RampDwellMs, 0))
        );
        foreach (var supply in supplies)
        {
            var controller = new PowerSupplyController(
                supply,
                TimeSpan.FromMilliseconds(Math.Max(settings.PollIntervalMs, 50))
            );
            var vm = new SupplyViewModel(
                controller,
                policy,
                settings.RampStepBySupply.TryGetValue(supply.Identity.Key, out var step)
                    ? ramp with
                    {
                        StepVolts = step,
                    }
                    : ramp,
                settings.ChartSamples,
                supply is SimulatedPowerSupply,
                r => SaveRampChoice(supply.Identity.Key, r.StepVolts)
            );
            vm.StateChanged += (_, _) => _tray?.SetActive(_supplies.Any(s => s.AnyOutputOn));
            _supplies.Add(vm);
            foreach (var channel in vm.Channels)
            {
                if (ShowWidget(channel) is { } window)
                {
                    _autoPlaced.Add(window);
                    // Re-stack if a widget's size ever changes, so neighbours never overlap.
                    window.SizeChanged += (_, _) => ArrangeAutoPlaced();
                }
            }
            vm.Start();
            if (settings.DefaultFuseMode)
                _ = vm.ApplyDefaultFuseModeAsync();
        }
        ArrangeAutoPlaced();

        if (_supplies.Count == 0)
        {
            _tray?.SetToolTip("Power Supply Widget — no supplies found");
            _tray?.ShowNotification(
                "No power supply found",
                problems.Count > 0
                    ? string.Join("\n", problems.Take(3))
                    : $"Scanned: {string.Join(", ", settings.Resources)}"
            );
        }
        else
        {
            _tray?.SetToolTip(
                "Power Supply Widget — "
                    + string.Join(", ", _supplies.Select(s => s.Supply.Identity.Model))
            );
        }
    }

    private (List<IPowerSupply> Supplies, IReadOnlyList<string> Problems) Discover(
        AppSettings settings,
        int simulated
    )
    {
        var supplies = new List<IPowerSupply>();
        for (var i = 1; i <= simulated; i++)
            supplies.Add(new SimulatedPowerSupply($"SIM{i:0000}"));
        if (simulated > 0)
            return (supplies, []);

        try
        {
            _bus ??= new VisaBus();
            var discovery = new InstrumentDiscovery(
                _bus,
                KnownDrivers.Create(settings.PowerLineHz)
            );
            var result = discovery.Discover(settings.Resources, TimeSpan.FromSeconds(2));
            supplies.AddRange(result.Supplies);
            return (supplies, result.Problems);
        }
        catch (Exception ex)
        {
            return (supplies, [ex.Message]);
        }
    }

    /// <returns>The window if it has no remembered position and still needs placing.</returns>
    private WidgetWindow? ShowWidget(ChannelViewModel channel)
    {
        var window = new WidgetWindow(channel, this) { Left = -32000 };
        _widgets.Add(window);
        window.Show();

        // Shown once even when hidden, so it has a size for placement; then hidden right away.
        if (_settings.HiddenWidgets.Contains(channel.Key))
            window.Hide();

        if (
            _settings.WidgetPositions.TryGetValue(channel.Key, out var saved)
            && IsOnScreen(saved.Left, saved.Top)
        )
        {
            window.Left = saved.Left;
            window.Top = saved.Top;
            return null;
        }
        return window;
    }

    /// <summary>Tagged so they can be told apart from the fixed menu items.</summary>
    private const string ChannelItemTag = "channel";

    private void RefreshChannelItems(ContextMenu menu)
    {
        foreach (
            var old in menu
                .Items.OfType<Control>()
                .Where(i => Equals(i.Tag, ChannelItemTag))
                .ToList()
        )
            menu.Items.Remove(old);

        var index = 0;
        if (_widgets.Count == 0)
        {
            menu.Items.Insert(
                index++,
                new MenuItem
                {
                    Header = "No power supplies found",
                    IsEnabled = false,
                    Tag = ChannelItemTag,
                }
            );
        }
        foreach (var widget in _widgets)
        {
            var item = new MenuItem
            {
                Header = widget.ViewModel.Title,
                IsCheckable = true,
                IsChecked = widget.IsVisible, // so ticking brings a minimized one back
                StaysOpenOnClick = true, // tick several in one go
                ToolTip = widget.ViewModel.ToolTip,
                Tag = ChannelItemTag,
            };
            var target = widget;
            // Checked/Unchecked (not Click) so keyboard and accessibility tools work too.
            item.Checked += (_, _) => SetWidgetVisible(target, true);
            item.Unchecked += (_, _) => SetWidgetVisible(target, false);
            menu.Items.Insert(index++, item);
        }
        menu.Items.Insert(index, new Separator { Tag = ChannelItemTag });
    }

    public void SetWidgetVisible(WidgetWindow widget, bool visible)
    {
        var key = widget.ViewModel.Key;
        if (visible)
        {
            _settings.HiddenWidgets.Remove(key);
            widget.ShowRestored();
            if (_autoPlaced.Contains(widget))
                ArrangeAutoPlaced();
        }
        else
        {
            if (!_settings.HiddenWidgets.Contains(key))
                _settings.HiddenWidgets.Add(key);
            widget.Hide();
        }
        _settings.Save();
    }

    /// <summary>
    /// Default placement for widgets without a remembered position: columns anchored to the
    /// bottom-right of the primary work area, adding columns leftward. Slots covered by a widget
    /// the user has placed are skipped. Within a column, widgets go top-to-bottom in channel order.
    /// </summary>
    private void ArrangeAutoPlaced()
    {
        var windows = _autoPlaced.Where(w => w.IsVisible).ToList();
        if (windows.Count == 0)
            return;

        var area = SystemParameters.WorkArea;
        var w = windows.Max(x => x.ActualWidth) + WidgetGap;
        var h = windows.Max(x => x.ActualHeight) + WidgetGap;
        var rows = Math.Max(1, (int)((area.Height - WidgetGap) / h));
        var occupied = _widgets
            .Except(_autoPlaced)
            // A minimized widget keeps its spot; one hidden from the menu doesn't.
            .Where(x => x.IsVisible || !_settings.HiddenWidgets.Contains(x.ViewModel.Key))
            .Select(x => x.RestoreBounds)
            .ToList();

        var next = 0;
        for (var column = 0; next < windows.Count && (column + 1) * w <= area.Width; column++)
        {
            // Free slots in this column, bottom-up, then the needed ones re-sorted top-down.
            var slots = Enumerable
                .Range(0, rows)
                .Select(row => new Rect(
                    area.Right - (column + 1) * w,
                    area.Bottom - (row + 1) * h,
                    w - WidgetGap,
                    h - WidgetGap
                ))
                .Where(slot => !occupied.Any(o => o.IntersectsWith(slot)))
                .Take(windows.Count - next)
                .OrderBy(slot => slot.Top);
            foreach (var slot in slots)
            {
                windows[next].Left = slot.Left;
                windows[next].Top = slot.Top;
                next++;
            }
        }
    }

    private static bool IsOnScreen(double left, double top) =>
        left >= SystemParameters.VirtualScreenLeft - 50
        && top >= SystemParameters.VirtualScreenTop - 10
        && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50
        && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;

    private void SaveRampChoice(string supplyKey, double stepVolts)
    {
        _settings.RampStepBySupply[supplyKey] = stepVolts;
        _settings.Save();
    }

    public void SavePosition(string key, Point position)
    {
        // The user placed it: from now on it stays where they put it.
        _autoPlaced.RemoveAll(w => w.ViewModel.Key == key);
        _settings.WidgetPositions[key] = new WidgetPosition(position.X, position.Y);
        _settings.Save();
    }

    /// <summary>
    /// Tray left-click: brings back minimized widgets, or, when none are missing, temporarily
    /// hides them all. Does not change the remembered per-channel choices.
    /// </summary>
    private void ToggleWidgets()
    {
        var chosen = _widgets
            .Where(w => !_settings.HiddenWidgets.Contains(w.ViewModel.Key))
            .ToList();
        if (chosen.All(w => w.IsVisible))
        {
            foreach (var widget in _widgets)
                widget.Hide();
            return;
        }
        foreach (var widget in chosen)
            widget.ShowRestored();
        ArrangeAutoPlaced();
    }

    /// <summary>
    /// Launches the full-featured app. Polling pauses and the instruments return to local while it
    /// runs, so the two programs never talk to the bus at the same time.
    /// </summary>
    public void OpenFullApp()
    {
        if (_fullAppRunning)
            return;

        var path = _settings.FullAppPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            var dialog = new OpenFileDialog
            {
                Title = "Locate the full power supply control app",
                Filter = "Programs (*.exe)|*.exe",
            };
            if (dialog.ShowDialog() != true)
                return;
            path = _settings.FullAppPath = dialog.FileName;
            _settings.Save();
        }

        _ = RunFullAppAsync(path);
    }

    private async Task RunFullAppAsync(string path)
    {
        _fullAppRunning = true;
        try
        {
            await Task.WhenAll(_supplies.Select(s => s.Controller.PauseAsync()));
            using var process = Process.Start(
                new ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path),
                }
            );
            if (process is not null)
                await process.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            _tray?.ShowNotification("Could not start full app", ex.Message);
        }
        finally
        {
            _fullAppRunning = false;
            foreach (var supply in _supplies)
                _ = supply.Controller.ResumeAsync();
        }
    }

    private void OpenSettingsFile()
    {
        _settings.Save();
        Process.Start(new ProcessStartInfo(AppSettings.FilePath) { UseShellExecute = true });
        // CloseAllWidgets() re-reads the file, so edits apply on the next scan.
        _tray?.ShowNotification("Settings", "Changes take effect after \"Rescan instruments\".");
    }

    private void CloseAllWidgets()
    {
        var wasExiting = IsExiting;
        IsExiting = true; // let windows actually close
        foreach (var widget in _widgets)
            widget.Close();
        IsExiting = wasExiting;
        _widgets.Clear();
        _autoPlaced.Clear();

        foreach (var supply in _supplies)
            supply.Dispose();
        _supplies.Clear();
        _tray?.SetActive(false);

        // Settings may have been edited; pick up changes on rescan.
        _settings = AppSettings.Load();
    }

    public void Quit()
    {
        IsExiting = true;
        _agentPipe.Cancel();
        CloseAllWidgets();
        _tray?.Dispose();
        _tray = null;
        _bus?.Dispose();
        _bus = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!IsExiting)
            Quit();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Trace.TraceError(e.Exception.ToString());
        e.Handled = true;
        // A failure inside rendering repeats every frame; don't flood the notification queue.
        if (DateTime.UtcNow - _lastErrorNotification > TimeSpan.FromSeconds(30))
        {
            _lastErrorNotification = DateTime.UtcNow;
            _tray?.ShowNotification("Unexpected error (see log.txt)", e.Exception.Message);
        }
    }
}
