using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeminiDesktop.Host;
using GeminiDesktop.Models;

namespace GeminiDesktop.Mcp;

/// <summary>
/// Pure JSON-RPC 2.0 MCP stdio server (MCP spec newline-delimited JSON over stdin/stdout).
/// Keeps a persistent per-user Named Pipe connection to the GeminiDesktop GUI Overlay Host
/// for sub-millisecond IPC round-trips, auto-launching the host if not already running.
/// </summary>
public static class McpStdioServer
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<int> RunAsync()
    {
        using var transport = new NamedPipeIpcClientTransport(NamedPipeServer.PipeName, allowAutoStart: true);
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var reader = new StreamReader(stdin, new UTF8Encoding(false));
        using var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true };
        return await RunStreamAsync(reader, writer, transport);
    }

    public static async Task<int> RunStreamAsync(TextReader reader, TextWriter writer, IIpcClientTransport transport, CancellationToken ct = default)
    {
        var inFlight = new ConcurrentDictionary<string, (CancellationTokenSource Cts, string IpcRequestId)>(StringComparer.Ordinal);
        var activeTasks = new ConcurrentDictionary<int, Task>();
        int taskSeq = 0;
        using var stdoutLock = new SemaphoreSlim(1, 1);

        async Task WriteRpcLineAsync(JsonNode node)
        {
            await stdoutLock.WaitAsync(CancellationToken.None);
            try
            {
                await writer.WriteLineAsync(node.ToJsonString());
                await writer.FlushAsync();
            }
            finally
            {
                stdoutLock.Release();
            }
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch
                {
                    break;
                }

                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                string method = string.Empty;
                bool hasId = false;
                string? idKey = null;
                JsonNode? idNode = null;
                string? cancelTargetKey = null;

                try
                {
                    using var peekDoc = JsonDocument.Parse(line);
                    var root = peekDoc.RootElement;
                    if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String)
                        method = m.GetString() ?? string.Empty;

                    if (root.TryGetProperty("id", out var idEl))
                    {
                        hasId = true;
                        idKey = CanonicalizeRpcId(idEl);
                        idNode = JsonNode.Parse(idEl.GetRawText());
                    }

                    if (method == "notifications/cancelled" &&
                        root.TryGetProperty("params", out var cp) &&
                        cp.ValueKind == JsonValueKind.Object)
                    {
                        if (cp.TryGetProperty("requestId", out var rid))
                            cancelTargetKey = CanonicalizeRpcId(rid);
                        else if (cp.TryGetProperty("id", out var cid))
                            cancelTargetKey = CanonicalizeRpcId(cid);
                    }
                }
                catch (Exception ex)
                {
                    await WriteRpcLineAsync(MakeError(null, -32700, $"Parse/server error: {ex.Message}"));
                    continue;
                }

                if (method == "notifications/cancelled")
                {
                    if (!string.IsNullOrEmpty(cancelTargetKey) && inFlight.TryRemove(cancelTargetKey, out var target))
                    {
                        try { target.Cts.Cancel(); } catch { }
                        _ = Task.Run(() => transport.CancelRequestAsync(target.IpcRequestId, CancellationToken.None));
                    }
                    continue;
                }

                if (method == "tools/call" && hasId && idKey != null)
                {
                    string ipcReqId = Guid.NewGuid().ToString("N");
                    var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    inFlight[idKey] = (callCts, ipcReqId);
                    string capturedLine = line;
                    string capturedIdKey = idKey;
                    JsonNode? capturedIdNode = idNode?.DeepClone();
                    int slot = Interlocked.Increment(ref taskSeq);

                    var bgTask = Task.Run(async () =>
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(capturedLine);
                            var respNode = await HandleToolCallAsync(capturedIdNode, doc.RootElement, transport, ipcReqId, callCts.Token);
                            if (!callCts.IsCancellationRequested)
                            {
                                await WriteRpcLineAsync(respNode);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Cancelled via notifications/cancelled or client disconnect
                        }
                        catch (Exception ex)
                        {
                            if (!callCts.IsCancellationRequested)
                            {
                                try { await WriteRpcLineAsync(MakeError(capturedIdNode, -32603, ex.Message)); } catch { }
                            }
                        }
                        finally
                        {
                            inFlight.TryRemove(capturedIdKey, out _);
                            callCts.Dispose();
                            activeTasks.TryRemove(slot, out _);
                        }
                    });
                    activeTasks[slot] = bgTask;
                    continue;
                }

                JsonNode? syncResp = await ProcessJsonRpcLineAsync(line, transport, ct);
                if (syncResp != null)
                {
                    await WriteRpcLineAsync(syncResp);
                }
            }
        }
        finally
        {
            // Client disconnected (stdin EOF) or outer cancellation: stop all active & queued work immediately!
            foreach (var kv in inFlight.ToArray())
            {
                if (inFlight.TryRemove(kv.Key, out var entry))
                {
                    try { entry.Cts.Cancel(); } catch { }
                }
            }

            try { await transport.DisconnectAsync(); } catch { }

            var pending = activeTasks.Values.ToArray();
            if (pending.Length > 0)
            {
                try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromMilliseconds(1500)); } catch { }
            }
        }

        return 0;
    }

    private static string CanonicalizeRpcId(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number => $"n:{el.GetRawText()}",
        JsonValueKind.String => $"s:{el.GetString()}",
        _ => el.GetRawText()
    };

    public static async Task<JsonNode?> ProcessJsonRpcLineAsync(string line, IIpcClientTransport transport, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            string method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()!
                : string.Empty;

            bool hasId = root.TryGetProperty("id", out var idEl);
            JsonNode? idNode = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;

            if (!hasId) return null;

            return method switch
            {
                "initialize" => HandleInitialize(idNode, root),
                "ping" => MakeResult(idNode, new JsonObject()),
                "tools/list" => MakeResult(idNode, new JsonObject { ["tools"] = BuildToolDefinitions() }),
                "tools/call" => await HandleToolCallAsync(idNode, root, transport, Guid.NewGuid().ToString("N"), ct),
                "resources/list" => MakeResult(idNode, new JsonObject { ["resources"] = new JsonArray() }),
                "prompts/list" => MakeResult(idNode, new JsonObject { ["prompts"] = new JsonArray() }),
                _ => MakeError(idNode, -32601, $"Method not found: {method}")
            };
        }
        catch (Exception ex)
        {
            return MakeError(null, -32700, $"Parse/server error: {ex.Message}");
        }
    }

    private static JsonNode HandleInitialize(JsonNode? idNode, JsonElement root)
    {
        string protocolVersion = "2024-11-05";
        if (root.TryGetProperty("params", out var p) &&
            p.TryGetProperty("protocolVersion", out var pv) &&
            pv.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(pv.GetString()))
        {
            protocolVersion = pv.GetString()!;
        }

        var result = new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "deeplink",
                ["version"] = "1.7.4"
            },
            ["instructions"] =
                "DeepLink v1.7.4 controls the user's Windows desktop with GPU DXGI capture, native COM UIA3, native-resolution Windows OCR, glowing monitor frame, custom DeepLink cursor, physical mouse/typing takeover, and global ESC kill-switch. " +
                "FASTEST VERIFIED WORKFLOW: (1) For an authorized, known native control where target and intended result are already clear, skip a separate discovery screenshot and call desktop_run_actions once (e.g. ensure_checked with screenshot_after=true, include_image=false, changes_only=true, ocr=false). Batch only known steps, validate every step before the first write, keep verification local, and stop at decisions requiring user input; reserve deeplink-operator for exploratory multi-turn visual workflows, and never spawn concurrent or recursive desktop operators. " +
                "(2) Use desktop_read_ui for fast zero-image UIA3 discovery when native controls are unknown. For an unknown visual canvas, use a scoped visual observation (desktop_see_screen with window_title/process_name, or all_monitors=true when unnamed) when permitted. " +
                "(3) Act directly from concise MCP text (step, target, outcome, evidence; on failure: completed steps, failed step, observed state, safe next action), preserving warnings and omitting sensitive contents. " +
                "(4) Stay strictly read-only when asked only to inspect/check, and call desktop_pause_for_user(reason) before credentials, PIN, MFA, ELEVATED WINDOW (UIPI) prompts, external sends, destructive changes, or network/remote-connectivity changes. " +
                "STOP IMMEDIATELY without retrying on ABORTED_BY_ESC, LOCKED_AFTER_ESC, or PAUSED_USER_TAKEOVER. On OUTCOME_UNKNOWN, inspect screen state read-only before retrying any write. Respect READ_ONLY_OBSERVER_MODE."
        };
        return MakeResult(idNode, result);
    }

    private static async Task<JsonNode> HandleToolCallAsync(JsonNode? idNode, JsonElement root, IIpcClientTransport transport, string ipcRequestId, CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return MakeError(idNode, -32602, "Missing params object.");

        string toolName = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!
            : string.Empty;

        JsonElement? toolArgs = p.TryGetProperty("arguments", out var a) ? a.Clone() : null;

        string ipcCommand = toolName switch
        {
            "desktop_list_monitors" => "list_monitors",
            "desktop_start_session" => "start_session",
            "desktop_pause_for_user" => "pause_for_user",
            "desktop_end_session" => "end_session",
            "desktop_see_screen" => "see_screen",
            "desktop_read_ui" => "read_ui",
            "desktop_read_text" => "read_text",
            "desktop_wait_for" => "wait_for",
            "desktop_click" => "click",
            "desktop_move_or_drag" => "move_or_drag",
            "desktop_scroll" => "scroll",
            "desktop_type" => "type",
            "desktop_press_keys" => "press_keys",
            "desktop_run_actions" => "run_actions",
            "desktop_windows" => "windows",
            "desktop_launch_app" => "launch_app",
            "desktop_clipboard" => "clipboard",
            "desktop_highlight" => "highlight",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(ipcCommand))
            return MakeError(idNode, -32602, $"Unknown tool: '{toolName}'.");

        var ipcResp = await transport.SendAsync(new IpcRequest
        {
            ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
            ClientId = transport.ClientId,
            RequestId = ipcRequestId,
            Command = ipcCommand,
            Args = toolArgs
        }, ct);

        var content = new JsonArray();

        if (!string.IsNullOrEmpty(ipcResp.ImageBase64))
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = ipcResp.ImageBase64,
                ["mimeType"] = ipcResp.ImageMimeType ?? "image/jpeg"
            });
        }

        string textPayload = ipcResp.Ok
            ? (ipcResp.Text ?? "OK")
            : (ipcResp.Error ?? "Unknown host error.");

        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = textPayload
        });

        return MakeResult(idNode, new JsonObject
        {
            ["content"] = content,
            ["isError"] = !ipcResp.Ok
        });
    }

    private static JsonNode MakeResult(JsonNode? idNode, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode?.DeepClone(),
        ["result"] = result
    };

    private static JsonNode MakeError(JsonNode? idNode, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    public static JsonArray BuildToolDefinitions()
    {
        return new JsonArray
        {
            Tool("desktop_list_monitors",
                "List all connected Windows monitors with their 1-based index, resolution, position, primary flag, speed profile, and targeted monitor.",
                Schema(new JsonObject())),

            Tool("desktop_start_session",
                "Activate the glowing visual desktop frame + custom DeepLink cursor on the target monitor and arm ESC/mouse takeover.",
                Schema(new JsonObject
                {
                    ["monitor_index"] = Prop("integer", "Optional 1-based monitor index from desktop_list_monitors."),
                    ["task_label"] = Prop("string", "Short description shown in the top HUD pill and cursor tag.")
                })),

            Tool("desktop_pause_for_user",
                "Cleanly pause desktop control and hand input back to the user (switches frame to warm amber 'Your Turn', restores Windows cursor, disarms ESC). Use for credentials/PIN/MFA, elevated UIPI prompts, unfamiliar screens, or risky confirmations.",
                Schema(new JsonObject
                {
                    ["reason"] = Prop("string", "Short message shown in the amber HUD pill.")
                })),

            Tool("desktop_end_session",
                "End the active computer-use session, disarm ESC/mouse takeover, and hide the glowing monitor frame + custom cursor. Always call when done.",
                Schema(new JsonObject())),

            Tool("desktop_see_screen",
                "Capture the framed monitor (DXGI GPU screenshot + UIA3 elements + native-resolution Windows OCR in parallel), OR pass window_title/process_name to auto-jump to that app's monitor in 1 turn, OR pass all_monitors=true for a panoramic grid, OR pass include_image=false for an ultra-fast ~70ms UIA3+OCR snapshot without an image.",
                Schema(new JsonObject
                {
                    ["all_monitors"] = Prop("boolean", "Capture ALL connected monitors at once into a labeled overview grid."),
                    ["monitor_index"] = Prop("integer", "Optional 1-based monitor index to switch the glowing frame onto and capture in one step."),
                    ["window_title"] = Prop("string", "Auto-locate a window containing this title across all monitors, switch the frame to its monitor, and capture it in 1 turn."),
                    ["process_name"] = Prop("string", "Auto-locate a window of this process (e.g. 'chrome', 'msedge', 'notepad', 'sra-con'), switch to its monitor, and capture in 1 turn."),
                    ["focus_window"] = Prop("boolean", "When window_title or process_name matches, also bring it to foreground (default true)."),
                    ["include_image"] = Prop("boolean", "Attach screenshot image (default true). Set false for an ultra-fast text-only UIA3 + native-res OCR snapshot with zero image offload."),
                    ["changes_only"] = Prop("boolean", "Optional compact diff reply against the scoped monitor/session baseline (returns a compact fresh snapshot if baseline is invalid; always surfaces warnings; default false)."),
                    ["grid"] = Prop("boolean", "Overlay a dual-contrast 100px (50px on tight crops) coordinate ruler grid. Auto-enabled for browsers, remote viewers, and sparse-UIA screens."),
                    ["annotate"] = Prop("boolean", "Draw numbered [1]..[N] Set-of-Mark boxes over UIA3 elements (auto-disabled on remote canvases to reduce clutter)."),
                    ["include_ui_tree"] = Prop("boolean", "Include numbered UIA3 interactive elements with clean state flags in text output (default true)."),
                    ["ocr"] = Prop("boolean", "Run built-in native-resolution Windows OCR in parallel (default true when Native OCR is enabled; set false to skip)."),
                    ["full_resolution"] = Prop("boolean", "Capture native resolution instead of crisp 1280px image (default false)."),
                    ["wait_stable"] = Prop("boolean", "Wait briefly using DXGI dirty-rect settle before capturing (default false on standalone see_screen; auto-enabled on see_after)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability when wait_stable is true."),
                    ["region"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Optional crop region in previous screenshot coordinates (supports nested crops; returns lossless PNG with 50px grid when small).",
                        ["properties"] = new JsonObject
                        {
                            ["x"] = Prop("integer", "Left X"),
                            ["y"] = Prop("integer", "Top Y"),
                            ["width"] = Prop("integer", "Width"),
                            ["height"] = Prop("integer", "Height")
                        }
                    }
                })),

            Tool("desktop_read_ui",
                "Ultra-fast (~15-60ms) zero-image UIA3 discovery scan of interactive elements and window states on the framed monitor. Use when native control names or states are unknown before batching (does not affect pixel coordinate scaling from the last screenshot).",
                Schema(new JsonObject())),

            Tool("desktop_read_text",
                "Fast (~40-80ms) zero-image offline Windows Native OCR scan returning every readable text line and its screen coordinates, ideal for reading logs, terminals, error dialogs, or RDP/browser text with 100% fidelity.",
                Schema(new JsonObject())),

            Tool("desktop_wait_for",
                "Event-driven wait: polls for a matching window, UIA3 element_name, OCR text, or visual_change within a unified monotonic deadline. All specified constraints must hold together; returns isError=true (WAIT_TIMEOUT) if unsatisfied at timeout_ms even when see_after=true attaches a recovery capture.",
                Schema(new JsonObject
                {
                    ["window_title"] = Prop("string", "Wait until a visible window title matches this expected clause/title."),
                    ["process_name"] = Prop("string", "Wait until a visible window of this process appears."),
                    ["element_name"] = Prop("string", "Wait until an interactive UIA3 element name/value matches the normalized full label."),
                    ["automation_id"] = Prop("string", "Optional exact UIA3 AutomationId constraint."),
                    ["control_type"] = Prop("string", "Optional UIA3 ControlType filter (e.g. 'Button', 'Text', 'CheckBox')."),
                    ["text"] = Prop("string", "Wait until this exact visible label/phrase appears via Windows Native OCR (works in browsers & RDP!)."),
                    ["near_text"] = Prop("string", "Optional unique nearby row/container anchor for element_name or text."),
                    ["visual_change"] = Prop("boolean", "Wait until a visual update occurs on the monitor and settles."),
                    ["timeout_ms"] = Prop("integer", "Max wait time in ms (default 5000, range 200..20000)."),
                    ["see_after"] = Prop("boolean", "Attach a fresh screenshot + UI tree when completed or timed out (default true)."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include screenshot image (default true) or false for fast UIA3+OCR text-only summary.")
                })),

            Tool("desktop_click",
                "Click an unambiguous target by current-generation element_id, exact normalized element_name/automation_id, visible OCR text (with unique near_text anchor for repeated controls), or in-bounds (x, y) / normalized 0..1000 coordinates. Refuses ambiguous duplicates (TARGET_AMBIGUOUS), stale IDs (TARGET_STALE), and out-of-scope coordinates (TARGET_OUT_OF_SCOPE) without dispatching input.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Current-generation Element ID from latest desktop_see_screen or desktop_read_ui (invalidated on mutations, scroll, focus, or monitor change)."),
                    ["element_name"] = Prop("string", "Exact normalized UIA3 element name (falls back to OCR only when automation_id and control_type are omitted)."),
                    ["automation_id"] = Prop("string", "Exact UIA3 AutomationId (never substituted with OCR)."),
                    ["control_type"] = Prop("string", "Optional UIA3 ControlType filter (e.g. 'Button', 'Edit', 'MenuItem', 'CheckBox')."),
                    ["text"] = Prop("string", "Exact visible control phrase to click via built-in native-res Windows OCR (works across native apps, WebViews, browsers, Electron, RDP, BeyondTrust, VMs!)."),
                    ["near_text"] = Prop("string", "Unique nearby row/container label (e.g. 'Warehouse 2') required to disambiguate repeated buttons/controls."),
                    ["match_index"] = Prop("integer", "Explicit 0-based index within the filtered candidate set when disambiguating duplicates (omitted index refuses duplicates as TARGET_AMBIGUOUS)."),
                    ["x"] = Prop("integer", "Screenshot X coordinate (0..imageWidth) if not using semantic/ID target."),
                    ["y"] = Prop("integer", "Screenshot Y coordinate (0..imageHeight)."),
                    ["normalized"] = Prop("boolean", "Set true if passing normalized 0..1000 coordinates (works on full screen AND zoomed region crops)."),
                    ["direct_uia"] = Prop("boolean", "Optional: invoke native UIA3 Invoke/Toggle/Select pattern directly without mouse travel (falls back to mouse click if unsupported)."),
                    ["button"] = PropEnum("Mouse button (default left).", "left", "right", "middle"),
                    ["clicks"] = Prop("integer", "Number of clicks: 1, 2, or 3 (default 1)."),
                    ["modifiers"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Optional modifier keys held during click (e.g. ['ctrl'], ['shift']).",
                        ["items"] = new JsonObject { ["type"] = "string" }
                    },
                    ["label"] = Prop("string", "Short visual action label shown on the HUD and custom cursor."),
                    ["see_after"] = Prop("boolean", "Return updated UIA3 + OCR + screenshot immediately after clicking (with last-click crosshair marker)."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include screenshot image (default true). Set false for fast UIA3+OCR text-only verification."),
                    ["changes_only"] = Prop("boolean", "When see_after is true, return a compact diff against the pre-click baseline while preserving verification tags and warnings (default false)."),
                    ["wait_stable"] = Prop("boolean", "Wait dynamically via DXGI dirty-rect settle before snapping see_after (default true unless settle_ms is set)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability."),
                    ["settle_ms"] = Prop("integer", "Optional fixed settle delay in ms before see_after capture."),
                    ["expect"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Optional postcondition verified via read-only refresh without re-clicking (fields: checked?, toggle_state?, selected?, expanded?, value?, value_contains?, element_name?, element_absent?, text?, text_absent?, window_title?, timeout_ms?)."
                    }
                })),

            Tool("desktop_move_or_drag",
                "Move/hover or drag between any targets (element_id, element_name, text + optional near_text, or x/y coordinates).",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Start/hover element ID."),
                    ["element_name"] = Prop("string", "Start/hover UIA3 element name."),
                    ["text"] = Prop("string", "Start/hover visible OCR text."),
                    ["near_text"] = Prop("string", "Optional nearby label to disambiguate the start target."),
                    ["x"] = Prop("integer", "Start/hover screenshot X."),
                    ["y"] = Prop("integer", "Start/hover screenshot Y."),
                    ["normalized"] = Prop("boolean", "Interpret x/y and to_x/to_y as normalized 0..1000."),
                    ["drag"] = Prop("boolean", "Set true to drag to target."),
                    ["to_element_id"] = Prop("integer", "Drop target element ID."),
                    ["to_element_name"] = Prop("string", "Drop target UIA3 element name."),
                    ["to_text"] = Prop("string", "Drop target visible OCR text."),
                    ["to_near_text"] = Prop("string", "Optional nearby label to disambiguate the drop target."),
                    ["to_x"] = Prop("integer", "Drop target screenshot X."),
                    ["to_y"] = Prop("integer", "Drop target screenshot Y."),
                    ["button"] = PropEnum("Mouse button for drag (default left).", "left", "right", "middle"),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after completing.")
                })),

            Tool("desktop_scroll",
                "Scroll vertically and/or horizontally at the current cursor or a target element/text/point.",
                Schema(new JsonObject
                {
                    ["delta_y"] = Prop("integer", "Vertical wheel notches: positive scrolls UP (+5), negative scrolls DOWN (-5). Pixel values (>50) are auto-normalized to notches."),
                    ["delta_x"] = Prop("integer", "Horizontal wheel notches: positive RIGHT (+5), negative LEFT (-5)."),
                    ["element_id"] = Prop("integer", "Optional element ID to position cursor over."),
                    ["element_name"] = Prop("string", "Optional UIA3 element name to scroll over."),
                    ["text"] = Prop("string", "Optional OCR text to scroll over."),
                    ["near_text"] = Prop("string", "Optional nearby label to disambiguate target."),
                    ["x"] = Prop("integer", "Optional screenshot X."),
                    ["y"] = Prop("integer", "Optional screenshot Y."),
                    ["normalized"] = Prop("boolean", "Interpret x/y as normalized 0..1000."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after scrolling."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR text-only check."),
                    ["changes_only"] = Prop("boolean", "When see_after is true, return a compact diff against the pre-scroll baseline (default false).")
                })),

            Tool("desktop_type",
                "Type Unicode text into the active control (or click an element_id / element_name / target_text / (x,y) first). Uses chunked SendInput bursts + race-free async clipboard restore for long text.",
                Schema(new JsonObject
                {
                    ["text"] = Prop("string", "Exact text to type."),
                    ["element_id"] = Prop("integer", "Optional element ID to click and focus before typing."),
                    ["element_name"] = Prop("string", "Optional UIA3 element name to click and focus before typing."),
                    ["automation_id"] = Prop("string", "Optional UIA3 AutomationId to focus."),
                    ["control_type"] = Prop("string", "Optional UIA3 ControlType filter (e.g. 'Edit')."),
                    ["target_text"] = Prop("string", "Optional visible OCR label to click and focus before typing."),
                    ["near_text"] = Prop("string", "Optional nearby label to disambiguate target control."),
                    ["x"] = Prop("integer", "Optional screenshot X to click before typing."),
                    ["y"] = Prop("integer", "Optional screenshot Y to click before typing."),
                    ["normalized"] = Prop("boolean", "Interpret x/y as normalized 0..1000."),
                    ["clear_first"] = Prop("boolean", "Send Ctrl+A and Backspace before typing (default false)."),
                    ["press_enter"] = Prop("boolean", "Press Enter after typing (default false)."),
                    ["use_clipboard"] = Prop("boolean", "Force/disable clipboard paste (auto-disabled in terminals & remote sessions)."),
                    ["direct_uia"] = Prop("boolean", "Optional: set value directly via UIA3 ValuePattern without keystrokes."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot + UIA3/OCR immediately after typing."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR check."),
                    ["changes_only"] = Prop("boolean", "When see_after is true, return a compact diff against the pre-type baseline while preserving verification tags and warnings (default false)."),
                    ["expect"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Optional postcondition verified via read-only refresh without re-typing (fields: value?, value_contains?, element_name?, text?, window_title?, timeout_ms?)."
                    }
                }, "text")),

            Tool("desktop_press_keys",
                "Press a key or keyboard shortcut chord (e.g. 'Enter', 'Tab', 'Ctrl+S', 'Ctrl+L', 'Win+R', 'Alt+F4').",
                Schema(new JsonObject
                {
                    ["keys"] = Prop("string", "Key name or '+'-separated chord."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after pressing keys."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR check."),
                    ["changes_only"] = Prop("boolean", "When see_after is true, return a compact diff against the pre-shortcut baseline (default false).")
                }, "keys")),

            Tool("desktop_run_actions",
                "VERIFIED BATCH ENGINE: Pre-validates every step (and option conflicts) before the first write, resolves controls UIA-first just in time, skips already-satisfied goals, verifies postconditions locally (reporting step, target, outcome [verified|skipped_already_satisfied|executed_unverified], and evidence), blocks on unexpected modals/credential/elevated prompts, and on failure reports completed steps, failed step, observed state, safe next action, and (when images are allowed outside protected handoffs) one registered recovery crop. Skip a separate discovery screenshot when target and intended result are already clear (e.g. ensure_checked with screenshot_after=true, include_image=false, changes_only=true, ocr=false).",
                Schema(new JsonObject
                {
                    ["steps"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Ordered step objects, each with 'action' + fields (+ optional 'expect' postcondition object): " +
                            "'ensure_checked' {element_name? | element_id? | automation_id?, control_type? (e.g. 'CheckBox'), near_text?, checked:true|false, timeout_ms?, direct_uia?} | " +
                            "'launch_app' {target, arguments?, move_to_framed_monitor?} | " +
                            "'windows' {window_action:'list'|'focus'|'maximize'|'minimize'|'move_to_framed_monitor', title?, process_name?, maximize?} | " +
                            "'wait_for' {window_title?, process_name?, element_name?, text?, visual_change?, timeout_ms?} | " +
                            "'click' {element_id? | element_name? | automation_id? | text? | (x,y), near_text?, control_type?, match_index?, normalized?, direct_uia?, button?, clicks?, modifiers?, label?, expect?} | " +
                            "'type' {text, element_id? | element_name? | automation_id? | target_text? | (x,y)?, near_text?, clear_first?, press_enter?, use_clipboard?, direct_uia?, expect?} | " +
                            "'press_keys' {keys (e.g. 'Ctrl+L','Enter','Alt+F4'), expect?} | " +
                            "'scroll' {delta_y? (wheel notches: -5 down, +5 up), delta_x?, element_id? | element_name? | text? | (x,y)?, near_text?, expect?} | " +
                            "'move'/'drag' {element_id? | element_name? | text? | (x,y), near_text?, drag?, to_element_id? | to_element_name? | to_text? | (to_x,to_y), to_near_text?, expect?} | " +
                            "'highlight' {element_id? | element_name? | text? | (x,y), near_text?, label?, duration_ms?} | " +
                            "'wait' {ms}.",
                        ["items"] = new JsonObject { ["type"] = "object" }
                    },
                    ["screenshot_after"] = Prop("boolean", "Return trailing UIA3 (+ optional OCR/image) summary after all steps finish (default true). Setting false still verifies every step locally."),
                    ["include_image"] = Prop("boolean", "When screenshot_after is true, attach image (default true) or set false for fast text-only verification with zero image encoding/offload."),
                    ["changes_only"] = Prop("boolean", "Optional compact diff reply summarizing window, scoped UIA control/state changes, duplicate-row transitions/removals, and optional OCR changes relative to the pre-batch baseline (default false)."),
                    ["wait_stable"] = Prop("boolean", "Use DXGI dirty-rect visual settle before trailing capture (default true for images/visual batches; skipped automatically for UIA-only text-only batches unless explicitly set true)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability."),
                    ["grid"] = Prop("boolean", "Optional grid override for the trailing screenshot."),
                    ["annotate"] = Prop("boolean", "Optional SoM badge override for the trailing screenshot (built from the same single final observation as IDs and summary)."),
                    ["ocr"] = Prop("boolean", "Optional OCR override for the batch (default auto; set false to suppress optional OCR throughout the batch; conflicts with required OCR text/text_absent conditions are rejected before Step 1)."),
                    ["full_resolution"] = Prop("boolean", "Optional full_resolution override for the trailing screenshot.")
                }, "steps")),

            Tool("desktop_windows",
                "List open desktop windows (including monitor index & Admin/UIPI status), or focus, maximize, minimize, or move a window into the framed monitor.",
                Schema(new JsonObject
                {
                    ["action"] = PropEnum("Window operation (default list).", "list", "focus", "maximize", "minimize", "move_to_framed_monitor"),
                    ["title"] = Prop("string", "Substring matching the window title."),
                    ["process_name"] = Prop("string", "Process name (e.g. 'notepad', 'msedge', 'explorer')."),
                    ["handle"] = Prop("integer", "Exact window handle from a previous list call."),
                    ["maximize"] = Prop("boolean", "When moving to framed monitor, also maximize it."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after managing the window.")
                })),

            Tool("desktop_launch_app",
                "Launch a Windows application, file, folder, or URL, automatically moving its window onto the framed monitor.",
                Schema(new JsonObject
                {
                    ["target"] = Prop("string", "Executable, file path, or URL (e.g. 'notepad.exe', 'calc.exe', 'https://example.com')."),
                    ["arguments"] = Prop("string", "Optional command-line arguments."),
                    ["move_to_framed_monitor"] = Prop("boolean", "Move the newly opened window onto the framed monitor (default true)."),
                    ["see_after"] = Prop("boolean", "Return a screenshot + UI tree right after the app appears on the framed monitor.")
                }, "target")),

            Tool("desktop_clipboard",
                "Read or write plain text on the Windows clipboard.",
                Schema(new JsonObject
                {
                    ["action"] = PropEnum("Clipboard operation (default read).", "read", "write"),
                    ["text"] = Prop("string", "Text to copy when action is 'write'.")
                })),

            Tool("desktop_highlight",
                "Draw a glowing callout box with a text label on a UI element, visible OCR text, or (x, y) coordinate on the framed monitor without clicking.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Element ID to highlight."),
                    ["element_name"] = Prop("string", "UIA3 element name to highlight."),
                    ["text"] = Prop("string", "Visible OCR text to highlight."),
                    ["near_text"] = Prop("string", "Optional nearby label to disambiguate repeated text/controls."),
                    ["x"] = Prop("integer", "Center screenshot X if not using semantic/ID target."),
                    ["y"] = Prop("integer", "Center screenshot Y."),
                    ["normalized"] = Prop("boolean", "Interpret x/y as normalized 0..1000."),
                    ["width"] = Prop("integer", "Box width in screenshot pixels (default 120)."),
                    ["height"] = Prop("integer", "Box height in screenshot pixels (default 50)."),
                    ["label"] = Prop("string", "Text label displayed above the highlight box."),
                    ["duration_ms"] = Prop("integer", "How long to display in ms (default 2500).")
                }))
        };
    }

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema
    };

    private static JsonObject Schema(JsonObject properties, params string[] required)
    {
        var obj = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            obj["required"] = reqArr;
        }
        return obj;
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    private static JsonObject PropEnum(string description, params string[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = arr
        };
    }
}

