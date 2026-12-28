using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GeminiDesktop.Native;

/// <summary>
/// Global low-level keyboard hook that listens for physical (non-injected) ESC presses
/// ONLY while a Gemini desktop session is armed. Consumes ESC when cancelling so the
/// underlying app doesn't also receive an unintended Escape keystroke.
/// </summary>
public sealed class EscKillSwitch : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private readonly Win32.LowLevelKeyboardProc _proc;
    private volatile bool _armed;
    private readonly Action _onEscTriggered;
    private bool _disposed;

    public bool IsInstalled => _hookId != IntPtr.Zero;

    public bool IsArmed
    {
        get => _armed;
        set => _armed = value;
    }

    public EscKillSwitch(Action onEscTriggered)
    {
        _onEscTriggered = onEscTriggered ?? throw new ArgumentNullException(nameof(onEscTriggered));
        _proc = HookCallback;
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
        if (nCode >= 0 && _armed)
        {
            int msg = wParam.ToInt32();
            if (msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
                bool isInjected = (kbd.flags & Win32.LLKHF_INJECTED) != 0;

                // Only trigger on a REAL physical Escape key from the user, never Gemini's own SendInput Escape
                if (!isInjected && kbd.vkCode == Win32.VK_ESCAPE)
                {
                    _armed = false;
                    // Dispatch abort off the hook callback immediately so Windows never delays/unhooks us
                    ThreadPool.QueueUserWorkItem(_ => _onEscTriggered());
                    return (IntPtr)1; // consume ESC
                }
            }
        }
        return Win32.CallNextHookEx(_hookId, nCode, wParam, lParam);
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
