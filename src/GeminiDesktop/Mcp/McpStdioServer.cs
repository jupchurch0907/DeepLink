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

    private static NamedPipeClientStream? _pipe;
    private static StreamReader? _pipeReader;
    private static StreamWriter? _pipeWriter;

    public static async Task<int> RunAsync()
    {
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            using var reader = new StreamReader(stdin, new UTF8Encoding(false));
            using var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true };

            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync();
                }
                catch
                {
                    break;
                }

                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonNode? responseNode = null;
                try
                {
                    var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    string method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()!
                        : string.Empty;

                    bool hasId = root.TryGetProperty("id", out var idEl);
                    JsonNode? idNode = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;

                    if (!hasId) continue;

                    switch (method)
                    {
                        case "initialize":
                            responseNode = HandleInitialize(idNode, root);
                            break;

                        case "ping":
                            responseNode = MakeResult(idNode, new JsonObject());
                            break;

                        case "tools/list":
                            responseNode = MakeResult(idNode, new JsonObject { ["tools"] = BuildToolDefinitions() });
                            break;

                        case "tools/call":
                            responseNode = await HandleToolCallAsync(idNode, root);
                            break;

                        case "resources/list":
                            responseNode = MakeResult(idNode, new JsonObject { ["resources"] = new JsonArray() });
                            break;

                        case "prompts/list":
                            responseNode = MakeResult(idNode, new JsonObject { ["prompts"] = new JsonArray() });
                            break;

                        default:
                            responseNode = MakeError(idNode, -32601, $"Method not found: {method}");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    responseNode = MakeError(null, -32700, $"Parse/server error: {ex.Message}");
                }

                if (responseNode != null)
                {
                    await writer.WriteLineAsync(responseNode.ToJsonString());
                }
            }
        }
        finally
        {
            ClosePipe();
        }

        return 0;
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
                ["version"] = "1.6.0"
            },
            ["instructions"] =
                "DeepLink v1.6 controls the user's Windows desktop with GPU DXGI capture, native COM UIA3, native-resolution Windows OCR (running in parallel on every capture), glowing monitor frame, custom DeepLink cursor, physical mouse takeover, and global ESC kill-switch. " +
                "FASTEST WORKFLOW: (1) If the user names an app/window, pass window_title or process_name directly to desktop_see_screen to auto-target its monitor in 1 turn; otherwise pass all_monitors=true. " +
                "(2) Act directly from the inline UIA3 + OCR text output whenever possible without wasting extra turns inspecting offloaded screenshot files (pass include_image=false for ~70ms text/UI-only scans). " +
                "(3) Chain multi-step UI sequences inside ONE desktop_run_actions call using semantic element_name (UIA3) or text (native-res OCR) + optional near_text (for repeated buttons like 'Turn on' or 'Edit') plus wait_for(element_name/text/visual_change). " +
                "(4) Call desktop_pause_for_user(reason) on credentials, MFA, elevated/UIPI prompts, or risky changes. " +
                "Never sever remote access without explicit user approval. If any tool returns ABORTED_BY_ESC or PAUSED_USER_TAKEOVER, STOP IMMEDIATELY and report to the user."
        };
        return MakeResult(idNode, result);
    }

    private static async Task<JsonNode> HandleToolCallAsync(JsonNode? idNode, JsonElement root)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return MakeError(idNode, -32602, "Missing params object.");

        string toolName = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!
            : string.Empty;

        JsonElement? toolArgs = p.TryGetProperty("arguments", out var a) ? a : null;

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

        var ipcResp = await SendToHostWithAutoStartAsync(new IpcRequest
        {
            Command = ipcCommand,
            Args = toolArgs
        });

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

    private static async Task<IpcResponse> SendToHostWithAutoStartAsync(IpcRequest req)
    {
        var resp = await TryPersistentRoundTripAsync(req, 400);
        if (resp != null) return resp;

        try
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
        catch (Exception ex)
        {
            return new IpcResponse { Ok = false, Error = $"Failed to launch GeminiDesktop GUI host: {ex.Message}" };
        }

        for (int i = 0; i < 24; i++)
        {
            await Task.Delay(200);
            resp = await TryPersistentRoundTripAsync(req, 1200);
            if (resp != null) return resp;
        }

        return new IpcResponse
        {
            Ok = false,
            Error = "Could not connect to GeminiDesktop Overlay Host after launching it. Please open GeminiDesktop.exe manually and retry."
        };
    }

    private static async Task<IpcResponse?> TryPersistentRoundTripAsync(IpcRequest req, int connectTimeoutMs)
    {
        string payload = JsonSerializer.Serialize(req, JsonOpts);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (_pipe == null || !_pipe.IsConnected || _pipeWriter == null || _pipeReader == null)
                {
                    ClosePipe();
                    var client = new NamedPipeClientStream(
                        ".",
                        NamedPipeServer.PipeName,
                        PipeDirection.InOut,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await client.ConnectAsync(connectTimeoutMs);
                    _pipe = client;
                    _pipeWriter = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    _pipeReader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);
                }

                await _pipeWriter.WriteLineAsync(payload);
                string? line = await _pipeReader.ReadLineAsync();
                if (string.IsNullOrWhiteSpace(line))
                {
                    ClosePipe();
                    continue;
                }

                return JsonSerializer.Deserialize<IpcResponse>(line, JsonOpts);
            }
            catch
            {
                ClosePipe();
                if (attempt == 0) continue;
                return null;
            }
        }
        return null;
    }

    private static void ClosePipe()
    {
        try { _pipeWriter?.Dispose(); } catch { }
        try { _pipeReader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipeWriter = null;
        _pipeReader = null;
        _pipe = null;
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

    private static JsonArray BuildToolDefinitions()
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
                "Ultra-fast (~15-60ms) zero-image UIA3 interactive element + window state scan on the framed monitor (does not affect pixel coordinate scaling from the last screenshot).",
                Schema(new JsonObject())),

            Tool("desktop_read_text",
                "Fast (~40-80ms) zero-image offline Windows Native OCR scan returning every readable text line and its screen coordinates — ideal for reading logs, terminals, error dialogs, or RDP/browser text with 100% fidelity.",
                Schema(new JsonObject())),

            Tool("desktop_wait_for",
                "Event-driven wait: polls for a matching window, UIA3 element_name, OCR text, or DXGI visual_change, optionally returning a fresh screenshot immediately.",
                Schema(new JsonObject
                {
                    ["window_title"] = Prop("string", "Wait until a visible window title contains this text."),
                    ["process_name"] = Prop("string", "Wait until a window of this process appears."),
                    ["element_name"] = Prop("string", "Wait until an interactive UIA3 element name/value matches."),
                    ["text"] = Prop("string", "Wait until this visible text appears anywhere on screen via Windows Native OCR (works in browsers & RDP!)."),
                    ["visual_change"] = Prop("boolean", "Wait until DXGI detects a visual update on the monitor and settles."),
                    ["timeout_ms"] = Prop("integer", "Max wait time in ms (default 5000)."),
                    ["see_after"] = Prop("boolean", "Attach a fresh screenshot + UI tree as soon as matched (default true).")
                })),

            Tool("desktop_click",
                "Click a target by element_id, semantic element_name/automation_id (live UIA3 + OCR fallback), visible OCR text (with optional near_text anchor for repeated buttons!), or (x, y) / normalized 0..1000 coordinates. Draws a magenta last-click crosshair on see_after screenshots for instant self-correction.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Element ID from latest desktop_see_screen or desktop_read_ui."),
                    ["element_name"] = Prop("string", "Semantic UIA3 element name (auto-refreshes UIA3 live, falls back to OCR!)."),
                    ["automation_id"] = Prop("string", "Exact or partial UIA3 AutomationId."),
                    ["control_type"] = Prop("string", "Optional UIA3 ControlType filter (e.g. 'Button', 'Edit', 'MenuItem', 'CheckBox')."),
                    ["text"] = Prop("string", "Visible word or multi-word phrase to click via built-in native-res Windows OCR (works across native apps, WebViews, browsers, Electron, RDP, BeyondTrust, VMs!)."),
                    ["near_text"] = Prop("string", "Optional nearby label (e.g. 'Use Ferry') to disambiguate repeated buttons/controls on the same screen by row-weighted proximity."),
                    ["match_index"] = Prop("integer", "0-based match index when multiple items match element_name or text (default 0)."),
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
                    ["wait_stable"] = Prop("boolean", "Wait dynamically via DXGI dirty-rect settle before snapping see_after (default true unless settle_ms is set)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability."),
                    ["settle_ms"] = Prop("integer", "Optional fixed settle delay in ms before see_after capture.")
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
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR text-only check.")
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
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR check.")
                }, "text")),

            Tool("desktop_press_keys",
                "Press a key or keyboard shortcut chord (e.g. 'Enter', 'Tab', 'Ctrl+S', 'Ctrl+L', 'Win+R', 'Alt+F4').",
                Schema(new JsonObject
                {
                    ["keys"] = Prop("string", "Key name or '+'-separated chord."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after pressing keys."),
                    ["include_image"] = Prop("boolean", "When see_after is true, include image (default true) or false for fast UIA3+OCR check.")
                }, "keys")),

            Tool("desktop_run_actions",
                "SKYDIVE-SPEED BATCH ENGINE: Execute an entire multi-step workflow in ONE MCP call! Steps resolve element_name (live UIA3) and text (live native-res OCR + optional near_text) locally at ~50-150ms/step, and mid-batch failures automatically return completed steps + a live recovery capture.",
                Schema(new JsonObject
                {
                    ["steps"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Ordered step objects, each with 'action' + fields: " +
                            "'launch_app' {target, arguments?, move_to_framed_monitor?} | " +
                            "'windows' {window_action:'list'|'focus'|'maximize'|'minimize'|'move_to_framed_monitor', title?, process_name?, maximize?} | " +
                            "'wait_for' {window_title?, process_name?, element_name?, text?, visual_change?, timeout_ms?} | " +
                            "'click' {element_id? | element_name? | automation_id? | text? | (x,y), near_text?, control_type?, match_index?, normalized?, direct_uia?, button?, clicks?, modifiers?, label?} | " +
                            "'type' {text, element_id? | element_name? | automation_id? | target_text? | (x,y)?, near_text?, clear_first?, press_enter?, use_clipboard?, direct_uia?} | " +
                            "'press_keys' {keys (e.g. 'Ctrl+L','Enter','Alt+F4')} | " +
                            "'scroll' {delta_y? (wheel notches: -5 down, +5 up), delta_x?, element_id? | element_name? | text? | (x,y)?, near_text?} | " +
                            "'move'/'drag' {element_id? | element_name? | text? | (x,y), near_text?, drag?, to_element_id? | to_element_name? | to_text? | (to_x,to_y), to_near_text?} | " +
                            "'highlight' {element_id? | element_name? | text? | (x,y), near_text?, label?, duration_ms?} | " +
                            "'wait' {ms}.",
                        ["items"] = new JsonObject { ["type"] = "object" }
                    },
                    ["screenshot_after"] = Prop("boolean", "Capture and return settled UIA3 + OCR (+ optional image) after all steps finish (default true)."),
                    ["include_image"] = Prop("boolean", "When screenshot_after is true, attach image (default true) or set false for fast ~70ms UIA3+OCR text-only summary."),
                    ["wait_stable"] = Prop("boolean", "Use DXGI dirty-rect visual settle before trailing capture (default true)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability."),
                    ["grid"] = Prop("boolean", "Optional grid override for the trailing screenshot."),
                    ["annotate"] = Prop("boolean", "Optional SoM badge override for the trailing screenshot."),
                    ["ocr"] = Prop("boolean", "Optional OCR override for the trailing capture."),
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