public sealed class NamedPipeWireChannel : IIpcWireChannel
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    public NamedPipeWireChannel(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        _reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
    }

    public bool IsConnected => _pipe.IsConnected;

    public async Task WriteLineAsync(string line, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _writer.WriteLineAsync(line.AsMemory(), ct);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        return await _reader.ReadLineAsync(ct);
    }

    public void Dispose()
    {
        try { _writer.Dispose(); } catch { }
        try { _reader.Dispose(); } catch { }
        try { _pipe.Dispose(); } catch { }
    }
}

public sealed class NamedPipeWireConnector : IIpcWireConnector
{
    private readonly string _pipeName;

    public NamedPipeWireConnector(string pipeName)
    {
        _pipeName = pipeName;
    }

    public async Task<IIpcWireChannel> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            await client.ConnectAsync(timeoutCts.Token);
            return new NamedPipeWireChannel(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Named Pipe IPC client transport. When allowAutoStart is false (e.g. isolated unit tests),
/// connection failures fail closed immediately without falling back to the user's live pipe or spawning a process.
/// </summary>
public sealed class NamedPipeIpcClientTransport : IIpcClientTransport
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _pipeName;
    private readonly IIpcWireConnector _connector;
    private readonly Func<bool>? _hostLauncher;
    private readonly bool _allowAutoStart;
    private readonly int _connectTimeoutMs;
    private readonly int _responseTimeoutMs;
    private readonly int _coldStartReadinessTimeoutMs;
    private readonly SemaphoreSlim _wireLock = new(1, 1);
    private IIpcWireChannel? _wire;
    private bool _handshakeVerified;
    private string? _connectedHostInstanceId;

    public string ClientId { get; }

    public NamedPipeIpcClientTransport(
        string pipeName,
        bool allowAutoStart,
        int connectTimeoutMs = 400,
        int responseTimeoutMs = 35000,
        string? clientId = null,
        IIpcWireConnector? connector = null,
        Func<bool>? hostLauncher = null,
        int coldStartReadinessTimeoutMs = 3500)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        _pipeName = pipeName;
        _allowAutoStart = allowAutoStart;
        _connectTimeoutMs = connectTimeoutMs;
        _responseTimeoutMs = responseTimeoutMs;
        _coldStartReadinessTimeoutMs = coldStartReadinessTimeoutMs;
        ClientId = string.IsNullOrWhiteSpace(clientId) ? Guid.NewGuid().ToString("N") : clientId!;
        _connector = connector ?? new NamedPipeWireConnector(pipeName);
        _hostLauncher = hostLauncher;
    }

