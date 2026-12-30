using System.Diagnostics;
using System.Runtime.InteropServices;
using GeminiDesktop.Host;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using WinForms = System.Windows.Forms;
using Wpf = System.Windows;

namespace GeminiDesktop.Automation;

public sealed class InputDeliveryException : Exception
{
    public uint ExpectedEvents { get; }
    public uint DeliveredEvents { get; }

    public InputDeliveryException(uint expectedEvents, uint deliveredEvents, string detail)
        : base($"{(deliveredEvents == 0 ? "INPUT_BLOCKED" : "PARTIAL_INPUT_UNCERTAIN")}: {detail} ({deliveredEvents}/{expectedEvents} events delivered).")
    {
        ExpectedEvents = expectedEvents;
        DeliveredEvents = deliveredEvents;
    }
}

/// <summary>
/// High-precision Windows input engine supporting Standard and Hyperdrive
/// speed profiles. Uses 1ms multimedia timer resolution (timeBeginPeriod) to eliminate Windows'
/// default 15.6ms Task.Delay quantization, chunked Unicode bursts, terminal-safe paste logic,
/// and instant CancellationToken checks for ESC / physical mouse takeover.
/// </summary>
public sealed class InputEngine : IDisposable
{
    private bool _highResTimerActive;
    private readonly object _timerLock = new();
    private readonly object _heldLock = new();
    private readonly HashSet<ushort> _hostHeldKeys = new();
    private readonly HashSet<uint> _hostHeldMouseUpFlags = new();
    private int _lastSyntheticX;
    private int _lastSyntheticY;

    public bool SmoothCursorGlide { get; set; } = true;
    public SpeedProfile SpeedProfile { get; set; } = SpeedProfile.Standard;
    public IMonotonicClock? ClockOverride { get; set; }
    public (int X, int Y) LastSyntheticCursor => (_lastSyntheticX, _lastSyntheticY);
    public Action<int, int>? OnSyntheticCursorMove { get; set; }
    public Func<Win32.INPUT[], uint>? RawSendInputOverride { get; set; }
    public Func<bool>? IsStopSignaled { get; set; }

    private Task DelayInternalAsync(int ms, CancellationToken ct) =>
        ClockOverride != null ? ClockOverride.DelayAsync(ms, ct) : PreciseDelayAsync(ms, ct);

    public static int ComputeAdaptiveGlideDurationMs(
        double distancePx,
        int? targetWidthPx,
        int? targetHeightPx,
        SpeedProfile profile,
        bool smoothCursorGlide)
    {
        if (!smoothCursorGlide || distancePx < 10.0)
            return 0;

        double baseMs = profile == SpeedProfile.Hyperdrive ? 18.0 : 34.0;

        double distFactor = Math.Clamp(Math.Sqrt(distancePx / 400.0), 0.45, 1.90);

        double sizeFactor = 1.0;
        if (targetWidthPx.HasValue && targetHeightPx.HasValue && targetWidthPx.Value > 0 && targetHeightPx.Value > 0)
        {
            int minDim = Math.Min(targetWidthPx.Value, targetHeightPx.Value);
            int maxDim = Math.Max(targetWidthPx.Value, targetHeightPx.Value);
            if (minDim <= 18)
                sizeFactor = 1.42;
            else if (minDim <= 30)
                sizeFactor = 1.22;
            else if (minDim >= 50 && maxDim >= 150)
                sizeFactor = 0.84;
        }

        return Math.Max(8, (int)Math.Round(baseMs * distFactor * sizeFactor));
    }

    private void ThrowIfStopped(CancellationToken ct)
    {
        if (IsStopSignaled?.Invoke() == true)
            throw new OperationCanceledException("Synchronous user stop signal active.");
        ct.ThrowIfCancellationRequested();
    }

    public bool TurboMode
    {
        get => SpeedProfile == SpeedProfile.Hyperdrive;
        set => SpeedProfile = value ? SpeedProfile.Hyperdrive : SpeedProfile.Standard;
    }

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

