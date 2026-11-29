using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using PowerSupplyWidget.App.Interop;
using Forms = System.Windows.Forms;

namespace PowerSupplyWidget.App.Services;

/// <summary>
/// Notification-area icon. The icon itself is a WinForms NotifyIcon (WPF has none), but the menu
/// is a WPF ContextMenu so it picks up the Fluent theme like the rest of the app.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon = new();
    private readonly ContextMenu _menu;
    private readonly Window _menuHost;
    private Icon? _current;
    private bool? _currentActive;

    public TrayIcon(ContextMenu menu)
    {
        _menu = menu;
        // A context menu only closes on outside clicks if our process owns the foreground window.
        _menuHost = new Window
        {
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            Width = 0,
            Height = 0,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
        };
        _menu.Closed += (_, _) => _menuHost.Hide();

        _icon.Text = "Power Supply Widget";
        _icon.MouseUp += OnMouseUp;
        SetActive(false);
        _icon.Visible = true;
    }

    public event EventHandler? LeftClick;

    public void SetToolTip(string text) =>
        // NotifyIcon tooltips are limited to 127 characters.
        _icon.Text = text.Length > 127 ? text[..127] : text;

    /// <summary>Shows a dot on the icon while any output is on.</summary>
    public void SetActive(bool anyOutputOn)
    {
        if (_currentActive == anyOutputOn)
            return;
        _currentActive = anyOutputOn;
        var previous = _current;
        _current = RenderIcon(anyOutputOn);
        _icon.Icon = _current;
        if (previous is not null)
        {
            NativeMethods.DestroyIcon(previous.Handle);
            previous.Dispose();
        }
    }

    public void ShowNotification(string title, string text) =>
        _icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.Info);

    private void OnMouseUp(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            LeftClick?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Button == Forms.MouseButtons.Right)
        {
            _menuHost.Show();
            NativeMethods.SetForegroundWindow(new WindowInteropHelper(_menuHost).Handle);
            _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _menu.IsOpen = true;
        }
    }

    private static Icon RenderIcon(bool active)
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var foreground = IsTaskbarLight() ? Color.FromArgb(28, 28, 28) : Color.White;
            using var font = new Font("Segoe Fluent Icons", 20, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(foreground);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };
            g.DrawString("", font, brush, new RectangleF(0, 1, size, size), format); // lightning bolt
            if (active)
            {
                using var dot = new SolidBrush(Color.FromArgb(108, 203, 95));
                g.FillEllipse(dot, size - 13, size - 13, 12, 12);
            }
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static bool IsTaskbarLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"
        );
        return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        if (_current is not null)
        {
            NativeMethods.DestroyIcon(_current.Handle);
            _current.Dispose();
        }
        _menuHost.Close();
    }
}