    public async Task CancelRequestAsync(string requestId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        try
        {
            using var ctrl = await _connector.ConnectAsync(_connectTimeoutMs, ct);
            var cancelReq = new IpcRequest
            {
                ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                ClientId = ClientId,
                RequestId = Guid.NewGuid().ToString("N"),
                CancelRequestId = requestId,
                Command = "cancel_request"
            };
            await ctrl.WriteLineAsync(JsonSerializer.Serialize(cancelReq, JsonOpts), ct);
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(Math.Min(500, _responseTimeoutMs));
            await ctrl.ReadLineAsync(readCts.Token);
        }
        catch
        {
            // Best-effort control channel cancellation
        }
    }

    public async Task DisconnectAsync()
    {
        ClosePipe();
        try
        {
            using var cts = new CancellationTokenSource(250);
            using var ctrl = await _connector.ConnectAsync(Math.Min(200, _connectTimeoutMs), cts.Token);
            var discReq = new IpcRequest
            {
                ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                ClientId = ClientId,
                RequestId = Guid.NewGuid().ToString("N"),
                Command = "client_disconnect"
            };
            await ctrl.WriteLineAsync(JsonSerializer.Serialize(discReq, JsonOpts), cts.Token);
            await ctrl.ReadLineAsync(cts.Token);
        }
        catch
        {
            // Persistent pipe close also signals EOF to NamedPipeServer
        }
    }

