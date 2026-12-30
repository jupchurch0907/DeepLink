using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GeminiDesktop.Host;
using GeminiDesktop.Models;
using Color = System.Windows.Media.Color;

namespace GeminiDesktop.Overlay;

public partial class ControlPanelWindow : Window
{
    private readonly SessionController _controller;
    private readonly ObservableCollection<ActionLogEntry> _logs = new();
    private bool _suppressSelectionEvent;
    private bool _allowRealClose;

    public ControlPanelWindow(SessionController controller)
    {
        InitializeComponent();
        _controller = controller;
        ActionLogList.ItemsSource = _logs;

        _controller.StateChanged += OnControllerStateChanged;
        _controller.ActionLogged += OnControllerActionLogged;
        _controller.MonitorSelectionChanged += OnControllerMonitorChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;

        RefreshMonitors();
        SyncSettingsFromController();
        UpdateStateUi(_controller.State, _controller.GetCurrentMonitor());
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _controller.StateChanged -= OnControllerStateChanged;
        _controller.ActionLogged -= OnControllerActionLogged;
        _controller.MonitorSelectionChanged -= OnControllerMonitorChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        base.OnClosing(e);
    }

    private void RefreshMonitors()
    {
        _suppressSelectionEvent = true;
        try
        {
            var monitors = _controller.ListMonitors();
            MonitorCombo.ItemsSource = monitors;
            MonitorCombo.DisplayMemberPath = nameof(MonitorInfoDto.Label);
            MonitorCombo.SelectedItem = monitors.FirstOrDefault(m => m.IsSelected) ?? monitors.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionEvent = false;
        }
    }

    private void SyncSettingsFromController()
    {
        _suppressSelectionEvent = true;
        try
        {
            CustomCursorCheck.IsChecked = _controller.ShowCustomCursor;
            SmoothGlideCheck.IsChecked = _controller.SmoothCursorGlide;
            NativeOcrCheck.IsChecked = _controller.EnableNativeOcr;
            MouseTakeoverCheck.IsChecked = _controller.YieldOnMouseMove;
            ReadOnlyObserverCheck.IsChecked = _controller.ReadOnlyObserverMode;
            LockMonitorCheck.IsChecked = _controller.RestrictToFramedMonitor;
            HardEscLockCheck.IsChecked = _controller.RequireManualResumeAfterEsc;

            StandardProfileRadio.IsChecked = _controller.SpeedProfile == SpeedProfile.Standard;
            HyperdriveProfileRadio.IsChecked = _controller.SpeedProfile == SpeedProfile.Hyperdrive;

            SpeedProfileHint.Text = _controller.SpeedProfile == SpeedProfile.Hyperdrive
                ? "Hyperdrive active · 18ms micro-glides, 12ms pacing, 1280px"
                : "Standard active · adaptive glides, fast settle, 1280px";
        }
        finally
        {
            _suppressSelectionEvent = false;
        }
    }

    private void OnControllerSettingsChanged()
    {
        Dispatcher.BeginInvoke(SyncSettingsFromController);
    }

    private void OnControllerStateChanged(SessionState state, MonitorInfoDto monitor)
    {
        Dispatcher.BeginInvoke(() => UpdateStateUi(state, monitor));
    }

    private void OnControllerMonitorChanged(int monitorIndex)
    {
        Dispatcher.BeginInvoke(RefreshMonitors);
    }

