using System.Drawing;
using System.Drawing.Drawing2D;
using GeminiDesktop.Models;
using GeminiDesktop.Overlay;
using WinForms = System.Windows.Forms;
using Wpf = System.Windows;

namespace GeminiDesktop.Host;

public sealed class TrayHostApp : IDisposable
{
    private readonly FrameOverlayWindow _overlay;
    private readonly SessionController _controller;
    private readonly ControlPanelWindow _controlPanel;
    private readonly NamedPipeServer _pipeServer;
    private readonly WinForms.NotifyIcon _trayIcon;
    private readonly Icon _appIcon;

    public TrayHostApp(bool startMinimizedToTray)
    {
        _overlay = new FrameOverlayWindow();
        _controller = new SessionController(_overlay);
        _controlPanel = new ControlPanelWindow(_controller);
        _pipeServer = new NamedPipeServer(_controller);

        _appIcon = CreateGeminiTrayIcon();
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "DeepLink — Windows Computer Use (Idle)",
            Visible = true,
            ContextMenuStrip = BuildContextMenu()
        };
        _trayIcon.DoubleClick += (_, _) => ShowControlPanel();

        _controller.StateChanged += OnStateChanged;
        _controller.ShowControlPanelRequested += ShowControlPanel;

        _pipeServer.Start();

        if (!startMinimizedToTray)
        {
            ShowControlPanel();
        }
    }

    private WinForms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new WinForms.ContextMenuStrip();

        var openItem = new WinForms.ToolStripMenuItem("Open Control Panel", null, (_, _) => ShowControlPanel())
        {
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        menu.Items.Add(openItem);

        var monitorMenu = new WinForms.ToolStripMenuItem("Target Monitor");
        monitorMenu.DropDownOpening += (_, _) =>
        {
            monitorMenu.DropDownItems.Clear();
            foreach (var mon in _controller.ListMonitors())
            {
                int idx = mon.Index;
                var item = new WinForms.ToolStripMenuItem(mon.Label, null, (_, _) => _controller.SetTargetMonitor(idx))
                {
                    Checked = mon.IsSelected
                };
                monitorMenu.DropDownItems.Add(item);
            }
        };
        menu.Items.Add(monitorMenu);

        var speedMenu = new WinForms.ToolStripMenuItem("Speed Profile");
        var balItem = new WinForms.ToolStripMenuItem("Balanced (smooth visual)", null, (_, _) => _controller.SpeedProfile = SpeedProfile.Balanced);
        var turboItem = new WinForms.ToolStripMenuItem("Turbo (fast & crisp)", null, (_, _) => _controller.SpeedProfile = SpeedProfile.Turbo);
        var hyperItem = new WinForms.ToolStripMenuItem("Hyper (Max native speed)", null, (_, _) => _controller.SpeedProfile = SpeedProfile.Hyper);
        speedMenu.DropDownItems.AddRange(new WinForms.ToolStripItem[] { balItem, turboItem, hyperItem });
        speedMenu.DropDownOpening += (_, _) =>
        {
            balItem.Checked = _controller.SpeedProfile == SpeedProfile.Balanced;
            turboItem.Checked = _controller.SpeedProfile == SpeedProfile.Turbo;
            hyperItem.Checked = _controller.SpeedProfile == SpeedProfile.Hyper;
        };
        menu.Items.Add(speedMenu);

        menu.Items.Add(new WinForms.ToolStripMenuItem("Preview Monitor Frame", null, async (_, _) => await _controller.PreviewFrameAsync(2600)));
        menu.Items.Add(new WinForms.ToolStripMenuItem("Preview All Monitors", null, async (_, _) => await _controller.PreviewAllMonitorsAsync(2600)));

        var mouseTakeoverItem = new WinForms.ToolStripMenuItem("Yield on Physical Mouse Move") { CheckOnClick = true, Checked = _controller.YieldOnMouseMove };
        mouseTakeoverItem.Click += (_, _) => _controller.YieldOnMouseMove = mouseTakeoverItem.Checked;

        var observerItem = new WinForms.ToolStripMenuItem("Read-Only Observer Mode") { CheckOnClick = true, Checked = _controller.ReadOnlyObserverMode };
        observerItem.Click += (_, _) => _controller.ReadOnlyObserverMode = observerItem.Checked;

        menu.Opening += (_, _) =>
        {
            mouseTakeoverItem.Checked = _controller.YieldOnMouseMove;
            observerItem.Checked = _controller.ReadOnlyObserverMode;
        };
        menu.Items.Add(mouseTakeoverItem);
        menu.Items.Add(observerItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(new WinForms.ToolStripMenuItem("Emergency Stop (ESC)", null, (_, _) => _controller.TriggerEmergencyStop("System Tray")));
        menu.Items.Add(new WinForms.ToolStripMenuItem("Resume / Clear ESC Lock", null, (_, _) => _controller.ResumeUserControl("System Tray")));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(new WinForms.ToolStripMenuItem("Quit DeepLink", null, (_, _) => ShutdownApp()));

        return menu;
    }

    private void OnStateChanged(SessionState state, MonitorInfoDto mon)
    {
        string tip = state switch
        {
            SessionState.Active => _controller.ReadOnlyObserverMode
                ? $"DeepLink — OBSERVER (Monitor {mon.Index}) · Read-Only"
                : $"DeepLink — ACTIVE ({_controller.SpeedProfile}, Mon {mon.Index})",
            SessionState.PausedForUser => $"DeepLink — PAUSED (Monitor {mon.Index}) · Your Turn",
            SessionState.AbortedByEsc => "DeepLink — Stopped by ESC",
            _ => "DeepLink — Ready (Idle)"
        };
        if (tip.Length > 63) tip = tip[..63];
        try { _trayIcon.Text = tip; } catch { }
    }

    public void ShowControlPanel()
    {
        Wpf.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!_controlPanel.IsVisible)
                _controlPanel.Show();
            if (_controlPanel.WindowState == Wpf.WindowState.Minimized)
                _controlPanel.WindowState = Wpf.WindowState.Normal;
            _controlPanel.Activate();
        });
    }

    private void ShutdownApp()
    {
        Wpf.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Dispose();
            Wpf.Application.Current?.Shutdown();
        });
    }

    private static Icon CreateGeminiTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new LinearGradientBrush(
                new Rectangle(2, 2, 28, 28),
                Color.FromArgb(255, 15, 23, 42),
                Color.FromArgb(255, 30, 41, 59),
                45f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);

            using var borderPen = new Pen(Color.FromArgb(255, 56, 189, 248), 2f);
            g.DrawEllipse(borderPen, 2, 2, 28, 28);

            var pts = new PointF[]
            {
                new(16, 6), new(18.8f, 13.2f),
                new(26, 16), new(18.8f, 18.8f),
                new(16, 26), new(13.2f, 18.8f),
                new(6, 16), new(13.2f, 13.2f)
            };
            using var starBrush = new LinearGradientBrush(
                new Rectangle(6, 6, 20, 20),
                Color.FromArgb(255, 96, 165, 250),
                Color.FromArgb(255, 168, 85, 247),
                45f);
            g.FillPolygon(starBrush, pts);
        }

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        _controller.StateChanged -= OnStateChanged;
        _controller.ShowControlPanelRequested -= ShowControlPanel;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _appIcon.Dispose();
        _pipeServer.Dispose();
        _controller.Dispose();
        try { _controlPanel.ForceClose(); } catch { }
        try { _overlay.Close(); } catch { }
    }
}
