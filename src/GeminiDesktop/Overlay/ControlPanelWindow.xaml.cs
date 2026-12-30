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

            string tag = _controller.SpeedProfile.ToString();
            foreach (ComboBoxItem item in SpeedProfileCombo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    SpeedProfileCombo.SelectedItem = item;
                    break;
                }
            }

            SpeedProfileHint.Text = _controller.SpeedProfile switch
            {
                SpeedProfile.Hyper => "16ms micro-glide, 12ms batch pacing, crisp 1280px",
                SpeedProfile.Turbo => "32ms brisk glide, fast settle, crisp 1280px",
                _ => "60ms smooth glide, full visual cues, crisp 1280px"
            };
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
            if (_logs.Count > 0)
                ActionLogList.ScrollIntoView(_logs[^1]);
        });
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
                    StatusBadgeText.Text = $"Observer · Monitor {monitor.Index}";
                }
                else
                {
                    StatusBadge.Background = new SolidColorBrush(Color.FromRgb(14, 42, 71));
                    StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    StatusBadgeText.Text = $"Active ({_controller.SpeedProfile}) · Mon {monitor.Index}";
                }
                break;

            case SessionState.PausedForUser:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(69, 39, 9));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                StatusBadgeText.Text = $"Paused · Your Turn (Mon {monitor.Index})";
                break;

            case SessionState.AbortedByEsc:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(69, 10, 10));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                StatusBadgeText.Text = "Stopped by ESC";
                break;

            default:
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
                StatusIndicatorDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                StatusBadgeText.Text = "Idle";
                break;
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

    private void SpeedProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSelectionEvent) return;
        if (SpeedProfileCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<SpeedProfile>(item.Tag?.ToString(), ignoreCase: true, out var profile))
        {
            _controller.SpeedProfile = profile;
        }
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

    private void StopNowBtn_Click(object sender, RoutedEventArgs e) => _controller.TriggerEmergencyStop("Control Panel Stop button");

    private void ResumeBtn_Click(object sender, RoutedEventArgs e) => _controller.ResumeUserControl("Control Panel");

    private void ClearLogBtn_Click(object sender, RoutedEventArgs e) => _logs.Clear();
}