    public static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "cmd", "powershell", "pwsh", "conhost", "OpenConsole", "mintty", "wezterm-gui", "alacritty"
    };

    public void SetHighResolutionTiming(bool enabled)
    {
        lock (_timerLock)
        {
            if (enabled && !_highResTimerActive)
            {
                _ = Win32.timeBeginPeriod(1);
                _highResTimerActive = true;
            }
            else if (!enabled && _highResTimerActive)
            {
                _ = Win32.timeEndPeriod(1);
                _highResTimerActive = false;
            }
        }
    }

    /// <summary>
    /// Accurate millisecond wait that avoids Windows' 15.6ms timer quantization.
    /// </summary>
    public static async Task PreciseDelayAsync(int ms, CancellationToken ct)
    {
        if (ms <= 0)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }

        if (ms <= 3)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalMilliseconds < ms)
            {
                ct.ThrowIfCancellationRequested();
                Thread.SpinWait(120);
            }
            return;
        }

        var totalSw = Stopwatch.StartNew();
        int sleepMs = ms > 5 ? ms - 2 : ms;
        await Task.Delay(sleepMs, ct);
        while (totalSw.Elapsed.TotalMilliseconds < ms)
        {
            ct.ThrowIfCancellationRequested();
            Thread.SpinWait(80);
        }
    }

    public async Task MoveCursorAsync(
        int targetX,
        int targetY,
        CancellationToken ct,
        int? glideMsOverride = null,
        (int Width, int Height)? targetSize = null)
    {
        ThrowIfStopped(ct);

        if (!SmoothCursorGlide || (glideMsOverride.HasValue && glideMsOverride.Value <= 0))
        {
            MoveAbsolute(targetX, targetY);
            return;
        }

        Win32.POINT start = new() { X = _lastSyntheticX, Y = _lastSyntheticY };
        if (RawSendInputOverride == null)
            Win32.GetCursorPos(out start);

        double dist = double.Hypot(targetX - start.X, targetY - start.Y);
        int glideMs = glideMsOverride ?? ComputeAdaptiveGlideDurationMs(dist, targetSize?.Width, targetSize?.Height, SpeedProfile, SmoothCursorGlide);
        if (glideMs <= 0 || dist < 10.0)
        {
            MoveAbsolute(targetX, targetY);
            return;
        }

        bool isSmallTarget = targetSize.HasValue && Math.Min(targetSize.Value.Width, targetSize.Value.Height) <= 24;
        int extraPrecisionSteps = isSmallTarget ? 2 : 0;

        int steps = SpeedProfile == SpeedProfile.Hyperdrive
            ? Math.Clamp(glideMs / 4, 2 + (isSmallTarget ? 1 : 0), 6 + extraPrecisionSteps)
            : Math.Clamp(glideMs / 5, 3 + (isSmallTarget ? 1 : 0), 9 + extraPrecisionSteps);
        int delayPerStep = Math.Max(2, glideMs / steps);
        int easePower = isSmallTarget ? 4 : 3;

        for (int i = 1; i <= steps; i++)
        {
            ThrowIfStopped(ct);
            double t = (double)i / steps;
            double eased = 1.0 - Math.Pow(1.0 - t, easePower);
            int cx = (int)Math.Round(start.X + (targetX - start.X) * eased);
            int cy = (int)Math.Round(start.Y + (targetY - start.Y) * eased);
            MoveAbsolute(cx, cy);
            await DelayInternalAsync(delayPerStep, ct);
        }
        ThrowIfStopped(ct);
        MoveAbsolute(targetX, targetY);
    }

    public async Task ClickAsync(
        int screenX,
        int screenY,
        string button,
        int clicks,
        IReadOnlyList<string>? modifiers,
        CancellationToken ct,
        (int Width, int Height)? targetSize = null,
        Func<(int ScreenX, int ScreenY)>? preMouseDownRecheck = null)
    {
        await MoveCursorAsync(screenX, screenY, ct, targetSize: targetSize);
        int preClickMs = SpeedProfile == SpeedProfile.Hyperdrive ? 4 : 8;
        await DelayInternalAsync(preClickMs, ct);
        ThrowIfStopped(ct);

        if (preMouseDownRecheck != null)
        {
            var (updatedX, updatedY) = preMouseDownRecheck();
            ThrowIfStopped(ct);
            if (updatedX != screenX || updatedY != screenY)
            {
                screenX = updatedX;
                screenY = updatedY;
                MoveAbsolute(screenX, screenY);
            }
        }

        var modVks = ResolveModifiers(modifiers);
        try
        {
            foreach (var vk in modVks)
            {
                ThrowIfStopped(ct);
                SendKey(vk, keyUp: false);
            }

            var (downFlag, upFlag) = (button ?? "left").ToLowerInvariant() switch
            {
                "right" => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
                "middle" => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
                _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
            };

            int holdMs = SpeedProfile == SpeedProfile.Hyperdrive ? 5 : 8;
            int betweenClicksMs = SpeedProfile == SpeedProfile.Hyperdrive ? 18 : 26;

            int count = Math.Clamp(clicks, 1, 3);
            for (int i = 0; i < count; i++)
            {
                ThrowIfStopped(ct);
                SendMouseFlags(downFlag);
                bool completedNormally = false;
                try
                {
                    await DelayInternalAsync(holdMs, ct);
                    completedNormally = true;
                }
                finally
                {
                    if (!completedNormally)
                    {
                        try { SendMouseFlags(upFlag, isCleanupRelease: true); } catch { }
                    }
                }
                SendMouseFlags(upFlag, isCleanupRelease: false);
                if (i + 1 < count)
                    await DelayInternalAsync(betweenClicksMs, ct);
            }

            // Explicitly release modifiers on normal completion so rejected key-ups fail honestly instead of being swallowed
            for (int m = modVks.Count - 1; m >= 0; m--)
            {
                SendKey(modVks[m], keyUp: true, isCleanupRelease: false);
            }
        }
        finally
        {
            ReleaseAllStuckInputs();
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

        int approachMs = SpeedProfile == SpeedProfile.Hyperdrive ? 24 : 40;
        int dragMs = SpeedProfile == SpeedProfile.Hyperdrive ? 70 : 100;

        await MoveCursorAsync(fromX, fromY, ct, approachMs);
        await DelayInternalAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 12 : 22, ct);
        ThrowIfStopped(ct);
        SendMouseFlags(downFlag);
        try
        {
            await DelayInternalAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 16 : 28, ct);
            await MoveCursorAsync(toX, toY, ct, dragMs);
            await DelayInternalAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 14 : 24, ct);
        }
        catch
        {
            try { SendMouseFlags(upFlag, isCleanupRelease: true); } catch { }
            throw;
        }
        SendMouseFlags(upFlag, isCleanupRelease: false);
    }

    public async Task ScrollAsync(int? screenX, int? screenY, int deltaY, int deltaX, CancellationToken ct)
    {
        if (screenX.HasValue && screenY.HasValue)
        {
            await MoveCursorAsync(screenX.Value, screenY.Value, ct, SpeedProfile == SpeedProfile.Hyperdrive ? 16 : 36);
            await PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 6 : 10, ct);
        }

        int notchDelay = SpeedProfile == SpeedProfile.Hyperdrive ? 4 : 7;
        if (deltaY != 0)
        {
            int notches = Math.Clamp(deltaY, -30, 30);
            int step = Math.Sign(notches);
            int abs = Math.Abs(notches);
            // Batch 2 notches per wheel event for large scrolls to stay super snappy
            int batch = abs >= 6 ? 2 : 1;
            int remaining = abs;
            while (remaining > 0)
            {
                ThrowIfStopped(ct);
                int send = Math.Min(batch, remaining);
                SendWheel(Win32.MOUSEEVENTF_WHEEL, step * send * 120);
                remaining -= send;
                if (remaining > 0)
                    await PreciseDelayAsync(notchDelay, ct);
            }
        }

        if (deltaX != 0)
        {
            int notches = Math.Clamp(deltaX, -30, 30);
            int step = Math.Sign(notches);
            for (int i = 0; i < Math.Abs(notches); i++)
            {
                ThrowIfStopped(ct);
                SendWheel(Win32.MOUSEEVENTF_HWHEEL, step * 120);
                await PreciseDelayAsync(notchDelay, ct);
            }
        }
    }

    /// <summary>
    /// Fast, reliable Unicode typing using safe chunked SendInput bursts (prevents dropped
    /// characters in RDP/Electron while staying 5x-10x faster than unquantized per-char delays).
    /// </summary>
    public async Task TypeTextAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int chunkSize = SpeedProfile == SpeedProfile.Hyperdrive ? 32 : 20;
        int chunkDelayMs = SpeedProfile == SpeedProfile.Hyperdrive ? 2 : 3;

        var pending = new List<char>(chunkSize);
        void FlushPending()
        {
            if (pending.Count == 0) return;
            ThrowIfStopped(ct);
            SendUnicodeBurst(pending);
            pending.Clear();
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            ThrowIfStopped(ct);
            char ch = normalized[i];
            if (ch == '\n' || ch == '\t')
            {
                if (pending.Count > 0)
                {
                    FlushPending();
                    await PreciseDelayAsync(chunkDelayMs, ct);
                }

                ThrowIfStopped(ct);
                ushort vk = ch == '\n' ? (ushort)0x0D : (ushort)0x09;
                SendKey(vk, keyUp: false);
                SendKey(vk, keyUp: true, isCleanupRelease: false);
                await PreciseDelayAsync(chunkDelayMs, ct);
                continue;
            }

            // Keep UTF-16 surrogate pairs together in the same chunk
            if (char.IsHighSurrogate(ch) && i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]))
            {
                if (pending.Count + 2 > chunkSize)
                {
                    FlushPending();
                    await PreciseDelayAsync(chunkDelayMs, ct);
                }
                pending.Add(ch);
                pending.Add(normalized[++i]);
            }
            else
            {
                pending.Add(ch);
            }

            if (pending.Count >= chunkSize)
            {
                FlushPending();
                await PreciseDelayAsync(chunkDelayMs, ct);
            }
        }

        FlushPending();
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
            int keyDelay = SpeedProfile == SpeedProfile.Hyperdrive ? 4 : 7;
            int holdDelay = SpeedProfile == SpeedProfile.Hyperdrive ? 8 : 12;
            foreach (var vk in vks)
            {
                ThrowIfStopped(ct);
                SendKey(vk, keyUp: false);
                if (vks.Count > 1)
                    await DelayInternalAsync(keyDelay, ct);
            }
            await DelayInternalAsync(holdDelay, ct);

            // Release keys explicitly in reverse order on normal path so rejected key-up events fail honestly!
            for (int i = vks.Count - 1; i >= 0; i--)
            {
                SendKey(vks[i], keyUp: true, isCleanupRelease: false);
            }
        }
        finally
        {
            ReleaseAllStuckInputs();
        }
    }

    /// <summary>
    /// Releases ONLY keys and mouse buttons currently held down by DeepLink itself,
    /// never releasing keys or buttons physically held by the user.
    /// Any key/button whose release SendInput fails remains tracked so subsequent cleanup calls retry it!
    /// </summary>
    public void ReleaseAllStuckInputs()
    {
        uint[] heldButtons;
        ushort[] heldKeys;
        lock (_heldLock)
        {
            heldButtons = _hostHeldMouseUpFlags.ToArray();
            heldKeys = _hostHeldKeys.Reverse().ToArray();
        }

        foreach (uint upFlag in heldButtons)
        {
            try { SendMouseFlags(upFlag, isCleanupRelease: true); } catch { }
        }

        foreach (ushort vk in heldKeys)
        {
            try { SendKey(vk, keyUp: true, isCleanupRelease: true); } catch { }
        }
    }

    private static T RunOnSta<T>(Func<T> func, T fallback)
    {
        var disp = Wpf.Application.Current?.Dispatcher;
        if (disp != null && !disp.HasShutdownStarted)
        {
            try { return disp.Invoke(func); }
            catch { return fallback; }
        }

        T result = fallback;
        var t = new Thread(() =>
        {
            try { result = func(); }
            catch { result = fallback; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(800);
        return result;
    }

    public static ClipboardSnapshot CaptureClipboardSnapshot()
    {
        return RunOnSta(() =>
        {
            try
            {
                uint seq = Win32.GetClipboardSequenceNumber();
                bool hasNonText = WinForms.Clipboard.ContainsImage() ||
                                  WinForms.Clipboard.ContainsFileDropList() ||
                                  WinForms.Clipboard.ContainsAudio();
                if (hasNonText)
                {
                    return new ClipboardSnapshot(Succeeded: true, CanPreserve: false, IsEmpty: false, Text: string.Empty, SequenceNumber: seq);
                }

                if (WinForms.Clipboard.ContainsText())
                {
                    string txt = WinForms.Clipboard.GetText();
                    return new ClipboardSnapshot(Succeeded: true, CanPreserve: true, IsEmpty: false, Text: txt, SequenceNumber: seq);
                }

                var dataObj = WinForms.Clipboard.GetDataObject();
                string[] formats = dataObj?.GetFormats() ?? Array.Empty<string>();
                if (formats.Length > 0)
                {
                    return new ClipboardSnapshot(Succeeded: true, CanPreserve: false, IsEmpty: false, Text: string.Empty, SequenceNumber: seq);
                }

                return new ClipboardSnapshot(Succeeded: true, CanPreserve: true, IsEmpty: true, Text: string.Empty, SequenceNumber: seq);
            }
            catch
            {
                return new ClipboardSnapshot(Succeeded: false, CanPreserve: false, IsEmpty: false, Text: string.Empty, SequenceNumber: 0);
            }
        }, new ClipboardSnapshot(false, false, false, string.Empty, 0));
    }

    public static bool TryWriteClipboardAndConfirm(string text, out uint sequenceNumber)
    {
        var (ok, seq) = RunOnSta(() =>
        {
            try
            {
                string target = text ?? string.Empty;
                WinForms.Clipboard.SetText(target);
                string readBack = WinForms.Clipboard.ContainsText() ? WinForms.Clipboard.GetText() : string.Empty;
                if (!string.Equals(readBack, target, StringComparison.Ordinal))
                    return (false, 0u);
                return (true, Win32.GetClipboardSequenceNumber());
            }
            catch
            {
                return (false, 0u);
            }
        }, (false, 0u));

        sequenceNumber = seq;
        return ok;
    }

    public static bool IsClipboardOwned(string expectedOwnedText, uint expectedSequenceNumber)
    {
        return RunOnSta(() =>
        {
            try
            {
                uint curSeq = Win32.GetClipboardSequenceNumber();
                if (expectedSequenceNumber != 0 && curSeq != expectedSequenceNumber)
                    return false;

                string curText = WinForms.Clipboard.ContainsText() ? WinForms.Clipboard.GetText() : string.Empty;
                return string.Equals(curText, expectedOwnedText, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }, false);
    }

    public static bool TryRestoreClipboardIfOwned(ClipboardSnapshot prior, string expectedOwnedText, uint expectedSequenceNumber)
    {
        if (!prior.Succeeded || !prior.CanPreserve)
            return false;

        return RunOnSta(() =>
        {
            try
            {
                uint curSeq = Win32.GetClipboardSequenceNumber();
                if (expectedSequenceNumber != 0 && curSeq != expectedSequenceNumber)
                    return false;

                string curText = WinForms.Clipboard.ContainsText() ? WinForms.Clipboard.GetText() : string.Empty;
                if (!string.Equals(curText, expectedOwnedText, StringComparison.Ordinal))
                    return false;

                if (prior.IsEmpty)
                    WinForms.Clipboard.Clear();
                else
                    WinForms.Clipboard.SetText(prior.Text);

                return true;
            }
            catch
            {
                return false;
            }
        }, false);
    }

    /// <summary>
    /// Reads clipboard text on the existing WPF STA dispatcher (zero new OS thread overhead),
    /// falling back to a transient STA thread only if no WPF Application dispatcher exists.
    /// </summary>
    public static string GetClipboardText()
    {
        var disp = Wpf.Application.Current?.Dispatcher;
        if (disp != null && !disp.HasShutdownStarted)
        {
            try
            {
                return disp.Invoke(() =>
                {
                    try { return WinForms.Clipboard.ContainsText() ? WinForms.Clipboard.GetText() : string.Empty; }
                    catch { return string.Empty; }
                });
            }
            catch { }
        }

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
        t.Join(800);
        return result;
    }

    public static void SetClipboardText(string text)
    {
        var disp = Wpf.Application.Current?.Dispatcher;
        if (disp != null && !disp.HasShutdownStarted)
        {
            try
            {
                disp.Invoke(() =>
                {
                    try { WinForms.Clipboard.SetText(text ?? string.Empty); }
                    catch { }
                });
                return;
            }
            catch { }
        }

        var t = new Thread(() =>
        {
            try { WinForms.Clipboard.SetText(text ?? string.Empty); }
            catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(800);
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

    private uint DispatchInputs(Win32.INPUT[] inputs, string operation, bool isCleanupRelease = false)
    {
        if (!isCleanupRelease && IsStopSignaled?.Invoke() == true)
            throw new OperationCanceledException("Synchronous user stop signal active.");

        uint expected = (uint)inputs.Length;
        uint sent = RawSendInputOverride != null
            ? RawSendInputOverride(inputs)
            : Win32.SendInput(expected, inputs, Marshal.SizeOf<Win32.INPUT>());

        if (sent != expected)
            throw new InputDeliveryException(expected, sent, operation);

        return sent;
    }

    private void MoveAbsolute(int screenX, int screenY)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);

        int absX = (int)Math.Round((screenX - vx) * 65535.0 / Math.Max(1, vw - 1));
        int absY = (int)Math.Round((screenY - vy) * 65535.0 / Math.Max(1, vh - 1));

        OnSyntheticCursorMove?.Invoke(screenX, screenY);
        _lastSyntheticX = screenX;
        _lastSyntheticY = screenY;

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
        DispatchInputs(inputs, "MoveCursor");
        if (RawSendInputOverride == null && Win32.GetCursorPos(out var actual) && (actual.X != screenX || actual.Y != screenY))
        {
            Win32.SetCursorPos(screenX, screenY);
        }
    }

    private void SendMouseFlags(uint flags, bool isCleanupRelease = false)
    {
        var inputs = new[]
        {
            new Win32.INPUT
            {
                type = Win32.INPUT_MOUSE,
                U = new Win32.InputUnion { mi = new Win32.MOUSEINPUT { dwFlags = flags } }
            }
        };

        uint? downMapsToUp = flags switch
        {
            Win32.MOUSEEVENTF_LEFTDOWN => Win32.MOUSEEVENTF_LEFTUP,
            Win32.MOUSEEVENTF_RIGHTDOWN => Win32.MOUSEEVENTF_RIGHTUP,
            Win32.MOUSEEVENTF_MIDDLEDOWN => Win32.MOUSEEVENTF_MIDDLEUP,
            _ => null
        };

        DispatchInputs(inputs, $"MouseFlag(0x{flags:X})", isCleanupRelease);

        if (downMapsToUp.HasValue)
        {
            lock (_heldLock) _hostHeldMouseUpFlags.Add(downMapsToUp.Value);
        }
        else
        {
            // Only clear tracked mouse button AFTER release SendInput actually succeeds!
            lock (_heldLock) _hostHeldMouseUpFlags.Remove(flags);
        }
    }

    private void SendWheel(uint wheelFlag, int delta)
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
        DispatchInputs(inputs, "MouseWheel");
    }

    private void SendKey(ushort vk, bool keyUp, bool isCleanupRelease = false)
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

        DispatchInputs(inputs, keyUp ? $"KeyUp(0x{vk:X2})" : $"KeyDown(0x{vk:X2})", isCleanupRelease);

        if (keyUp)
        {
            // Only remove key from _hostHeldKeys AFTER key-up SendInput actually succeeds so failed releases are retried!
            lock (_heldLock) _hostHeldKeys.Remove(vk);
        }
        else
        {
            lock (_heldLock) _hostHeldKeys.Add(vk);
        }
    }

    private void SendUnicodeBurst(List<char> chars)
    {
        var inputs = new Win32.INPUT[chars.Count * 2];
        for (int i = 0; i < chars.Count; i++)
        {
            char ch = chars[i];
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
        DispatchInputs(inputs, $"UnicodeBurst({chars.Count} chars)");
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

    public static bool TryValidateChord(string? chord, out string? invalidPart)
    {
        invalidPart = null;
        if (string.IsNullOrWhiteSpace(chord))
        {
            invalidPart = "(empty)";
            return false;
        }

        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            invalidPart = "(empty)";
            return false;
        }

        foreach (var part in parts)
        {
            if (!TryResolveVirtualKey(part, out _))
            {
                invalidPart = part;
                return false;
            }
        }
        return true;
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

    public void Dispose()
    {
        SetHighResolutionTiming(false);
    }
}
