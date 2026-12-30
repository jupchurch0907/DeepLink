using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;

namespace DeepLink.Tests;

internal sealed class FakeDroppingWireConnector : IIpcWireConnector
{
    public int SubmitDispatches { get; private set; }
    public int HostRestarts { get; set; }
    public string HostInstanceId { get; set; } = "host-gen-1";
    public int AdvertisedProtocolVersion { get; set; } = 2;
    public bool DropReplyOnSubmit { get; set; } = true;
    public bool MalformedReplyOnSubmit { get; set; }
    public bool RecordKnownCompletionInHostLedger { get; set; }
    public bool SimulateHostRestartBeforeQuery { get; set; }

    private readonly HashSet<string> _completedRequestIds = new(StringComparer.Ordinal);

    public Task<IIpcWireChannel> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IIpcWireChannel>(new Channel(this));
    }

    private sealed class Channel : IIpcWireChannel
    {
        private readonly FakeDroppingWireConnector _owner;
        private readonly Queue<string?> _replies = new();
        private bool _connected = true;

        public Channel(FakeDroppingWireConnector owner)
        {
            _owner = owner;
        }

        public bool IsConnected => _connected;

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_connected) throw new IOException("Pipe broken.");

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string cmd = root.TryGetProperty("command", out var c) ? (c.GetString() ?? "") : "";
            string reqId = root.TryGetProperty("requestId", out var r) ? (r.GetString() ?? "") : "";

            if (cmd == "hello")
            {
                if (_owner.AdvertisedProtocolVersion < 2)
                {
                    // Simulate legacy v1.6.0 host rejecting unknown command "hello" with protocolVersion omitted (0)
                    _replies.Enqueue("{\"ok\":false,\"error\":\"Unknown command: 'hello'.\"}");
                }
                else
                {
                    _replies.Enqueue(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        text = "hello",
                        protocolVersion = _owner.AdvertisedProtocolVersion,
                        hostInstanceId = _owner.HostInstanceId,
                        sessionId = 1
                    }));
                }
                return Task.CompletedTask;
            }

            if (cmd == "query_request")
            {
                if (_owner.SimulateHostRestartBeforeQuery)
                {
                    _owner.HostInstanceId = "host-gen-restarted-2";
                }

                bool known = _owner.RecordKnownCompletionInHostLedger &&
                             !_owner.SimulateHostRestartBeforeQuery &&
                             !string.IsNullOrEmpty(reqId) &&
                             _owner._completedRequestIds.Contains(reqId);

                _replies.Enqueue(JsonSerializer.Serialize(new
                {
                    ok = known,
                    knownCompleted = known,
                    text = known ? "Executed Click Submit." : null,
                    error = known ? null : "OUTCOME_UNKNOWN: Request not recorded.",
                    protocolVersion = _owner.AdvertisedProtocolVersion,
                    hostInstanceId = _owner.HostInstanceId,
                    sessionId = 1
                }));
                return Task.CompletedTask;
            }

            if (cmd is "click" or "run_actions")
            {
                _owner.SubmitDispatches++;
                if (_owner.RecordKnownCompletionInHostLedger && !string.IsNullOrEmpty(reqId))
                    _owner._completedRequestIds.Add(reqId);

                if (_owner.MalformedReplyOnSubmit)
                {
                    _replies.Enqueue("{broken-json");
                    return Task.CompletedTask;
                }

                if (_owner.DropReplyOnSubmit)
                {
                    _connected = false;
                    _replies.Enqueue(null); // Simulate pipe drop right after host executed Submit!
                    return Task.CompletedTask;
                }

                _replies.Enqueue(JsonSerializer.Serialize(new
                {
                    ok = true,
                    text = "Executed Click Submit.",
                    protocolVersion = _owner.AdvertisedProtocolVersion,
                    hostInstanceId = _owner.HostInstanceId,
                    sessionId = 1
                }));
                return Task.CompletedTask;
            }

            _replies.Enqueue(JsonSerializer.Serialize(new
            {
                ok = true,
                text = "OK",
                protocolVersion = _owner.AdvertisedProtocolVersion,
                hostInstanceId = _owner.HostInstanceId,
                sessionId = 1
            }));
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_replies.Count == 0)
            {
                _connected = false;
                return Task.FromResult<string?>(null);
            }
            var next = _replies.Dequeue();
            if (next == null) _connected = false;
            return Task.FromResult(next);
        }

        public void Dispose() => _connected = false;
    }
}

