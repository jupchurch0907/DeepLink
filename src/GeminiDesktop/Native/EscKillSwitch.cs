using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GeminiDesktop.Native;

/// <summary>
/// Global low-level keyboard hook that:
/// 1) Prioritizes physical (non-injected) ESC presses while armed, consuming ESC and halting immediately.
/// 2) Signals non-injected physical typing during active control as a boolean user takeover
///    without capturing characters, keeping key histories, or suppressing user typing.
/// </summary>
public sealed class EscKillSwitch : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private readonly Win32.LowLevelKeyboardProc _proc;
    private volatile bool _armed;
    private volatile bool _typingTakeoverArmed;
    private volatile bool _typingTakeoverEnabled = true;
    private readonly Action _onEscTriggered;
    private readonly Action<string>? _onTypingTakeover;
    private readonly Action<string>? _onSyncStopSignal;
    private bool _disposed;

    public bool IsInstalled => _hookId != IntPtr.Zero;

    public bool IsArmed
    {
        get => _armed;
        set => _armed = value;
    }

    public bool TypingTakeoverArmed
    {
        get => _typingTakeoverArmed;
        set => _typingTakeoverArmed = value;
    }

    public bool TypingTakeoverEnabled
    {
        get => _typingTakeoverEnabled;
        set => _typingTakeoverEnabled = value;
    }

    public EscKillSwitch(
        Action onEscTriggered,
        Action<string>? onTypingTakeover = null,
        Action<string>? onSyncStopSignal = null)
    {
        _onEscTriggered = onEscTriggered ?? throw new ArgumentNullException(nameof(onEscTriggered));
        _onTypingTakeover = onTypingTakeover;
        _onSyncStopSignal = onSyncStopSignal;
        _proc = HookCallback;
    }

    public (bool Consumed, string? Signal) ProcessKeyEvent(int msg, uint vkCode, uint flags)
    {
        if (!_armed && !_typingTakeoverArmed)
            return (false, null);

        if (msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN)
        {
            bool isInjected = (flags & (Win32.LLKHF_INJECTED | Win32.LLKHF_LOWER_IL_INJECTED)) != 0;
            if (isInjected)
                return (false, null);

            // 1. ESC always takes highest priority and is consumed
            if (_armed && vkCode == Win32.VK_ESCAPE)
            {
                _armed = false;
                _typingTakeoverArmed = false;
                _onSyncStopSignal?.Invoke("esc");
                ThreadPool.QueueUserWorkItem(_ => _onEscTriggered());
                return (true, "esc");
            }

            // 2. Any other physical key-down during active control signals takeover without reading/storing characters or consuming the key
            if (_typingTakeoverArmed && _typingTakeoverEnabled)
            {
                _typingTakeoverArmed = false;
                _onSyncStopSignal?.Invoke("takeover");
                if (_onTypingTakeover != null)
                    ThreadPool.QueueUserWorkItem(_ => _onTypingTakeover("User typed on physical keyboard"));
                return (false, "takeover");
            }
        }
        return (false, null);
    }

    public bool Install()
    {
        if (_hookId != IntPtr.Zero) return true;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = Win32.GetModuleHandle(curModule?.ModuleName);
        _hookId = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _proc, hMod, 0);
        return _hookId != IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (_armed || _typingTakeoverArmed))
        {
            int msg = wParam.ToInt32();
            if (msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
                var (consumed, _) = ProcessKeyEvent(msg, kbd.vkCode, kbd.flags);
                if (consumed)
                    return (IntPtr)1;
            }
        }
        return Win32.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _armed = false;
        _typingTakeoverArmed = false;
        if (_hookId != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