    public async Task<IpcResponse> SendAsync(IpcRequest req, CancellationToken ct = default)
    {
        req.ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion;
        req.ClientId = string.IsNullOrWhiteSpace(req.ClientId) ? ClientId : req.ClientId;
        req.RequestId = string.IsNullOrWhiteSpace(req.RequestId) ? Guid.NewGuid().ToString("N") : req.RequestId;
        req.TimeoutMs ??= Math.Max(50, _responseTimeoutMs);

        bool isMutating = SessionController.IsMutatingCommand(req.Command, req.Args);

        await _wireLock.WaitAsync(ct);
        try
        {
            // Phase 1: Connect and verify host protocol BEFORE attempting any write of req
            var preWriteError = await EnsureConnectedAndVerifiedPreWriteAsync(ct);
            if (preWriteError != null)
                return preWriteError;

            string? hostIdBeforeWrite = _connectedHostInstanceId;
            string payload = JsonSerializer.Serialize(req, JsonOpts);

            // Phase 2: Write payload AT MOST ONCE. Never replay after write begins!
            bool readTimedOut = false;
            try
            {
                await _wire!.WriteLineAsync(payload, ct);

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(_responseTimeoutMs);
                string? line = await _wire.ReadLineAsync(readCts.Token);

                if (!string.IsNullOrWhiteSpace(line))
                {
                    var parsed = JsonSerializer.Deserialize<IpcResponse>(line, JsonOpts);
                    if (parsed != null)
                    {
                        if (parsed.ProtocolVersion < IpcProtocol.CurrentSafetyProtocolVersion)
                        {
                            ClosePipe();
                            return IncompatibleHostResponse();
                        }
                        return parsed;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ClosePipe();
                _ = Task.Run(() => CancelRequestAsync(req.RequestId!, CancellationToken.None));
                throw;
            }
            catch (OperationCanceledException)
            {
                readTimedOut = true;
            }
            catch
            {
                // Fall through to post-write non-replay recovery below
            }

            // Post-write failure: reply was lost, timed out, or malformed after payload may have been delivered.
            // Immediately close pipe AND cancel any still-in-flight host execution so later steps never start after expiry!
            ClosePipe();
            try
            {
                using var cancelCts = new CancellationTokenSource(250);
                await CancelRequestAsync(req.RequestId!, cancelCts.Token);
            }
            catch
            {
                // Best-effort cancellation (host also enforces req.TimeoutMs deadline + pipe EOF detection)
            }

            if (!isMutating)
            {
                return new IpcResponse
                {
                    Ok = false,
                    Error = readTimedOut
                        ? $"IPC_TIMEOUT: Read-only command '{req.Command}' timed out after {_responseTimeoutMs}ms and was cancelled."
                        : $"IPC_REPLY_LOST: Host reply for read-only command '{req.Command}' was lost or malformed."
                };
            }

            var knownOutcome = await TryQueryKnownOutcomeAsync(req.RequestId!, hostIdBeforeWrite, ct);
            if (knownOutcome != null)
                return knownOutcome;

            return new IpcResponse
            {
                Ok = false,
                Error = $"OUTCOME_UNKNOWN: Dispatched '{req.Command}' (requestId={req.RequestId}), but the host reply was lost, timed out, or malformed and completion could not be verified without risking duplicate execution. In-flight work was cancelled; inspect the screen before retrying."
            };
        }
        finally
        {
            _wireLock.Release();
        }
    }

    private async Task<IpcResponse?> EnsureConnectedAndVerifiedPreWriteAsync(CancellationToken ct)
    {
        if (_wire != null && _wire.IsConnected && _handshakeVerified)
            return null;

        // Pre-write connect attempt: on auto-start, use ONE short connection probe before launching!
        int initialProbeTimeoutMs = _allowAutoStart
            ? Math.Min(_connectTimeoutMs, 100)
            : _connectTimeoutMs;

        var (initialConnected, initialIncompatible) = await TryOpenAndHandshakeOnceAsync(initialProbeTimeoutMs, ct);
        if (initialIncompatible) return IncompatibleHostResponse();
        if (initialConnected) return null;

        if (!_allowAutoStart)
        {
            return new IpcResponse
            {
                Ok = false,
                Error = $"PIPE_UNAVAILABLE: Could not connect to isolated Named Pipe '{_pipeName}'."
            };
        }

        // Launch GUI host AT MOST ONCE during cold start (only reached when the initial probe could not connect)
        try
        {
            if (_hostLauncher != null)
            {
                if (!_hostLauncher())
                    return new IpcResponse { Ok = false, Error = "Failed to launch GeminiDesktop GUI host." };
            }
            else
            {
                string exePath = Environment.ProcessPath
                    ?? Path.Combine(AppContext.BaseDirectory, "GeminiDesktop.exe");

                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--tray",
                    UseShellExecute = false,
                    CreateNoWindow = false
                });
            }
        }
        catch (Exception ex)
        {
            return new IpcResponse { Ok = false, Error = $"Failed to launch GeminiDesktop GUI host: {ex.Message}" };
        }

        // Bounded readiness wait after single host launch
        int budgetMs = Math.Clamp(_coldStartReadinessTimeoutMs, 60, 10000);
        int pollConnectTimeoutMs = Math.Clamp(budgetMs / 3, 50, 250);
        int pollSleepMs = _hostLauncher != null ? Math.Clamp(budgetMs / 6, 15, 45) : 90;
        var readinessSw = Stopwatch.StartNew();
        int maxPolls = 30;

        for (int i = 0; i < maxPolls; i++)
        {
            if (i > 0 || _hostLauncher == null)
            {
                long remBeforeSleep = budgetMs - readinessSw.ElapsedMilliseconds;
                if (remBeforeSleep <= 0) break;
                await Task.Delay((int)Math.Min(pollSleepMs, remBeforeSleep), ct);
            }

            var (connected, incompatible) = await TryOpenAndHandshakeOnceAsync(pollConnectTimeoutMs, ct);
            if (incompatible) return IncompatibleHostResponse();
            if (connected) return null;

            if (readinessSw.ElapsedMilliseconds >= budgetMs)
                break;
        }

        return new IpcResponse
        {
            Ok = false,
            Error = $"Could not connect to GeminiDesktop Overlay Host within bounded readiness wait ({budgetMs}ms) after launching it. Please open GeminiDesktop.exe manually and retry."
        };
    }