internal sealed class StreamingLineReader : TextReader
{
    private readonly BlockingCollection<string?> _lines = new();

    public void EnqueueLine(string line) => _lines.Add(line);
    public void CompleteEof() => _lines.CompleteAdding();

    public override string? ReadLine() =>
        _lines.TryTake(out var item, Timeout.Infinite) ? item : null;

    public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        return new ValueTask<string?>(Task.Run(() =>
        {
            try
            {
                if (_lines.TryTake(out var item, Timeout.Infinite, cancellationToken))
                    return item;
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }, cancellationToken));
    }
}

internal static class P3ReliabilityAndStopTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P3.1_DroppedOrMalformedReplyNeverReplaysSubmit_ReportsOutcomeUnknownOrKnownAndDetectsOldHost",
            DroppedOrMalformedReplyNeverReplaysSubmit_ReportsOutcomeUnknownOrKnownAndDetectsOldHostAsync);
        yield return ("P3.2_CancelDuringWait_AndDisconnectMidBatch_StopSubsequentWritesImmediately",
            CancelDuringWait_AndDisconnectMidBatch_StopSubsequentWritesImmediatelyAsync);
        yield return ("P3.3_ObserverModeWithWriteQueued_BlocksQueuedWrite_AndSecondClientCannotStealOrClearStop",
            ObserverModeWithWriteQueued_BlocksQueuedWrite_AndSecondClientCannotStealOrClearStopAsync);
        yield return ("P3.4_WindowAliasNormalization_ObserverModeHostEnforcement_AndMissingWindowExplicitFailure",
            WindowAliasNormalization_ObserverModeHostEnforcement_AndMissingWindowExplicitFailureAsync);
    }

    private static async Task DroppedOrMalformedReplyNeverReplaysSubmit_ReportsOutcomeUnknownOrKnownAndDetectsOldHostAsync()
    {
        // 1. Dropped reply after Submit (with auto-start enabled!) -> MUST record 1 dispatch (never 2+) and return OUTCOME_UNKNOWN
        {
            int launchAttempts = 0;
            var wire = new FakeDroppingWireConnector
            {
                DropReplyOnSubmit = true,
                RecordKnownCompletionInHostLedger = false
            };
            using var transport = new NamedPipeIpcClientTransport(
                "GeminiDesktop.IPC.Test.P3Drop1",
                allowAutoStart: true,
                connectTimeoutMs: 100,
                responseTimeoutMs: 500,
                connector: wire,
                hostLauncher: () => { launchAttempts++; return true; });

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_click", new
            {
                element_name = "Submit",
                see_after = false
            });

            AssertEx.Equal(1, wire.SubmitDispatches, "Lost reply after Submit must NEVER replay the click");
            AssertEx.Equal(0, launchAttempts, "Lost reply after write must not spawn/re-run outer auto-start replay loop");
            AssertEx.True(res.IsError, $"Expected uncertainty failure when reply dropped: {res.Text}");
            AssertEx.Contains("OUTCOME_UNKNOWN", res.Text, "Expected OUTCOME_UNKNOWN error code");
        }

        // 2. Dropped reply when host restarted before status check -> still 1 dispatch and OUTCOME_UNKNOWN
        {
            var wire = new FakeDroppingWireConnector
            {
                DropReplyOnSubmit = true,
                RecordKnownCompletionInHostLedger = true,
                SimulateHostRestartBeforeQuery = true
            };
            using var transport = new NamedPipeIpcClientTransport(
                "GeminiDesktop.IPC.Test.P3DropRestart",
                allowAutoStart: true,
                connectTimeoutMs: 100,
                responseTimeoutMs: 500,
                connector: wire,
                hostLauncher: () => true);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_click", new
            {
                element_name = "Submit",
                see_after = false
            });

            AssertEx.Equal(1, wire.SubmitDispatches, "Host restart after Submit must record at most 1 dispatch");
            AssertEx.True(res.IsError, "Host restart wipes in-memory certainty -> must report isError=true");
            AssertEx.Contains("OUTCOME_UNKNOWN", res.Text, "Expected OUTCOME_UNKNOWN after host restart");
        }

        // 3. Dropped reply when completion IS independently known by the same running host ledger -> 1 dispatch, verified completion
        {
            var wire = new FakeDroppingWireConnector
            {
                DropReplyOnSubmit = true,
                RecordKnownCompletionInHostLedger = true,
                SimulateHostRestartBeforeQuery = false
            };
            using var transport = new NamedPipeIpcClientTransport(
                "GeminiDesktop.IPC.Test.P3Known",
                allowAutoStart: true,
                connectTimeoutMs: 100,
                responseTimeoutMs: 500,
                connector: wire,
                hostLauncher: () => true);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_click", new
            {
                element_name = "Submit",
                see_after = false
            });

            AssertEx.Equal(1, wire.SubmitDispatches, "Known completion query must never replay Submit");
            AssertEx.False(res.IsError, $"Independently known completion on same host should recover cleanly: {res.Text}");
            AssertEx.Contains("Executed Click Submit", res.Text, "Expected recovered completion summary");
        }

        // 4. Malformed reply after Submit -> 1 dispatch, OUTCOME_UNKNOWN
        {
            var wire = new FakeDroppingWireConnector
            {
                DropReplyOnSubmit = false,
                MalformedReplyOnSubmit = true,
                RecordKnownCompletionInHostLedger = false
            };
            using var transport = new NamedPipeIpcClientTransport(
                "GeminiDesktop.IPC.Test.P3Malformed",
                allowAutoStart: true,
                connectTimeoutMs: 100,
                responseTimeoutMs: 500,
                connector: wire,
                hostLauncher: () => true);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_click", new
            {
                element_name = "Submit",
                see_after = false
            });

            AssertEx.Equal(1, wire.SubmitDispatches, "Malformed reply must never replay Submit");
            AssertEx.True(res.IsError, "Malformed reply without ledger confirmation must return error");
            AssertEx.Contains("OUTCOME_UNKNOWN", res.Text, "Expected OUTCOME_UNKNOWN on malformed reply");
        }

        // 5. Older incompatible v1.6.0 host detected before dispatching mutation -> 0 dispatches!
        {
            var wire = new FakeDroppingWireConnector
            {
                AdvertisedProtocolVersion = 0
            };
            using var transport = new NamedPipeIpcClientTransport(
                "GeminiDesktop.IPC.Test.P3LegacyHost",
                allowAutoStart: false,
                connectTimeoutMs: 100,
                responseTimeoutMs: 500,
                connector: wire);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_click", new
            {
                element_name = "Submit",
                see_after = false
            });

            AssertEx.Equal(0, wire.SubmitDispatches, "Incompatible older host must be detected before dispatching Submit");
            AssertEx.True(res.IsError, "Incompatible older host must return isError=true");
            AssertEx.Contains("INCOMPATIBLE_HOST", res.Text, "Expected INCOMPATIBLE_HOST diagnostic");
        }
    }

    private static async Task CancelDuringWait_AndDisconnectMidBatch_StopSubsequentWritesImmediatelyAsync()
    {
        // A. MCP notifications/cancelled sent on stdin while batch is inside wait_for MUST abort wait & block trailing click
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Submit",
                ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
            });

            var enteredWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledByHostSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fallbackRelease = new CancellationTokenSource(500);
            rig.Clock.AsyncDelayHook = async (_, ct) =>
            {
                enteredWait.TrySetResult();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, fallbackRelease.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, linked.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancelledByHostSignal.TrySetResult(true);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    cancelledByHostSignal.TrySetResult(false);
                }
            };

            var stdin = new StreamingLineReader();
            var stdout = new StringWriter();
            var streamTask = McpStdioServer.RunStreamAsync(stdin, stdout, rig.Transport);

            var batchCall = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 77,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desktop_run_actions",
                    ["arguments"] = JsonSerializer.SerializeToNode(new
                    {
                        screenshot_after = false,
                        steps = new object[]
                        {
                            new { action = "wait_for", text = "ReadyToSubmit", timeout_ms = 5000 },
                            new { action = "click", element_name = "Submit" }
                        }
                    })
                }
            };
            stdin.EnqueueLine(batchCall.ToJsonString());

            await enteredWait.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Send MCP cancellation notification while id=77 is blocked in wait_for (with stdin still open!)
            var cancelNotif = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/cancelled",
                ["params"] = new JsonObject
                {
                    ["requestId"] = 77,
                    ["reason"] = "User cancelled request"
                }
            };
            stdin.EnqueueLine(cancelNotif.ToJsonString());

            bool cancelledBeforeFallback = await cancelledByHostSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));

            stdin.CompleteEof();
            await streamTask.WaitAsync(TimeSpan.FromSeconds(2));

            AssertEx.True(cancelledBeforeFallback, "MCP notifications/cancelled must abort in-flight wait immediately without waiting for timeout or _execLock");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Cancelled batch wait must execute ZERO trailing clicks");
        }

        // B. Client disconnect mid-batch MUST abort remaining steps (Step 1 click runs, Step 2 wait disconnects, Step 3 click NEVER runs)
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "StepOne",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "StepThree",
                ScreenX = 400, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 216
            });

            var enteredMidBatchWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fallbackCts = new CancellationTokenSource(400);
            rig.Clock.AsyncDelayHook = async (ms, ct) =>
            {
                if (ms >= 200)
                {
                    enteredMidBatchWait.TrySetResult();
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, fallbackCts.Token);
                    try { await Task.Delay(Timeout.Infinite, linked.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    ct.ThrowIfCancellationRequested();
                }
            };

            var clientA = rig.CreateClientTransport("client-owner-A");
            var stdin = new StreamingLineReader();
            var stdout = new StringWriter();
            var streamTask = McpStdioServer.RunStreamAsync(stdin, stdout, clientA);

            var batchCall = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 88,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desktop_run_actions",
                    ["arguments"] = JsonSerializer.SerializeToNode(new
                    {
                        screenshot_after = false,
                        steps = new object[]
                        {
                            new { action = "click", element_name = "StepOne" },
                            new { action = "wait", ms = 500 },
                            new { action = "click", element_name = "StepThree" }
                        }
                    })
                }
            };
            stdin.EnqueueLine(batchCall.ToJsonString());

            await enteredMidBatchWait.Task.WaitAsync(TimeSpan.FromSeconds(2));
            AssertEx.Equal(1, rig.Input.Actions.Count, "StepOne click should have executed before mid-batch wait");

            // Simulate client disconnect (stdin EOF) mid-batch!
            stdin.CompleteEof();
            await streamTask.WaitAsync(TimeSpan.FromSeconds(2));

            AssertEx.Equal(1, rig.Input.Actions.Count, "Client disconnect mid-batch MUST prevent StepThree click from executing");
        }
    }

    private static async Task ObserverModeWithWriteQueued_BlocksQueuedWrite_AndSecondClientCannotStealOrClearStopAsync()
    {
        // A. Enabling Observer Mode while a write is ALREADY queued behind _execLock must block the queued write!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
                ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
            });

            var firstReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            rig.Clock.AsyncDelayHook = async (_, ct) =>
            {
                firstReadEntered.TrySetResult();
                await releaseFirstRead.Task.WaitAsync(ct);
            };

            // 1) Start a read-only wait that holds _execLock
            var holdingTask = rig.CallMcpToolAsync("desktop_wait_for", new
            {
                text = "NeverAppears",
                timeout_ms = 300,
                see_after = false
            });
            await firstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // 2) Queue a mutating click WHILE ReadOnlyObserverMode is still false!
            var queuedWriteTask = Task.Run(() => rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "Save",
                see_after = false
            }));
            await Task.Delay(50); // Ensure queuedWriteTask passed pre-lock check and is waiting on _execLock

            // 3) User turns ON Read-Only Observer Mode while write is queued!
            rig.Controller.ReadOnlyObserverMode = true;

            // Release the holding read
            rig.Clock.AsyncDelayHook = null;
            releaseFirstRead.TrySetResult();

            await holdingTask;
            var writeRes = await queuedWriteTask;

            AssertEx.True(writeRes.IsError, $"Queued write must fail when Observer Mode was enabled before dispatch: {writeRes.Text}");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Zero writes may execute after Observer Mode activation");
        }

        // B. Second client cannot steal an active/paused session or clear its ESC stop state
        {
            using var rig = new HeadlessTestRig();
            rig.Controller.RequireManualResumeAfterEsc = true;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
                ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
            });

            var clientA = rig.CreateClientTransport("client-A");
            var clientB = rig.CreateClientTransport("client-B");

            var startA = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientA, "desktop_start_session", new { task_label = "Client A work" });
            AssertEx.False(startA.IsError, $"Client A should start session: {startA.Text}");

            // Client B attempts to click, start_session, and end_session while Client A owns the session
            var clickB = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientB, "desktop_click", new { element_name = "Save", see_after = false });
            AssertEx.True(clickB.IsError, $"Client B must not hijack Client A's active session: {clickB.Text}");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Client B must dispatch zero inputs");

            var stealStartB = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientB, "desktop_start_session", new { task_label = "Client B hijack" });
            AssertEx.True(stealStartB.IsError, $"Client B must not overwrite Client A's session via start_session: {stealStartB.Text}");

            var stealEndB = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientB, "desktop_end_session", new { });
            AssertEx.True(stealEndB.IsError, $"Client B must not end Client A's session: {stealEndB.Text}");
            AssertEx.Equal(SessionState.Active, rig.Controller.State, "Client A's session must remain Active");

            // Now trigger physical ESC stop -> Client B cannot clear or bypass AbortedByEsc!
            rig.Hooks.TriggerEsc();
            AssertEx.Equal(SessionState.AbortedByEsc, rig.Controller.State, "Expected AbortedByEsc");

            var clearEndB = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientB, "desktop_end_session", new { });
            AssertEx.True(clearEndB.IsError, "Client B must not clear ESC stop state via end_session");
            AssertEx.Equal(SessionState.AbortedByEsc, rig.Controller.State, "Stop state must remain AbortedByEsc");

            var clearStartB = await HeadlessTestRig.CallMcpToolWithTransportAsync(clientB, "desktop_start_session", new { });
            AssertEx.True(clearStartB.IsError, "Client B must not clear ESC stop state via start_session");
            AssertEx.Equal(SessionState.AbortedByEsc, rig.Controller.State, "Stop state must remain AbortedByEsc");
        }
    }

    private static async Task WindowAliasNormalization_ObserverModeHostEnforcement_AndMissingWindowExplicitFailureAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Windows.Add(new WindowInfoDto
        {
            Handle = 2002,
            Title = "Secondary Notes",
            ProcessName = "notepad",
            ProcessId = 777,
            MonitorIndex = 1,
            IsForeground = false,
            IsMinimized = false,
            X = 200, Y = 200, Width = 800, Height = 600,
            ZOrder = 1
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
        });
        rig.Inspection.DirectInvokeHandler = (_, _) => (true, "Invoke");
        rig.Inspection.DirectSetValueHandler = (_, _, _) => true;
        rig.Input.ClipboardText = "original-user-clipboard";

        rig.Controller.ReadOnlyObserverMode = true;

        // 1. desktop_windows with window_action='focus' (alias!) MUST be blocked in Observer Mode!
        var winFocus = await rig.CallMcpToolAsync("desktop_windows", new
        {
            window_action = "focus",
            title = "Secondary Notes"
        });
        AssertEx.True(winFocus.IsError, $"window_action='focus' must be blocked in Observer Mode: {winFocus.Text}");
        AssertEx.Contains("READ_ONLY_OBSERVER_MODE", winFocus.Text, "Expected READ_ONLY_OBSERVER_MODE");
        AssertEx.False(rig.Inspection.Windows.First(w => w.Handle == 2002).IsForeground, "Secondary Notes must NOT be focused in Observer Mode");

        // 2. Named capture desktop_see_screen(window_title='Secondary Notes', focus_window=true) MUST NOT focus/restore/move in Observer Mode!
        var namedSee = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            window_title = "Secondary Notes",
            focus_window = true,
            include_image = false
        });
        AssertEx.False(namedSee.IsError, $"Read-only observation of visible window should succeed without focusing it: {namedSee.Text}");
        AssertEx.False(rig.Inspection.Windows.First(w => w.Handle == 2002).IsForeground, "Named capture in Observer Mode must NEVER focus window");

        // 3. Minimized window during Observer Mode cannot be restored -> explicit failure!
        rig.Inspection.Windows.First(w => w.Handle == 2002).IsMinimized = true;
        var minSee = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            window_title = "Secondary Notes",
            include_image = false
        });
        AssertEx.True(minSee.IsError, $"Minimized window in Observer Mode must fail rather than restoring window: {minSee.Text}");
        AssertEx.True(rig.Inspection.Windows.First(w => w.Handle == 2002).IsMinimized, "Window must remain minimized");

        // 4. Missing requested window in desktop_see_screen MUST return explicit failure (both in Observer Mode and normal mode)!
        var missingSeeObs = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            window_title = "DoesNotExistAnywhere",
            include_image = false
        });
        AssertEx.True(missingSeeObs.IsError, $"Missing requested window in desktop_see_screen must fail explicitly: {missingSeeObs.Text}");
        AssertEx.Contains("WINDOW_NOT_FOUND", missingSeeObs.Text, "Expected WINDOW_NOT_FOUND");

        // 5. Clipboard write & Direct UIA invoke/set-value MUST be blocked inside the host during Observer Mode!
        var clipWrite = await rig.CallMcpToolAsync("desktop_clipboard", new { action = "write", text = "overwrite" });
        AssertEx.True(clipWrite.IsError, "Clipboard write must be blocked in Observer Mode");
        AssertEx.Equal("original-user-clipboard", rig.Input.ClipboardText, "Clipboard must remain untouched");

        var directClick = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", direct_uia = true });
        AssertEx.True(directClick.IsError, "Direct UIA click must be blocked in Observer Mode");
        AssertEx.Equal(0, rig.Inspection.DirectUiaActions.Count, "Zero direct UIA invocations allowed in Observer Mode");

        var directType = await rig.CallMcpToolAsync("desktop_type", new { element_name = "Save", text = "abc", direct_uia = true });
        AssertEx.True(directType.IsError, "Direct UIA SetValue must be blocked in Observer Mode");
        AssertEx.Equal(0, rig.Inspection.DirectUiaActions.Count, "Zero direct UIA SetValue calls allowed in Observer Mode");

        // Also check missing window in normal (non-Observer) mode returns explicit failure
        rig.Controller.ReadOnlyObserverMode = false;
        var missingSeeNormal = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            window_title = "DoesNotExistAnywhere",
            include_image = false
        });
        AssertEx.True(missingSeeNormal.IsError, $"Missing requested window in normal desktop_see_screen must also fail explicitly: {missingSeeNormal.Text}");
        AssertEx.Contains("WINDOW_NOT_FOUND", missingSeeNormal.Text, "Expected WINDOW_NOT_FOUND");
    }
}
