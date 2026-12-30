using GeminiDesktop.Host;
using GeminiDesktop.Models;
using Wpf = System.Windows;

namespace GeminiDesktop.Overlay;

/// <summary>
/// Manages glowing DeepLink border overlays across any number of connected monitors.
/// Supports lighting up ALL monitors simultaneously during multi-monitor scans and smoothly
/// fading out non-target monitors the moment DeepLink narrows down to a single display.
/// </summary>
public sealed class MultiMonitorOverlayManager : IOverlayFeedback
{
    private readonly FrameOverlayWindow _primaryOverlay;
    private readonly Dictionary<int, FrameOverlayWindow> _secondaryOverlays = new();
    private bool _showCustomCursor = true;
    private bool _allMonitorsLit;
    private int _focusedMonitorIndex;

    public bool IsAllExcludedFromCapture
    {
        get
        {
            if (!_primaryOverlay.IsExcludedFromCapture) return false;
            foreach (var ov in _secondaryOverlays.Values)
            {
                if (!ov.IsExcludedFromCapture) return false;
            }
            return true;
        }
    }

    public bool ShowCustomCursor
    {
        get => _showCustomCursor;
        set
        {
            _showCustomCursor = value;
            _primaryOverlay.ShowCustomCursor = value;
        }
    }

    public MultiMonitorOverlayManager(FrameOverlayWindow primaryOverlay)
    {
        _primaryOverlay = primaryOverlay;
    }

    /// <summary>
    /// Lights up glowing DeepLink frames simultaneously on ALL connected monitors
    /// while scanning the entire desktop workspace.
    /// </summary>
    public void ActivateAllMonitorsScanning(IReadOnlyList<MonitorInfoDto> monitors, int primaryFocusIndex, bool readOnlyObserver = false)
    {
        if (monitors.Count == 0) return;

        Wpf.Application.Current.Dispatcher.Invoke(() =>
        {
            _allMonitorsLit = true;
            _focusedMonitorIndex = primaryFocusIndex;

            var primaryMon = monitors.FirstOrDefault(m => m.Index == primaryFocusIndex) ?? monitors[0];
            _primaryOverlay.ActivateScanningOnMonitor(primaryMon, monitors.Count, readOnlyObserver);

            var activeSecondaryKeys = new HashSet<int>();
            foreach (var mon in monitors)
            {
                if (mon.Index == primaryMon.Index) continue;
                activeSecondaryKeys.Add(mon.Index);

                if (!_secondaryOverlays.TryGetValue(mon.Index, out var ov))
                {
                    ov = new FrameOverlayWindow { ShowCustomCursor = false, IsPrimaryCursorOwner = false };
                    _secondaryOverlays[mon.Index] = ov;
                }
                ov.ActivateScanningOnMonitor(mon, monitors.Count, readOnlyObserver);
            }

            // Hide any stale secondary overlays (e.g. if a monitor was unplugged)
            foreach (var kv in _secondaryOverlays)
            {
                if (!activeSecondaryKeys.Contains(kv.Key))
                    kv.Value.Deactivate();
            }
        });
    }

    /// <summary>
    /// Narrows the glowing border cleanly onto ONE target monitor (smoothly fading out
    /// any other monitor frames that were lit during an all-monitor scan).
    /// </summary>
    public void ActivateSingleMonitor(MonitorInfoDto monitor, string actionText, bool readOnlyObserver = false)
    {
        Wpf.Application.Current.Dispatcher.Invoke(() =>
        {
            _focusedMonitorIndex = monitor.Index;
            if (_allMonitorsLit)
            {
                _allMonitorsLit = false;
                foreach (var ov in _secondaryOverlays.Values)
                {
                    ov.FadeOutAndHide(280);
                }
            }
            else
            {
                foreach (var ov in _secondaryOverlays.Values)
                {
                    if (ov.IsVisible) ov.Deactivate();
                }
            }

            _primaryOverlay.ShowCustomCursor = _showCustomCursor;
            _primaryOverlay.ActivateOnMonitor(monitor, actionText, readOnlyObserver);
        });
    }

    public void ShowPausedForUser(MonitorInfoDto monitor, string reason)
    {
        Wpf.Application.Current.Dispatcher.Invoke(() =>
        {
            _allMonitorsLit = false;
            foreach (var ov in _secondaryOverlays.Values)
            {
                if (ov.IsVisible) ov.FadeOutAndHide(220);
            }
            _primaryOverlay.ShowPausedForUser(monitor, reason);
        });
    }

    public void UpdateActionStatus(string actionText)
    {
        _primaryOverlay.UpdateActionStatus(actionText);
    }

    public void DeactivateAll()
    {
        Wpf.Application.Current.Dispatcher.Invoke(() =>
        {
            _allMonitorsLit = false;
            _primaryOverlay.Deactivate();
            foreach (var ov in _secondaryOverlays.Values)
            {
                ov.Deactivate();
            }
        });
    }

    public void FlashEscAborted()
    {
        Wpf.Application.Current.Dispatcher.Invoke(() =>
        {
            bool wasAll = _allMonitorsLit;
            _allMonitorsLit = false;
            _primaryOverlay.FlashEscAborted();
            if (wasAll)
            {
                foreach (var ov in _secondaryOverlays.Values)
                {
                    if (ov.IsVisible) ov.FlashEscAborted();
                }
            }
            else
            {
                foreach (var ov in _secondaryOverlays.Values)
                {
                    if (ov.IsVisible) ov.Deactivate();
                }
            }
        });
    }

    public void ShowClickRipple(int screenX, int screenY, string label) =>
        _primaryOverlay.ShowClickRipple(screenX, screenY, label);

    public void ShowHighlightBox(int screenX, int screenY, int screenW, int screenH, string? label, int durationMs = 1100) =>
        _primaryOverlay.ShowHighlightBox(screenX, screenY, screenW, screenH, label, durationMs);

    public void ShowDragPath(int fromX, int fromY, int toX, int toY) =>
        _primaryOverlay.ShowDragPath(fromX, fromY, toX, toY);

    public void Dispose()
    {
        Wpf.Application.Current?.Dispatcher.Invoke(() =>
        {
            foreach (var ov in _secondaryOverlays.Values)
            {
                try { ov.Close(); } catch { }
            }
            _secondaryOverlays.Clear();
        });
    }
}
