using System.Diagnostics;
using System.Runtime.InteropServices;
using GeminiDesktop.Native;
using WinForms = System.Windows.Forms;

namespace GeminiDesktop.Automation;

/// <summary>
/// Executes mouse, keyboard, scroll, drag, clipboard, and app-launch actions with smooth
/// visual cursor glides, optional Turbo speed profile, and instant CancellationToken checks for ESC.
/// </summary>
public sealed class InputEngine
{
    public bool SmoothCursorGlide { get; set; } = true;
    public bool TurboMode { get; set; } = false;

    private static readonly Dictionary<string, ushort> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["space"] = 0x20, ["spacebar"] = 0x20,
        ["backspace"] = 0x08, ["bs"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["escape"] = 0x1B, ["esc"] = 0x1B,
        ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["arrowup"] = 0x26,
        ["down"] = 0x28, ["arrowdown"] = 0x28,
        ["left"] = 0x25, ["arrowleft"] = 0x25,
        ["right"] = 0x27, ["arrowright"] = 0x27,
        ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2,
        ["alt"] = 0x12, ["menu"] = 0x12, ["lalt"] = 0xA4,
        ["shift"] = 0x10, ["lshift"] = 0xA0,
        ["win"] = 0x5B, ["windows"] = 0x5B, ["meta"] = 0x5B, ["super"] = 0x5B, ["lwin"] = 0x5B,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["plus"] = 0xBB, ["="] = 0xBB, ["minus"] = 0xBD, ["-"] = 0xBD,
        ["["] = 0xDB, ["]"] = 0xDD, ["\\"] = 0xDC, [";"] = 0xBA,
        ["'"] = 0xDE, [","] = 0xBC, ["."] = 0xBE, ["/"] = 0xBF, ["`"] = 0xC0,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD,
        ["mediaplaypause"] = 0xB3, ["medianext"] = 0xB0, ["mediaprev"] = 0xB1
    };

    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D
    };

    public async Task MoveCursorAsync(int targetX, int targetY, CancellationToken ct, int? glideMsOverride = null)
    {
        ct.ThrowIfCancellationRequested();

        int glideMs = glideMsOverride ?? (TurboMode ? 45 : 85);
        if (!SmoothCursorGlide || glideMs <= 0)
        {
            MoveAbsolute(targetX, targetY);
            return;
        }

        Win32.GetCursorPos(out var start);
        double dist = double.Hypot(targetX - start.X, targetY - start.Y);
        if (dist < 14)
        {
            MoveAbsolute(targetX, targetY);
            return;
        }

        int steps = Math.Clamp(glideMs / 9, 4, 14);
        int delayPerStep = Math.Max(4, glideMs / steps);

        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = (double)i / steps;
            double eased = 1.0 - Math.Pow(1.0 - t, 3);
            int cx = (int)Math.Round(start.X + (targetX - start.X) * eased);
            int cy = (int)Math.Round(start.Y + (targetY - start.Y) * eased);
            MoveAbsolute(cx, cy);
            await Task.Delay(delayPerStep, ct);
        }
        MoveAbsolute(targetX, targetY);
    }

    public async Task ClickAsync(
        int screenX,
        int screenY,
        string button,
        int clicks,
        IReadOnlyList<string>? modifiers,
        CancellationToken ct)
    {
        await MoveCursorAsync(screenX, screenY, ct);
        await Task.Delay(TurboMode ? 10 : 18, ct);

        var modVks = ResolveModifiers(modifiers);
        try
        {
            foreach (var vk in modVks) SendKey(vk, keyUp: false);

            var (downFlag, upFlag) = (button ?? "left").ToLowerInvariant() switch
            {
                "right" => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
                "middle" => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
                _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
            };

            int count = Math.Clamp(clicks, 1, 3);
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                SendMouseFlags(downFlag);
                await Task.Delay(TurboMode ? 10 : 16, ct);
                SendMouseFlags(upFlag);
                if (i + 1 < count)
                    await Task.Delay(TurboMode ? 30 : 45, ct);
            }
        }
        finally
        {
            for (int i = modVks.Count - 1; i >= 0; i--)
                SendKey(modVks[i], keyUp: true);
        }
    }

    public async Task DragAsync(int fromX, int fromY, int toX, int toY, string button, CancellationToken ct)
    {
        var (downFlag, upFlag) = (button ?? "left").ToLowerInvariant() switch
        {
            "right" => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
            "middle" => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
        };

        await MoveCursorAsync(fromX, fromY, ct, TurboMode ? 55 : 95);
        await Task.Delay(TurboMode ? 20 : 35, ct);
        SendMouseFlags(downFlag);
        try
        {
            await Task.Delay(TurboMode ? 30 : 45, ct);
            await MoveCursorAsync(toX, toY, ct, TurboMode ? 130 : 200);
            await Task.Delay(TurboMode ? 25 : 40, ct);
        }
        finally
        {
            SendMouseFlags(upFlag);
        }
    }

    public async Task ScrollAsync(int? screenX, int? screenY, int deltaY, int deltaX, CancellationToken ct)
    {
        if (screenX.HasValue && screenY.HasValue)
        {
            await MoveCursorAsync(screenX.Value, screenY.Value, ct, TurboMode ? 40 : 75);
            await Task.Delay(12, ct);
        }

        int notchDelay = TurboMode ? 8 : 14;
        if (deltaY != 0)
        {
            int notches = Math.Clamp(deltaY, -30, 30);
            int step = Math.Sign(notches);
            for (int i = 0; i < Math.Abs(notches); i++)
            {
                ct.ThrowIfCancellationRequested();
                SendWheel(Win32.MOUSEEVENTF_WHEEL, step * 120);
                await Task.Delay(notchDelay, ct);
            }
        }

        if (deltaX != 0)
        {
            int notches = Math.Clamp(deltaX, -30, 30);
            int step = Math.Sign(notches);
            for (int i = 0; i < Math.Abs(notches); i++)
            {
                ct.ThrowIfCancellationRequested();
                SendWheel(Win32.MOUSEEVENTF_HWHEEL, step * 120);
                await Task.Delay(notchDelay, ct);
            }
        }
    }

    public async Task TypeTextAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int charDelayMs = TurboMode ? 0 : 2;

        // Batch pure single-line Unicode characters into a single SendInput burst in Turbo mode
        if (TurboMode && !normalized.Contains('\n') && !normalized.Contains('\t') && normalized.Length <= 80)
        {
            ct.ThrowIfCancellationRequested();
            SendUnicodeBurst(normalized);
            return;
        }

        foreach (char ch in normalized)
        {
            ct.ThrowIfCancellationRequested();
            if (ch == '\n')
            {
                SendKey(0x0D, keyUp: false);
                SendKey(0x0D, keyUp: true);
            }
            else if (ch == '\t')
            {
                SendKey(0x09, keyUp: false);
                SendKey(0x09, keyUp: true);
            }
            else
            {
                SendUnicodeChar(ch);
            }

            if (charDelayMs > 0)
                await Task.Delay(charDelayMs, ct);
        }
    }

    public async Task PressKeysAsync(string chord, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(chord)) return;
        ct.ThrowIfCancellationRequested();

        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var vks = new List<ushort>();
        foreach (var part in parts)
        {
            if (TryResolveVirtualKey(part, out ushort vk))
                vks.Add(vk);
            else
                throw new ArgumentException($"Unknown key name: '{part}' in chord '{chord}'.");
        }

        try
        {
            int keyDelay = TurboMode ? 8 : 14;
            foreach (var vk in vks)
            {
                ct.ThrowIfCancellationRequested();
                SendKey(vk, keyUp: false);
                await Task.Delay(keyDelay, ct);
            }
            await Task.Delay(TurboMode ? 14 : 22, ct);
        }
        finally
        {
            for (int i = vks.Count - 1; i >= 0; i--)
                SendKey(vks[i], keyUp: true);
        }
    }

    public void ReleaseAllStuckInputs()
    {
        ushort[] mods = { 0x10, 0xA0, 0xA1, 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0xA5, 0x5B, 0x5C };
        foreach (var vk in mods)
        {
            if ((Win32.GetAsyncKeyState(vk) & 0x8000) != 0)
                SendKey(vk, keyUp: true);
        }
        SendMouseFlags(Win32.MOUSEEVENTF_LEFTUP);
        SendMouseFlags(Win32.MOUSEEVENTF_RIGHTUP);
        SendMouseFlags(Win32.MOUSEEVENTF_MIDDLEUP);
    }

    public static string GetClipboardText()
    {
        string result = string.Empty;
        var t = new Thread(() =>
        {
            try
            {
                if (WinForms.Clipboard.ContainsText())
                    result = WinForms.Clipboard.GetText();
            }
            catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1200);
        return result;
    }

    public static void SetClipboardText(string text)
    {
        var t = new Thread(() =>
        {
            try
            {
                WinForms.Clipboard.SetText(text ?? string.Empty);
            }
            catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1200);
    }

    public static int LaunchTarget(string target, string? arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = target,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = true
        };
        var proc = Process.Start(psi);
        return proc?.Id ?? 0;
    }

    private static void MoveAbsolute(int screenX, int screenY)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);

        int absX = (int)Math.Round((screenX - vx) * 65535.0 / Math.Max(1, vw - 1));
        int absY = (int)Math.Round((screenY - vy) * 65535.0 / Math.Max(1, vh - 1));

        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                U = new Win32.InputUnion
                {
                    mi = new Win32.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };
        Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
        Win32.SetCursorPos(screenX, screenY);
    }

    private static void SendMouseFlags(uint flags)
    {
        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                U = new Win32.InputUnion { mi = new Win32.MOUSEINPUT { dwFlags = flags } }
            }
        };
        Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static void SendWheel(uint wheelFlag, int delta)
    {
        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                U = new Win32.InputUnion
                {
                    mi = new Win32.MOUSEINPUT
                    {
                        mouseData = unchecked((uint)delta),
                        dwFlags = wheelFlag
                    }
                }
            }
        };
        Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static void SendKey(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? Win32.KEYEVENTF_KEYUP : 0;
        if (ExtendedKeys.Contains(vk))
            flags |= Win32.KEYEVENTF_EXTENDEDKEY;

        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = vk, dwFlags = flags }
                }
            }
        };
        Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static void SendUnicodeChar(char ch)
    {
        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE }
                }
            },
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP }
                }
            }
        };
        Win32.SendInput(2, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static void SendUnicodeBurst(string text)
    {
        var inputs = new Win32.INPUT[text.Length * 2];
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            inputs[i * 2] = new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion { ki = new Win32.KEYBDINPUT { wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE } }
            };
            inputs[i * 2 + 1] = new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion { ki = new Win32.KEYBDINPUT { wScan = ch, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP } }
            };
        }
        Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    private static List<ushort> ResolveModifiers(IReadOnlyList<string>? modifiers)
    {
        var list = new List<ushort>();
        if (modifiers == null) return list;
        foreach (var m in modifiers)
        {
            if (TryResolveVirtualKey(m, out ushort vk))
                list.Add(vk);
        }
        return list;
    }

    private static bool TryResolveVirtualKey(string name, out ushort vk)
    {
        if (KeyMap.TryGetValue(name, out vk)) return true;
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }
        vk = 0;
        return false;
    }
}
