using System.Collections.Concurrent;
using GeminiDesktop.Host;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

public sealed record DisplayFrameEvent(
    long Generation,
    long TimestampMs,
    int MonitorIndex,
    long DirtyAreaPx,
    Win32.RECT DirtyUnionRect,
    string Backend);

/// <summary>
/// Coalesced event + bounded-polling wakeup subscription for UIA or visual changes.
/// Keeps event callbacks lock-free and sub-microsecond, coalesces rapid bursts into a single pulse,
/// and removes handlers deterministically on Dispose().
/// </summary>
public sealed class CoalescedChangeSubscription : IDisposable
{
    private readonly SemaphoreSlim _pulse = new(0, 1);
    private readonly Action? _onUnsubscribe;
    private int _signaled;
    private int _disposed;
    private int _receivedCallbacks;

    public bool IsActive => Volatile.Read(ref _disposed) == 0;
    public int ReceivedCallbackCount => Volatile.Read(ref _receivedCallbacks);

    public CoalescedChangeSubscription(Action? onUnsubscribe = null)
    {
        _onUnsubscribe = onUnsubscribe;
    }

    public void SignalFromCallback()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Interlocked.Increment(ref _receivedCallbacks);
        if (Interlocked.Exchange(ref _signaled, 1) == 0)
        {
            try { _pulse.Release(); } catch { }
        }
    }

    public async Task<bool> WaitForSignalOrPollSliceAsync(IMonotonicClock clock, int maxSliceMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (TryConsumePendingSignal())
            return true;

        if (maxSliceMs <= 0)
            return false;

        // When running under real SystemMonotonicClock, wait asynchronously on _pulse up to maxSliceMs;
        // when running under FakeMonotonicClock in unit tests, check immediately or advance fake clock slice cleanly.
        if (clock is SystemMonotonicClock)
        {
            bool pulsed = await _pulse.WaitAsync(maxSliceMs, ct);
            if (pulsed)
                Interlocked.Exchange(ref _signaled, 0);
            return pulsed;
        }

        await clock.DelayAsync(maxSliceMs, ct);
        return TryConsumePendingSignal();
    }

    internal bool TryConsumePendingSignal()
    {
        if (Interlocked.Exchange(ref _signaled, 0) == 1)
        {
            while (_pulse.CurrentCount > 0)
            {
                try { _pulse.Wait(0); } catch { break; }
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Waits for EITHER a UIA event signal OR a display-broker change signal, with a bounded polling slice fallback.
    /// </summary>
    public static async Task<bool> WaitForAnySignalOrPollSliceAsync(
        IMonotonicClock clock,
        CoalescedChangeSubscription? first,
        CoalescedChangeSubscription? second,
        int maxSliceMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((first?.TryConsumePendingSignal() ?? false) || (second?.TryConsumePendingSignal() ?? false))
            return true;

        if (first == null && second == null)
        {
            if (maxSliceMs > 0)
                await clock.DelayAsync(maxSliceMs, ct);
            return false;
        }
        if (second == null)
            return await first!.WaitForSignalOrPollSliceAsync(clock, maxSliceMs, ct);
        if (first == null)
            return await second.WaitForSignalOrPollSliceAsync(clock, maxSliceMs, ct);

        if (maxSliceMs <= 0)
            return false;

        if (clock is SystemMonotonicClock)
        {
            using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t1 = first.WaitForSignalOrPollSliceAsync(clock, maxSliceMs, sliceCts.Token);
            var t2 = second.WaitForSignalOrPollSliceAsync(clock, maxSliceMs, sliceCts.Token);
            var winner = await Task.WhenAny(t1, t2);
            sliceCts.Cancel();
            try { await Task.WhenAll(t1, t2); } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            return winner.Status == TaskStatus.RanToCompletion && winner.Result;
        }

        await clock.DelayAsync(maxSliceMs, ct);
        bool woke1 = first.TryConsumePendingSignal();
        bool woke2 = second.TryConsumePendingSignal();
        return woke1 || woke2;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _onUnsubscribe?.Invoke(); } catch { }
        try { _pulse.Dispose(); } catch { }
    }
}

/// <summary>
/// Single capture/observation owner per monitored display with a bounded in-memory ring buffer
/// of timestamped frame generations so concurrent captures, waits, and observers never consume
/// one another's dirty-rect updates. Performs zero disk writes and stops completely when idle/paused.
/// </summary>
public sealed class DisplayObservationBroker : IDisposable
{
    public const int RingCapacity = 16;

    private sealed class MonitorRing
    {
        public readonly object Sync = new();
        public long LatestGeneration;
        public long? LastSourceGeneration;
        public readonly List<DisplayFrameEvent> Events = new(RingCapacity);
        public readonly HashSet<CoalescedChangeSubscription> Subscribers = new();
        public readonly List<Action<bool>> StatusListeners = new();
        public int ActiveObserverScopes;
        public int TotalPolls;
    }

    private readonly ConcurrentDictionary<int, MonitorRing> _rings = new();
    private readonly IMonotonicClock _clock;
    private bool _disposed;

    public DisplayObservationBroker(IMonotonicClock clock)
    {
        _clock = clock;
    }

    public long GetLatestGeneration(int monitorIndex)
    {
        if (!_rings.TryGetValue(monitorIndex, out var ring))
            return 0;
        lock (ring.Sync)
            return ring.LatestGeneration;
    }

    public int GetTotalPolls(int monitorIndex)
    {
        if (!_rings.TryGetValue(monitorIndex, out var ring))
            return 0;
        lock (ring.Sync)
            return ring.TotalPolls;
    }

    public bool IsObserving(int monitorIndex)
    {
        if (_disposed || !_rings.TryGetValue(monitorIndex, out var ring))
            return false;
        lock (ring.Sync)
            return ring.ActiveObserverScopes > 0 && ring.Subscribers.Count > 0;
    }

    /// <summary>
    /// Starts a scoped in-memory observer subscription on a display. Disposing the returned subscription
    /// unsubscribes immediately (on completion, pause, takeover, ESC, disconnect, or disposal).
    /// </summary>
    public CoalescedChangeSubscription SubscribeScoped(int monitorIndex, Action<bool>? onStatusChanged = null)
    {
        if (_disposed)
            return new CoalescedChangeSubscription();

        var ring = _rings.GetOrAdd(monitorIndex, _ => new MonitorRing());
        CoalescedChangeSubscription? sub = null;
        sub = new CoalescedChangeSubscription(() =>
        {
            bool stillActive;
            Action<bool>[] listeners;
            lock (ring.Sync)
            {
                if (sub != null)
                    ring.Subscribers.Remove(sub);
                ring.ActiveObserverScopes = Math.Max(0, ring.ActiveObserverScopes - 1);
                stillActive = ring.ActiveObserverScopes > 0;
                listeners = ring.StatusListeners.ToArray();
                if (!stillActive)
                    ring.StatusListeners.Clear();
            }
            foreach (var l in listeners)
            {
                try { l(stillActive); } catch { }
            }
        });

        Action<bool>[] currentListeners;
        lock (ring.Sync)
        {
            ring.ActiveObserverScopes++;
            ring.Subscribers.Add(sub);
            if (onStatusChanged != null)
                ring.StatusListeners.Add(onStatusChanged);
            currentListeners = ring.StatusListeners.ToArray();
        }
        foreach (var l in currentListeners)
        {
            try { l(true); } catch { }
        }
        return sub;
    }

    /// <summary>
    /// Stops all active subscriptions across all monitors immediately (e.g. on Pause, Takeover, ESC, Disconnect, Idle, Dispose).
    /// </summary>
    public void StopAllScopes()
    {
        foreach (var ring in _rings.Values)
        {
            CoalescedChangeSubscription[] subs;
            lock (ring.Sync)
            {
                subs = ring.Subscribers.ToArray();
                ring.Subscribers.Clear();
                ring.ActiveObserverScopes = 0;
            }
            foreach (var s in subs)
                s.Dispose();
        }
    }

    /// <summary>
    /// Single owner poll/publish entry point: records a poll ONLY when active work is authorized,
    /// coalesces updates by monitor and optional source generation into a bounded in-memory ring,
    /// and notifies all scoped subscribers without consuming changes for other readers.
    /// </summary>
    public DisplayFrameEvent? PublishChange(
        MonitorInfoDto monitor,
        long dirtyAreaPx,
        Win32.RECT dirtyUnionRect,
        string backend,
        long? sourceGeneration = null)
    {
        if (_disposed) return null;
        var ring = _rings.GetOrAdd(monitor.Index, _ => new MonitorRing());
        DisplayFrameEvent evt;
        CoalescedChangeSubscription[] subscribers;

        var clampedRect = new Win32.RECT
        {
            Left = Math.Clamp(dirtyUnionRect.Left, 0, Math.Max(0, monitor.Width)),
            Top = Math.Clamp(dirtyUnionRect.Top, 0, Math.Max(0, monitor.Height)),
            Right = Math.Clamp(dirtyUnionRect.Right, 0, Math.Max(0, monitor.Width)),
            Bottom = Math.Clamp(dirtyUnionRect.Bottom, 0, Math.Max(0, monitor.Height))
        };

        lock (ring.Sync)
        {
            ring.TotalPolls++;
            if (dirtyAreaPx <= 0)
                return null;

            long nowMs = _clock.ElapsedMs;
            if (sourceGeneration.HasValue &&
                ring.LastSourceGeneration.HasValue &&
                ring.LastSourceGeneration.Value == sourceGeneration.Value &&
                ring.Events.Count > 0)
            {
                var prev = ring.Events[^1];
                var merged = new Win32.RECT
                {
                    Left = Math.Min(prev.DirtyUnionRect.Left, clampedRect.Left),
                    Top = Math.Min(prev.DirtyUnionRect.Top, clampedRect.Top),
                    Right = Math.Max(prev.DirtyUnionRect.Right, clampedRect.Right),
                    Bottom = Math.Max(prev.DirtyUnionRect.Bottom, clampedRect.Bottom)
                };
                long mergedArea = Math.Max(prev.DirtyAreaPx, Math.Max(dirtyAreaPx, (long)Math.Max(0, merged.Width) * Math.Max(0, merged.Height)));
                evt = prev with { TimestampMs = nowMs, DirtyAreaPx = mergedArea, DirtyUnionRect = merged, Backend = backend };
                ring.Events[^1] = evt;
            }
            else
            {
                long gen = ++ring.LatestGeneration;
                ring.LastSourceGeneration = sourceGeneration;
                evt = new DisplayFrameEvent(gen, nowMs, monitor.Index, dirtyAreaPx, clampedRect, backend);
                if (ring.Events.Count >= RingCapacity)
                    ring.Events.RemoveAt(0);
                ring.Events.Add(evt);
            }
            subscribers = ring.Subscribers.ToArray();
        }

        foreach (var sub in subscribers)
            sub.SignalFromCallback();

        return evt;
    }

    public int GetBufferedEventCount(int monitorIndex)
    {
        if (!_rings.TryGetValue(monitorIndex, out var ring))
            return 0;
        lock (ring.Sync)
            return ring.Events.Count;
    }

    /// <summary>
    /// Non-destructive consumer read: returns all changes after sinceGeneration (and their union dirty rect)
    /// without removing them for other concurrent consumers!
    /// </summary>
    public (bool HasChanges, long LatestGeneration, long TotalDirtyAreaPx, Win32.RECT? UnionDirtyRect) ReadChangesSince(
        MonitorInfoDto monitor,
        long sinceGeneration)
    {
        if (!_rings.TryGetValue(monitor.Index, out var ring))
            return (false, 0, 0, null);

        lock (ring.Sync)
        {
            if (ring.LatestGeneration <= sinceGeneration || ring.Events.Count == 0)
                return (false, ring.LatestGeneration, 0, null);

            var oldest = ring.Events[0];
            if (sinceGeneration > 0 && sinceGeneration < oldest.Generation - 1)
            {
                // Consumer lagged past bounded ring capacity -> report full authorized monitor rect
                return (true, ring.LatestGeneration, (long)monitor.Width * monitor.Height,
                    new Win32.RECT { Left = 0, Top = 0, Right = monitor.Width, Bottom = monitor.Height });
            }

            long totalArea = 0;
            int minL = int.MaxValue, minT = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
            bool any = false;

            foreach (var e in ring.Events)
            {
                if (e.Generation <= sinceGeneration) continue;
                any = true;
                totalArea += e.DirtyAreaPx;
                minL = Math.Min(minL, e.DirtyUnionRect.Left);
                minT = Math.Min(minT, e.DirtyUnionRect.Top);
                maxR = Math.Max(maxR, e.DirtyUnionRect.Right);
                maxB = Math.Max(maxB, e.DirtyUnionRect.Bottom);
            }

            if (!any)
                return (false, ring.LatestGeneration, 0, null);

            var union = new Win32.RECT
            {
                Left = Math.Clamp(minL, 0, monitor.Width),
                Top = Math.Clamp(minT, 0, monitor.Height),
                Right = Math.Clamp(maxR, 0, monitor.Width),
                Bottom = Math.Clamp(maxB, 0, monitor.Height)
            };
            return (true, ring.LatestGeneration, totalArea, union);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAllScopes();
        _rings.Clear();
    }
}

/// <summary>
/// P6.5: Read-only next-step target candidate predictor.
/// Precomputes candidates for ONLY the immediately next batch step from the latest authorized observation,
/// discarding them automatically on any session, generation, monitor, or window change, and never pre-acting.
/// </summary>
public sealed class NextStepTargetPredictor
{
    public sealed record PredictionEntry(
        long SessionId,
        long UiGeneration,
        int MonitorIndex,
        long ForegroundWindowHandle,
        int NextStepIndex,
        IReadOnlyList<UiElementInfo> PrecomputedUiaCandidates,
        IReadOnlyList<OcrPhraseSpan> PrecomputedOcrCandidates,
        long MutationVersion = 0,
        long BrokerGeneration = 0,
        ScreenCaptureResult? SourceSnapshot = null);

    private PredictionEntry? _current;
    public int PrecomputeCount { get; private set; }
    public int CacheHitCount { get; private set; }
    public int DiscardedStaleCount { get; private set; }

    public PredictionEntry? Current => _current;

    public void Clear() => _current = null;

    public void PrecomputeForNextStepOnly(
        long sessionId,
        long uiGeneration,
        int monitorIndex,
        long fgWindowHandle,
        int nextStepIndex,
        string? elementName,
        string? automationId,
        string? controlType,
        string? textQuery,
        IReadOnlyList<UiElementInfo> authorizedUia,
        IReadOnlyList<OcrLineInfo> authorizedOcr,
        long mutationVersion = 0,
        long brokerGeneration = 0,
        ScreenCaptureResult? sourceSnapshot = null)
    {
        _current = null;
        if (string.IsNullOrWhiteSpace(elementName) &&
            string.IsNullOrWhiteSpace(automationId) &&
            string.IsNullOrWhiteSpace(controlType) &&
            string.IsNullOrWhiteSpace(textQuery))
        {
            return;
        }

        var uiaMatches = (!string.IsNullOrWhiteSpace(elementName) || !string.IsNullOrWhiteSpace(automationId) || !string.IsNullOrWhiteSpace(controlType))
            ? TargetResolutionEngine.FindStrictUiaMatches(authorizedUia, elementName, automationId, controlType)
            : new List<UiElementInfo>();

        string? ocrQ = !string.IsNullOrWhiteSpace(textQuery) ? textQuery : elementName;
        var ocrMatches = (!string.IsNullOrWhiteSpace(ocrQ) && string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(controlType))
            ? TargetResolutionEngine.FindStrictOcrMatches(authorizedOcr, ocrQ!)
            : new List<OcrPhraseSpan>();

        if (uiaMatches.Count == 0 && ocrMatches.Count == 0)
            return;

        _current = new PredictionEntry(
            sessionId,
            uiGeneration,
            monitorIndex,
            fgWindowHandle,
            nextStepIndex,
            uiaMatches,
            ocrMatches,
            mutationVersion,
            brokerGeneration,
            sourceSnapshot);
        PrecomputeCount++;
    }

    public bool TryTakeValidPrediction(
        long currentSessionId,
        long currentUiGeneration,
        int currentMonitorIndex,
        long currentFgWindowHandle,
        int stepIndex,
        out PredictionEntry? entry,
        long currentMutationVersion = 0,
        long currentBrokerGeneration = 0)
    {
        var snap = _current;
        _current = null;

        if (snap == null)
        {
            entry = null;
            return false;
        }

        if (snap.SessionId != currentSessionId ||
            snap.UiGeneration != currentUiGeneration ||
            snap.MutationVersion != currentMutationVersion ||
            snap.BrokerGeneration != currentBrokerGeneration ||
            snap.MonitorIndex != currentMonitorIndex ||
            (snap.ForegroundWindowHandle != 0 && currentFgWindowHandle != 0 && snap.ForegroundWindowHandle != currentFgWindowHandle) ||
            snap.NextStepIndex != stepIndex)
        {
            DiscardedStaleCount++;
            entry = null;
            return false;
        }

        CacheHitCount++;
        entry = snap;
        return true;
    }
}
