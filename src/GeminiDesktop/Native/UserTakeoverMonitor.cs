using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GeminiDesktop.Native;

/// <summary>
/// Skydive-style physical mouse takeover monitor: installs a lightweight WH_MOUSE_LL hook
/// that ignores all injected events from DeepLink's SendInput calls and yields control cleanly
/// if the user physically moves their mouse (past a jitter threshold) or clicks a physical button
/// while DeepLink is actively executing an input action.
/// </summary>
public sealed class UserTakeoverMonitor : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private readonly Win32.LowLevelMouseProc _proc;
    private readonly Action<string> _onUserTakeover;
    private volatile bool _armed;
    private volatile bool _enabled = true;
    private bool _disposed;

    private int _anchorX;
    private int _anchorY;
    private bool _hasAnchor;
    private long _anchorTimeMs;
    private long _lastTriggerMs;

    private const int MoveThresholdPx = 36;
    private const int GraceAfterArmMs = 180;

    public bool IsInstalled => _hookId != IntPtr.Zero;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public bool IsArmed
    {
        get => _armed;
        set
        {
            _armed = value;
            _hasAnchor = false;
            if (value)
            {
                _anchorTimeMs = Environment.TickCount64;
                if (Win32.GetCursorPos(out var pt))
                {
                    _anchorX = pt.X;
                    _anchorY = pt.Y;
                    _hasAnchor = true;
                }
            }
        }
    }

    public UserTakeoverMonitor(Action<string> onUserTakeover)
    {
        _onUserTakeover = onUserTakeover ?? throw new ArgumentNullException(nameof(onUserTakeover));
        _proc = HookCallback;
    }

    public bool Install()
    {
        if (_hookId != IntPtr.Zero) return true;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = Win32.GetModuleHandle(curModule?.ModuleName);
        _hookId = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _proc, hMod, 0);
        return _hookId != IntPtr.Zero;
    }

    /// <summary>
    /// Updates the expected cursor anchor right after DeepLink injects a move/click
    /// so subsequent physical deltas are measured accurately from where DeepLink placed the pointer.
    /// </summary>
    public void NotifySyntheticPosition(int x, int y)
    {
        _anchorX = x;
        _anchorY = y;
        _hasAnchor = true;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _armed && _enabled)
        {
            var ms = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (ms.flags & (Win32.LLMHF_INJECTED | Win32.LLMHF_LOWER_IL_INJECTED)) != 0;

            if (!isInjected)
            {
                long now = Environment.TickCount64;
                if (now - _anchorTimeMs >= GraceAfterArmMs && now - _lastTriggerMs > 600)
                {
                    int msg = wParam.ToInt32();
                    if (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_MBUTTONDOWN)
                    {
                        Trigger("User clicked physical mouse");
                    }
                    else if (msg == Win32.WM_MOUSEMOVE)
                    {
                        if (!_hasAnchor)
                        {
                            _anchorX = ms.pt.X;
                            _anchorY = ms.pt.Y;
                            _hasAnchor = true;
                        }
                        else
                        {
                            int dx = ms.pt.X - _anchorX;
                            int dy = ms.pt.Y - _anchorY;
                            if (dx * dx + dy * dy >= MoveThresholdPx * MoveThresholdPx)
                            {
                                Trigger("User moved physical mouse");
                            }
                        }
                    }
                }
            }
            else
            {
                // Keep anchor synced to DeepLink's own synthetic pointer moves
                _anchorX = ms.pt.X;
                _anchorY = ms.pt.Y;
                _hasAnchor = true;
            }
        }

        return Win32.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void Trigger(string reason)
    {
        _armed = false;
        _lastTriggerMs = Environment.TickCount64;
        ThreadPool.QueueUserWorkItem(_ => _onUserTakeover(reason));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _armed = false;
        if (_hookId != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
