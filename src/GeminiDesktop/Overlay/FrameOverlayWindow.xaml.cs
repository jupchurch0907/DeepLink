using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;

namespace GeminiDesktop.Overlay;

public partial class FrameOverlayWindow : Window
{
    private MonitorInfoDto? _activeMonitor;
    private Storyboard? _pulseStoryboard;
    private CancellationTokenSource? _flashCts;
    private readonly DispatcherTimer _cursorTrackTimer;
    private double _lastTrailX = double.NaN;
    private double _lastTrailY = double.NaN;
    private bool _showCustomCursor = true;
    private bool _isActiveSession;

    public bool IsPrimaryCursorOwner { get; set; } = true;
    public bool IsExcludedFromCapture { get; private set; }

    public bool ShowCustomCursor
    {
        get => _showCustomCursor;
        set
        {
            _showCustomCursor = value;
            if (IsPrimaryCursorOwner)
            {
                if (!_showCustomCursor)
                    NativeCursorManager.RestoreSystemCursors();
                else if (_isActiveSession)
                    NativeCursorManager.ApplyDeepLinkCursor();
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (!_showCustomCursor)
                    GeminiCursorContainer.Visibility = Visibility.Collapsed;
                else
                    SyncCursorPointerVisibility();
            });
        }
    }

    private void SyncCursorPointerVisibility()
    {
        // Hide the duplicate WPF vector arrow whenever the native OS DeepLink cursor is active,
        // keeping the WPF halo aura, comet trail, click ripples, and attached action tag pill visible.
        CursorPointerGroup.Visibility = NativeCursorManager.IsApplied
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    public FrameOverlayWindow()
    {
        InitializeComponent();
        BuildPulseAnimation();

        // 60Hz lightweight cursor tracker synced directly with physical Win32 cursor when session is active
        _cursorTrackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _cursorTrackTimer.Tick += OnCursorTrackTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // Click-through, never steals focus, hidden from Alt-Tab
        int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        exStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, exStyle);

        // Hide this overlay (frame + custom cursor + ripples) from screen captures so Gemini sees the clean desktop
        IsExcludedFromCapture = Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
    }

    private void BuildPulseAnimation()
    {
        var anim = new DoubleAnimation
        {
            From = 0.30,
            To = 0.72,
            Duration = TimeSpan.FromSeconds(1.5),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, OuterGlowBorder);
        Storyboard.SetTargetProperty(anim, new PropertyPath(OpacityProperty));

        var dotAnim = new DoubleAnimation
        {
            From = 0.45,
            To = 1.0,
            Duration = TimeSpan.FromSeconds(0.9),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(dotAnim, StatusDot);
        Storyboard.SetTargetProperty(dotAnim, new PropertyPath(OpacityProperty));

        var auraAnim = new DoubleAnimation
        {
            From = 0.32,
            To = 0.70,
            Duration = TimeSpan.FromSeconds(1.1),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(auraAnim, CursorAura);
        Storyboard.SetTargetProperty(auraAnim, new PropertyPath(OpacityProperty));

        _pulseStoryboard = new Storyboard();
        _pulseStoryboard.Children.Add(anim);
        _pulseStoryboard.Children.Add(dotAnim);
        _pulseStoryboard.Children.Add(auraAnim);
    }

    private void OnCursorTrackTick(object? sender, EventArgs e)
    {
        if (!_isActiveSession || !_showCustomCursor || !IsVisible || _activeMonitor == null)
        {
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            return;
        }

        if (!Win32.GetCursorPos(out var pt)) return;

        bool inside = pt.X >= _activeMonitor.X && pt.X < _activeMonitor.X + _activeMonitor.Width &&
                      pt.Y >= _activeMonitor.Y && pt.Y < _activeMonitor.Y + _activeMonitor.Height;

        if (!inside)
        {
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            _lastTrailX = double.NaN;
            return;
        }

        var (dipX, dipY) = ToOverlayDip(pt.X, pt.Y);
        Canvas.SetLeft(GeminiCursorContainer, dipX);
        Canvas.SetTop(GeminiCursorContainer, dipY);

        // Keep attached pill inside right/bottom edges of the screen
        double pillLeft = (ActualWidth > 0 && dipX + 210 > ActualWidth) ? -170 : 20;
        double pillTop = (ActualHeight > 0 && dipY + 52 > ActualHeight) ? -30 : 18;
        Canvas.SetLeft(CursorTagPill, pillLeft);
        Canvas.SetTop(CursorTagPill, pillTop);

        if (GeminiCursorContainer.Visibility != Visibility.Visible)
        {
            SyncCursorPointerVisibility();
            GeminiCursorContainer.Visibility = Visibility.Visible;
        }

        // Spawn soft comet trail particles when moving briskly
        if (!double.IsNaN(_lastTrailX))
        {
            double moved = double.Hypot(dipX - _lastTrailX, dipY - _lastTrailY);
            if (moved >= 14)
            {
                SpawnTrailDot(_lastTrailX, _lastTrailY);
                _lastTrailX = dipX;
                _lastTrailY = dipY;
            }
        }
        else
        {
            _lastTrailX = dipX;
            _lastTrailY = dipY;
        }
    }

    private void SpawnTrailDot(double dipX, double dipY)
    {
        if (EffectsCanvas.Children.Count > 90) return;

        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = new SolidColorBrush(Color.FromArgb(185, 56, 189, 248)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(dot, dipX - 3.5);
        Canvas.SetTop(dot, dipY - 3.5);
        EffectsCanvas.Children.Add(dot);

        var fade = new DoubleAnimation(0.75, 0.0, TimeSpan.FromMilliseconds(260));
        fade.Completed += (_, _) => EffectsCanvas.Children.Remove(dot);
        dot.BeginAnimation(OpacityProperty, fade);
    }

    public void ActivateOnMonitor(MonitorInfoDto monitor, string actionText, bool readOnlyObserver = false)
    {
        Dispatcher.Invoke(() =>
        {
            _flashCts?.Cancel();
            _activeMonitor = monitor;
            _isActiveSession = !readOnlyObserver;
            _lastTrailX = double.NaN;
            SetThemeActive(readOnlyObserver);

            string status = string.IsNullOrWhiteSpace(actionText) ? "Ready…" : actionText;
            HudHeaderText.Text = readOnlyObserver
                ? $"DeepLink Observer (Monitor {monitor.Index})"
                : $"DeepLink Active (Monitor {monitor.Index})";
            HudActionText.Text = status;
            CursorTagText.Text = TrimTag(status);
            EscHintBadge.Visibility = Visibility.Visible;

            if (!IsVisible)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
                Show();
            }

            PositionOnMonitorPhysical(monitor);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            _pulseStoryboard?.Begin(this, true);

            if (readOnlyObserver)
            {
                if (IsPrimaryCursorOwner) NativeCursorManager.RestoreSystemCursors();
                _cursorTrackTimer.Stop();
                GeminiCursorContainer.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (IsPrimaryCursorOwner)
                {
                    if (_showCustomCursor)
                        NativeCursorManager.ApplyDeepLinkCursor();
                    else
                        NativeCursorManager.RestoreSystemCursors();
                }
                SyncCursorPointerVisibility();
                _cursorTrackTimer.Start();
                OnCursorTrackTick(null, EventArgs.Empty);
            }
        });
    }

    public void ActivateScanningOnMonitor(MonitorInfoDto monitor, int totalMonitors, bool readOnlyObserver = false)
    {
        Dispatcher.Invoke(() =>
        {
            _flashCts?.Cancel();
            _activeMonitor = monitor;
            _isActiveSession = false; // No custom cursor during multi-monitor scan
            if (IsPrimaryCursorOwner) NativeCursorManager.RestoreSystemCursors();
            _cursorTrackTimer.Stop();
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            EffectsCanvas.Children.Clear();
            SetThemeActive(readOnlyObserver);

            HudHeaderText.Text = readOnlyObserver
                ? $"DeepLink Observer (Monitor {monitor.Index})"
                : $"DeepLink Scanning (Monitor {monitor.Index})";
            HudActionText.Text = $"Viewing all {totalMonitors} monitors…";
            EscHintBadge.Visibility = Visibility.Visible;

            if (!IsVisible)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
                Show();
            }

            PositionOnMonitorPhysical(monitor);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            _pulseStoryboard?.Begin(this, true);
        });
    }

    public void FadeOutAndHide(int durationMs = 260)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _flashCts?.Cancel();
            _isActiveSession = false;
            _cursorTrackTimer.Stop();
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            _pulseStoryboard?.Stop(this);
            EffectsCanvas.Children.Clear();

            if (!IsVisible) return;

            var cts = new CancellationTokenSource();
            _flashCts = cts;
            var ct = cts.Token;

            var fade = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                if (!ct.IsCancellationRequested)
                {
                    Hide();
                    BeginAnimation(OpacityProperty, null);
                    Opacity = 1.0;
                }
            };
            BeginAnimation(OpacityProperty, fade);
        });
    }

    public void ShowPausedForUser(MonitorInfoDto monitor, string reason)
    {
        Dispatcher.Invoke(() =>
        {
            _flashCts?.Cancel();
            _activeMonitor = monitor;
            _isActiveSession = false;
            if (IsPrimaryCursorOwner) NativeCursorManager.RestoreSystemCursors();
            _cursorTrackTimer.Stop();
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            EffectsCanvas.Children.Clear();
            SetThemePaused();

            HudHeaderText.Text = $"⏸ DeepLink Paused (Monitor {monitor.Index})";
            HudActionText.Text = string.IsNullOrWhiteSpace(reason) ? "Waiting for your input…" : reason;
            EscHintBadge.Visibility = Visibility.Visible;

            if (!IsVisible)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
                Show();
            }

            PositionOnMonitorPhysical(monitor);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            _pulseStoryboard?.Begin(this, true);
        });
    }

    public void UpdateActionStatus(string actionText)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            HudActionText.Text = actionText;
            CursorTagText.Text = TrimTag(actionText);
        });
    }

    public void Deactivate()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _flashCts?.Cancel();
            _isActiveSession = false;
            if (IsPrimaryCursorOwner) NativeCursorManager.RestoreSystemCursors();
            _cursorTrackTimer.Stop();
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            _pulseStoryboard?.Stop(this);
            EffectsCanvas.Children.Clear();
            if (IsVisible) Hide();
        });
    }

    public void FlashEscAborted()
    {
        Dispatcher.BeginInvoke(async () =>
        {
            _flashCts?.Cancel();
            _flashCts = new CancellationTokenSource();
            var ct = _flashCts.Token;

            _isActiveSession = false;
            if (IsPrimaryCursorOwner) NativeCursorManager.RestoreSystemCursors();
            _cursorTrackTimer.Stop();
            GeminiCursorContainer.Visibility = Visibility.Collapsed;
            _pulseStoryboard?.Stop(this);
            EffectsCanvas.Children.Clear();
            SetThemeAborted();

            HudHeaderText.Text = "Stopped by ESC";
            HudActionText.Text = "All DeepLink actions halted";
            EscHintBadge.Visibility = Visibility.Collapsed;

            if (!IsVisible && _activeMonitor != null)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
                Show();
                PositionOnMonitorPhysical(_activeMonitor);
            }
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;

            try
            {
                await Task.Delay(900, ct);
                var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(350));
                fade.Completed += (_, _) =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        Hide();
                        BeginAnimation(OpacityProperty, null);
                        Opacity = 1.0;
                    }
                };
                BeginAnimation(OpacityProperty, fade);
            }
            catch (TaskCanceledException) { }
        });
    }

    public void ShowClickRipple(int screenX, int screenY, string label)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || _activeMonitor == null) return;
            var (dipX, dipY) = ToOverlayDip(screenX, screenY);

            // Tactile click press-squeeze animation on the custom Gemini cursor itself
            if (_showCustomCursor && GeminiCursorContainer.Visibility == Visibility.Visible)
            {
                var pressAnim = new DoubleAnimation(0.80, 1.0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }
                };
                CursorScale.BeginAnimation(ScaleTransform.ScaleXProperty, pressAnim);
                CursorScale.BeginAnimation(ScaleTransform.ScaleYProperty, pressAnim);
                CursorTagText.Text = TrimTag(label);
            }

            // Outer expanding ripple ring
            var ring = new Ellipse
            {
                Width = 14,
                Height = 14,
                Stroke = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(45, 99, 102, 241)),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var scale = new ScaleTransform(1, 1);
            ring.RenderTransform = scale;
            Canvas.SetLeft(ring, dipX - 7);
            Canvas.SetTop(ring, dipY - 7);
            EffectsCanvas.Children.Add(ring);

            // Secondary violet burst ring
            var ring2 = new Ellipse
            {
                Width = 10,
                Height = 10,
                Stroke = new SolidColorBrush(Color.FromRgb(168, 85, 247)),
                StrokeThickness = 2,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var scale2 = new ScaleTransform(1, 1);
            ring2.RenderTransform = scale2;
            Canvas.SetLeft(ring2, dipX - 5);
            Canvas.SetTop(ring2, dipY - 5);
            EffectsCanvas.Children.Add(ring2);

            var dur = TimeSpan.FromMilliseconds(650);
            var scaleAnim = new DoubleAnimation(1.0, 4.4, dur)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var scaleAnim2 = new DoubleAnimation(1.0, 2.8, TimeSpan.FromMilliseconds(480))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var fadeAnim = new DoubleAnimation(1.0, 0.0, dur);
            fadeAnim.Completed += (_, _) =>
            {
                EffectsCanvas.Children.Remove(ring);
                EffectsCanvas.Children.Remove(ring2);
            };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            scale2.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim2);
            scale2.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim2);
            ring.BeginAnimation(OpacityProperty, fadeAnim);
            ring2.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0.0, TimeSpan.FromMilliseconds(480)));
        });
    }

    public void ShowHighlightBox(int screenX, int screenY, int screenW, int screenH, string? label, int durationMs = 1100)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!IsVisible || _activeMonitor == null) return;
            var (dipX, dipY) = ToOverlayDip(screenX, screenY);
            var (dipX2, dipY2) = ToOverlayDip(screenX + screenW, screenY + screenH);

            double w = Math.Max(14, dipX2 - dipX);
            double h = Math.Max(14, dipY2 - dipY);

            var rect = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(2.5),
                BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                Background = new SolidColorBrush(Color.FromArgb(35, 56, 189, 248))
            };
            Canvas.SetLeft(rect, dipX);
            Canvas.SetTop(rect, dipY);
            EffectsCanvas.Children.Add(rect);

            FrameworkElement? badge = null;
            if (!string.IsNullOrWhiteSpace(label))
            {
                badge = CreateTagBadge(label, Color.FromRgb(168, 85, 247));
                Canvas.SetLeft(badge, Math.Max(12, dipX));
                Canvas.SetTop(badge, Math.Max(56, dipY - 28));
                EffectsCanvas.Children.Add(badge);
            }

            await Task.Delay(Math.Clamp(durationMs, 250, 8000));

            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (_, _) =>
            {
                EffectsCanvas.Children.Remove(rect);
                if (badge != null) EffectsCanvas.Children.Remove(badge);
            };
            rect.BeginAnimation(OpacityProperty, fade);
            badge?.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(260)));
        });
    }

    public void ShowDragPath(int fromX, int fromY, int toX, int toY)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || _activeMonitor == null) return;
            var (x1, y1) = ToOverlayDip(fromX, fromY);
            var (x2, y2) = ToOverlayDip(toX, toY);

            var line = new Line
            {
                X1 = x1,
                Y1 = y1,
                X2 = x2,
                Y2 = y2,
                Stroke = new SolidColorBrush(Color.FromRgb(168, 85, 247)),
                StrokeThickness = 2.5,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            EffectsCanvas.Children.Add(line);

            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(850));
            fade.Completed += (_, _) => EffectsCanvas.Children.Remove(line);
            line.BeginAnimation(OpacityProperty, fade);
        });
    }

    private void PositionOnMonitorPhysical(MonitorInfoDto monitor)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Win32.SetWindowPos(
            hwnd,
            Win32.HWND_TOPMOST,
            monitor.X,
            monitor.Y,
            monitor.Width,
            monitor.Height,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    private (double DipX, double DipY) ToOverlayDip(int screenX, int screenY)
    {
        if (_activeMonitor == null) return (0, 0);
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        return ((screenX - _activeMonitor.X) / sx, (screenY - _activeMonitor.Y) / sy);
    }

    private static string TrimTag(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "DeepLink";
        return text.Length > 28 ? text[..28] + "…" : text;
    }

    private static Border CreateTagBadge(string text, Color accent)
    {
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 11, 16, 32)),
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            Child = new TextBlock
            {
                Text = text.Length > 48 ? text[..48] + "…" : text,
                Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                FontFamily = new FontFamily("Segoe UI Semibold"),
                FontSize = 11.5
            }
        };
    }

    private void SetThemeActive(bool readOnlyObserver = false)
    {
        if (readOnlyObserver)
        {
            GlowStop1.Color = Color.FromRgb(45, 212, 191);
            GlowStop2.Color = Color.FromRgb(56, 189, 248);
            GlowStop3.Color = Color.FromRgb(129, 140, 248);

            FrameStop1.Color = Color.FromRgb(45, 212, 191);
            FrameStop2.Color = Color.FromRgb(56, 189, 248);
            FrameStop3.Color = Color.FromRgb(129, 140, 248);

            PillStop1.Color = Color.FromRgb(45, 212, 191);
            PillStop2.Color = Color.FromRgb(56, 189, 248);
            PillStop3.Color = Color.FromRgb(129, 140, 248);

            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(45, 212, 191));
            EscHintBadge.Background = new SolidColorBrush(Color.FromArgb(55, 45, 212, 191));
            EscHintBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(165, 45, 212, 191));
            EscBadgeKeyText.Text = "READ-ONLY";
            EscBadgeKeyText.Foreground = new SolidColorBrush(Color.FromRgb(94, 234, 212));
            EscBadgeRestText.Text = " · ESC";
            return;
        }

        GlowStop1.Color = Color.FromRgb(66, 133, 244);
        GlowStop2.Color = Color.FromRgb(139, 92, 246);
        GlowStop3.Color = Color.FromRgb(34, 211, 238);

        FrameStop1.Color = Color.FromRgb(96, 165, 250);
        FrameStop2.Color = Color.FromRgb(168, 85, 247);
        FrameStop3.Color = Color.FromRgb(56, 189, 248);

        PillStop1.Color = Color.FromRgb(96, 165, 250);
        PillStop2.Color = Color.FromRgb(168, 85, 247);
        PillStop3.Color = Color.FromRgb(34, 211, 238);

        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        EscHintBadge.Background = new SolidColorBrush(Color.FromArgb(51, 239, 68, 68));
        EscHintBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(136, 248, 113, 113));
        EscBadgeKeyText.Text = "ESC";
        EscBadgeKeyText.Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165));
        EscBadgeRestText.Text = " to stop";
    }

    private void SetThemePaused()
    {
        GlowStop1.Color = Color.FromRgb(245, 158, 11);
        GlowStop2.Color = Color.FromRgb(251, 191, 36);
        GlowStop3.Color = Color.FromRgb(251, 146, 60);

        FrameStop1.Color = Color.FromRgb(245, 158, 11);
        FrameStop2.Color = Color.FromRgb(251, 191, 36);
        FrameStop3.Color = Color.FromRgb(251, 146, 60);

        PillStop1.Color = Color.FromRgb(245, 158, 11);
        PillStop2.Color = Color.FromRgb(251, 191, 36);
        PillStop3.Color = Color.FromRgb(251, 146, 60);

        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        EscHintBadge.Background = new SolidColorBrush(Color.FromArgb(55, 245, 158, 11));
        EscHintBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(170, 251, 191, 36));
        EscBadgeKeyText.Text = "Your Turn";
        EscBadgeKeyText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138));
        EscBadgeRestText.Text = "";
    }

    private void SetThemeAborted()
    {
        var red = Color.FromRgb(239, 68, 68);
        var lightRed = Color.FromRgb(248, 113, 113);

        GlowStop1.Color = red;
        GlowStop2.Color = lightRed;
        GlowStop3.Color = red;

        FrameStop1.Color = lightRed;
        FrameStop2.Color = red;
        FrameStop3.Color = lightRed;

        PillStop1.Color = lightRed;
        PillStop2.Color = red;
        PillStop3.Color = lightRed;

        StatusDot.Fill = new SolidColorBrush(red);
    }
}