    private void OnControllerActionLogged(ActionLogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _logs.Add(entry);
            while (_logs.Count > 250) _logs.RemoveAt(0);
            UpdateActionCountLabel();
            if (_logs.Count > 0)
                ActionLogList.ScrollIntoView(_logs[^1]);
        });
    }

    private void UpdateActionCountLabel()
    {
        ActionCountText.Text = _logs.Count == 1 ? " · 1 event" : $" · {_logs.Count} events";
    }

    private void UpdateStateUi(SessionState state, MonitorInfoDto monitor)
    {
        switch (state)
        {
            case SessionState.Active:
                if (_controller.ReadOnlyObserverMode)
                {
                    StatusBadge.Background = new SolidColorBrush(Color.FromRgb(13, 45, 52));
                    StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(45, 212, 191));
                    StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(45, 212, 191));
                    StatusBadgeText.Text = $"Observer · Mon {monitor.Index}";
                }
                else
                {
                    StatusBadge.Background = new SolidColorBrush(Color.FromRgb(14, 42, 71));
                    StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    StatusBadgeText.Text = $"Active ({_controller.SpeedProfile}) · Mon {monitor.Index}";
                }
                SetResumeBannerState(canResume: false, isEscLock: false);
                break;

            case SessionState.PausedForUser:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(69, 39, 9));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                StatusBadgeText.Text = $"Paused · Your Turn (Mon {monitor.Index})";
                SetResumeBannerState(canResume: true, isEscLock: false);
                break;

            case SessionState.AbortedByEsc:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(69, 10, 10));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                StatusBadgeText.Text = "Stopped by ESC";
                SetResumeBannerState(canResume: true, isEscLock: true);
                break;

            default:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(22, 32, 51));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(46, 63, 95));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                StatusBadgeText.Text = "Idle · Ready";
                SetResumeBannerState(canResume: false, isEscLock: false);
                break;
        }
    }

    private void SetResumeBannerState(bool canResume, bool isEscLock)
    {
        ResumeBtn.IsEnabled = canResume;
        if (canResume)
        {
            ResumeBtn.Content = isEscLock ? "Clear ESC & Resume" : "Resume Control";
            ResumeBtn.Background = new SolidColorBrush(isEscLock ? Color.FromRgb(153, 27, 27) : Color.FromRgb(180, 83, 9));
            ResumeBtn.BorderBrush = new SolidColorBrush(isEscLock ? Color.FromRgb(248, 113, 113) : Color.FromRgb(251, 191, 36));
            ResumeBtn.Foreground = System.Windows.Media.Brushes.White;
            HardwareControlBanner.BorderBrush = new SolidColorBrush(isEscLock ? Color.FromRgb(239, 68, 68) : Color.FromRgb(251, 191, 36));
            HardwareBannerHint.Text = isEscLock
                ? "Automation halted by ESC — click to clear lock"
                : "Paused in Your Turn mode — click when ready to hand back";
        }
        else
        {
            ResumeBtn.Content = "Resume Control";
            ResumeBtn.Background = new SolidColorBrush(Color.FromRgb(27, 37, 59));
            ResumeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(45, 59, 89));
            ResumeBtn.Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            HardwareControlBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(31, 43, 68));
            HardwareBannerHint.Text = "Instant takeover (no UI click needed)";
        }
    }

    private void MonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvent) return;
        if (MonitorCombo.SelectedItem is MonitorInfoDto mon)
        {
            _controller.SetTargetMonitor(mon.Index);
        }
    }

    private void SpeedProfileRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressSelectionEvent) return;
        if (HyperdriveProfileRadio.IsChecked == true)
            _controller.SpeedProfile = SpeedProfile.Hyperdrive;
        else if (StandardProfileRadio.IsChecked == true)
            _controller.SpeedProfile = SpeedProfile.Standard;
    }

    private void RefreshMonitorsBtn_Click(object sender, RoutedEventArgs e) => RefreshMonitors();

    private async void TestFrameBtn_Click(object sender, RoutedEventArgs e)
    {
        TestFrameBtn.IsEnabled = false;
        try
        {
            await _controller.PreviewFrameAsync(2600);
        }
        finally
        {
            TestFrameBtn.IsEnabled = true;
        }
    }

    private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressSelectionEvent) return;
        _controller.ShowCustomCursor = CustomCursorCheck.IsChecked == true;
        _controller.SmoothCursorGlide = SmoothGlideCheck.IsChecked == true;
        _controller.EnableNativeOcr = NativeOcrCheck.IsChecked == true;
        _controller.YieldOnMouseMove = MouseTakeoverCheck.IsChecked == true;
        _controller.ReadOnlyObserverMode = ReadOnlyObserverCheck.IsChecked == true;
        _controller.RestrictToFramedMonitor = LockMonitorCheck.IsChecked == true;
        _controller.RequireManualResumeAfterEsc = HardEscLockCheck.IsChecked == true;
    }

    private void ResumeBtn_Click(object sender, RoutedEventArgs e) => _controller.ResumeUserControl("Control Panel");

    private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
        UpdateActionCountLabel();
    }
}