    private async Task<(bool Connected, bool IncompatibleHost)> TryOpenAndHandshakeOnceAsync(int connectTimeoutMs, CancellationToken ct)
    {
        ClosePipe();
        try
        {
            var ch = await _connector.ConnectAsync(connectTimeoutMs, ct);
            var helloReq = new IpcRequest
            {
                ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                ClientId = ClientId,
                RequestId = Guid.NewGuid().ToString("N"),
                Command = "hello"
            };
            await ch.WriteLineAsync(JsonSerializer.Serialize(helloReq, JsonOpts), ct);

            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(Math.Min(1500, _responseTimeoutMs));
            string? line = await ch.ReadLineAsync(hsCts.Token);
            if (string.IsNullOrWhiteSpace(line))
            {
                ch.Dispose();
                return (false, false);
            }

            var helloResp = JsonSerializer.Deserialize<IpcResponse>(line, JsonOpts);
            if (helloResp == null)
            {
                ch.Dispose();
                return (false, false);
            }

            if (!helloResp.Ok ||
                helloResp.ProtocolVersion < IpcProtocol.CurrentSafetyProtocolVersion ||
                string.IsNullOrWhiteSpace(helloResp.HostInstanceId))
            {
                ch.Dispose();
                return (false, true);
            }

            _wire = ch;
            _connectedHostInstanceId = helloResp.HostInstanceId;
            _handshakeVerified = true;
            return (true, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            ClosePipe();
            return (false, false);
        }
    }

    private async Task<IpcResponse?> TryQueryKnownOutcomeAsync(string requestId, string? expectedHostInstanceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(expectedHostInstanceId))
            return null;

        try
        {
            using var probe = await _connector.ConnectAsync(_connectTimeoutMs, ct);
            var queryReq = new IpcRequest
            {
                ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                ClientId = ClientId,
                RequestId = requestId,
                Command = "query_request"
            };
            await probe.WriteLineAsync(JsonSerializer.Serialize(queryReq, JsonOpts), ct);

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(Math.Min(1200, _responseTimeoutMs));
            string? line = await probe.ReadLineAsync(readCts.Token);
            if (string.IsNullOrWhiteSpace(line))
                return null;

            var resp = JsonSerializer.Deserialize<IpcResponse>(line, JsonOpts);
            if (resp == null ||
                resp.ProtocolVersion < IpcProtocol.CurrentSafetyProtocolVersion ||
                !string.Equals(resp.HostInstanceId, expectedHostInstanceId, StringComparison.Ordinal) ||
                resp.KnownCompleted != true)
            {
                return null;
            }

            return resp;
        }
        catch
        {
            return null;
        }
    }

    private static IpcResponse IncompatibleHostResponse() => new()
    {
        Ok = false,
        Error = "INCOMPATIBLE_HOST_VERSION: Connected DeepLink host uses an older IPC protocol lacking P3 safety, ownership, and deduplication fields. Restart the DeepLink host process so it matches this MCP bridge."
    };

    private void ClosePipe()
    {
        _handshakeVerified = false;
        _connectedHostInstanceId = null;
        try { _wire?.Dispose(); } catch { }
        _wire = null;
    }

    public void Dispose()
    {
        ClosePipe();
        _wireLock.Dispose();
    }
}
