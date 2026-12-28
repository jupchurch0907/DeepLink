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
                ["version"] = "1.5.0"
            },
            ["instructions"] =
                "DeepLink controls the user's Windows desktop inside a glowing monitor frame with a custom DeepLink cursor and global ESC kill-switch. " +
                "If the user does not specify a monitor, call desktop_see_screen(all_monitors=true) first, then switch with desktop_see_screen(monitor_index=N). " +
                "For remote desktop viewers (BeyondTrust, RDP, VNC) or custom fullscreen UIs without UIA, pass grid=true and annotate=false on desktop_see_screen for pinpoint pixel accuracy. " +
                "When you hit an unfamiliar mode, operator prompt, credential/PIN dialog, or risky action, call desktop_pause_for_user(reason) to hand control cleanly back to the user and ask in chat before continuing. " +
                "Never sever remote access (network, firewall, remote-support service, reboot) without explicit user approval. " +
                "If any tool returns ABORTED_BY_ESC, STOP IMMEDIATELY and report to the user."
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
        // Fast path: reuse persistent Named Pipe connection
        var resp = await TryPersistentRoundTripAsync(req, 400);
        if (resp != null) return resp;

        // Auto-launch the GUI Overlay & Tray Host in background if not running yet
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
            await Task.Delay(220);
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
                "List all connected Windows monitors with their 1-based index, resolution, position (Left/Center/Right), primary flag, and which monitor is currently targeted.",
                Schema(new JsonObject())),

            Tool("desktop_start_session",
                "Activate the glowing visual desktop frame + custom DeepLink cursor on the target monitor and arm the global ESC kill-switch.",
                Schema(new JsonObject
                {
                    ["monitor_index"] = Prop("integer", "Optional 1-based monitor index from desktop_list_monitors."),
                    ["task_label"] = Prop("string", "Short description shown in the top HUD pill and cursor tag.")
                })),

            Tool("desktop_pause_for_user",
                "Cleanly pause desktop control and hand input back to the user (switches frame to warm amber 'Your Turn', hides DeepLink cursor, disarms ESC). Use whenever you encounter an unfamiliar screen/mode, need operator credentials/PIN/card input, or want user confirmation before making a risky change.",
                Schema(new JsonObject
                {
                    ["reason"] = Prop("string", "Short message shown in the amber HUD pill (e.g. 'Waiting for operator login' or 'Confirm before restarting service').")
                })),

            Tool("desktop_end_session",
                "End the active computer-use session, disarm ESC, and hide the glowing monitor frame + custom cursor. Always call when done.",
                Schema(new JsonObject())),

            Tool("desktop_see_screen",
                "Capture the framed monitor (screenshot + numbered Windows UI Automation elements), OR pass all_monitors=true to view ALL connected monitors simultaneously in one labeled panoramic grid when the user didn't specify a monitor.",
                Schema(new JsonObject
                {
                    ["all_monitors"] = Prop("boolean", "Set true to capture ALL connected monitors at once into a single labeled overview grid (ideal when the user says 'look at my screen' without naming a monitor)."),
                    ["monitor_index"] = Prop("integer", "Optional 1-based monitor index to switch the glowing DeepLink frame onto and capture in one step."),
                    ["grid"] = Prop("boolean", "Overlay a translucent 100px precision coordinate ruler grid on the captured image (invisible on the user's monitor). Auto-enabled for browsers, remote desktop viewers, and sparse-UIA screens; pass true/false to force."),
                    ["annotate"] = Prop("boolean", "Draw numbered [1]..[N] Set-of-Mark boxes over interactive UI elements (default true; consider false alongside grid=true inside remote desktop canvases)."),
                    ["include_ui_tree"] = Prop("boolean", "Include numbered UI Automation elements in the text output (default true)."),
                    ["full_resolution"] = Prop("boolean", "Capture native resolution instead of downscaled fast image (default false; use true for tiny text/logs or remote sessions)."),
                    ["wait_stable"] = Prop("boolean", "Wait briefly until screen repaints/loading spinners settle before capturing (default false on standalone see_screen; auto-enabled on see_after)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability when wait_stable is true (default 1200-2000ms)."),
                    ["region"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Optional crop region in previous screenshot coordinates to zoom into small UI or logs.",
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
                "Ultra-fast (~50ms) zero-image UI tree + open window scan on the framed monitor. Refreshes clickable element_ids without sending a screenshot — ideal for quick verification or finding buttons.",
                Schema(new JsonObject())),

            Tool("desktop_wait_for",
                "Smart event-driven wait: polls every 100ms until a matching window or UI element appears (much faster than fixed waits), optionally returning a fresh screenshot immediately.",
                Schema(new JsonObject
                {
                    ["window_title"] = Prop("string", "Wait until a visible window title contains this text."),
                    ["process_name"] = Prop("string", "Wait until a window of this process appears (e.g. 'notepad', 'msedge')."),
                    ["element_name"] = Prop("string", "Wait until an interactive UI element name/value contains this text."),
                    ["timeout_ms"] = Prop("integer", "Max wait time in ms (default 5000)."),
                    ["see_after"] = Prop("boolean", "Attach a fresh screenshot + UI tree as soon as matched (default true).")
                })),

            Tool("desktop_click",
                "Click a UI element or coordinate on the framed monitor with custom Gemini cursor glide, click burst, and optional immediate follow-up screenshot.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Preferred: element ID from the latest desktop_see_screen or desktop_read_ui."),
                    ["x"] = Prop("integer", "Screenshot X coordinate (0..imageWidth) if not using element_id."),
                    ["y"] = Prop("integer", "Screenshot Y coordinate (0..imageHeight) if not using element_id."),
                    ["normalized"] = Prop("boolean", "Set true if passing normalized 0..1000 coordinates instead of screenshot pixels."),
                    ["button"] = PropEnum("Mouse button (default left).", "left", "right", "middle"),
                    ["clicks"] = Prop("integer", "Number of clicks: 1, 2, or 3 (default 1)."),
                    ["modifiers"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Optional modifier keys held during click (e.g. ['ctrl'], ['shift']).",
                        ["items"] = new JsonObject { ["type"] = "string" }
                    },
                    ["label"] = Prop("string", "Short visual action label shown on the HUD and custom cursor."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot + UI tree immediately after clicking (saves a full model turn!)."),
                    ["wait_stable"] = Prop("boolean", "Wait dynamically until the UI stops loading/animating before snapping see_after (default true unless settle_ms is set)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability (default 1200ms in Turbo, 1800ms in Balanced)."),
                    ["settle_ms"] = Prop("integer", "Optional fixed settle delay in ms before see_after capture.")
                })),

            Tool("desktop_move_or_drag",
                "Smoothly glide the Gemini cursor to hover or drag from a start target to a drop target.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Start/hover element ID."),
                    ["x"] = Prop("integer", "Start/hover screenshot X."),
                    ["y"] = Prop("integer", "Start/hover screenshot Y."),
                    ["drag"] = Prop("boolean", "Set true to drag to (to_x, to_y) or to_element_id."),
                    ["to_element_id"] = Prop("integer", "Drop target element ID."),
                    ["to_x"] = Prop("integer", "Drop target screenshot X."),
                    ["to_y"] = Prop("integer", "Drop target screenshot Y."),
                    ["button"] = PropEnum("Mouse button for drag (default left).", "left", "right", "middle"),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after completing the move/drag.")
                })),

            Tool("desktop_scroll",
                "Scroll vertically and/or horizontally at the current cursor or a target element/point.",
                Schema(new JsonObject
                {
                    ["delta_y"] = Prop("integer", "Vertical wheel notches: positive scrolls UP, negative scrolls DOWN."),
                    ["delta_x"] = Prop("integer", "Horizontal wheel notches: positive RIGHT, negative LEFT."),
                    ["element_id"] = Prop("integer", "Optional element ID to position cursor over before scrolling."),
                    ["x"] = Prop("integer", "Optional screenshot X."),
                    ["y"] = Prop("integer", "Optional screenshot Y."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after scrolling.")
                })),

            Tool("desktop_type",
                "Type Unicode text into the active control (or click an element/coordinate first). Automatically uses fast clipboard paste for longer text.",
                Schema(new JsonObject
                {
                    ["text"] = Prop("string", "Exact text to type."),
                    ["element_id"] = Prop("integer", "Optional element ID to click and focus before typing."),
                    ["x"] = Prop("integer", "Optional screenshot X to click before typing."),
                    ["y"] = Prop("integer", "Optional screenshot Y to click before typing."),
                    ["clear_first"] = Prop("boolean", "Send Ctrl+A and Backspace before typing (default false)."),
                    ["press_enter"] = Prop("boolean", "Press Enter after typing (default false)."),
                    ["use_clipboard"] = Prop("boolean", "Force clipboard paste (auto-enabled for longer strings; restores prior clipboard)."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after typing.")
                }, "text")),

            Tool("desktop_press_keys",
                "Press a key or keyboard shortcut chord (e.g. 'Enter', 'Tab', 'Ctrl+S', 'Ctrl+L', 'Win+R', 'Alt+F4').",
                Schema(new JsonObject
                {
                    ["keys"] = Prop("string", "Key name or '+'-separated chord."),
                    ["see_after"] = Prop("boolean", "Return an updated screenshot immediately after pressing keys.")
                }, "keys")),

            Tool("desktop_run_actions",
                "FASTEST WAY TO WORK: Execute a full multi-step sequence in ONE tool call and return a settled screenshot at the end. No need to read individual sub-tool schemas; use the step formats below directly.",
                Schema(new JsonObject
                {
                    ["steps"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Ordered step objects, each with 'action' + fields: " +
                            "'launch_app' {target, arguments?, move_to_framed_monitor?} | " +
                            "'windows' {window_action:'list'|'focus'|'maximize'|'minimize'|'move_to_framed_monitor', title?, process_name?, maximize?} | " +
                            "'wait_for' {window_title?, process_name?, element_name?, timeout_ms?} | " +
                            "'click' {element_id? OR x,y, button?, clicks?, modifiers?, label?} | " +
                            "'type' {text, element_id? OR x,y?, clear_first?, press_enter?, use_clipboard?} | " +
                            "'press_keys' {keys (e.g. 'Ctrl+L','Enter','Alt+F4')} | " +
                            "'scroll' {delta_y?, delta_x?, element_id? OR x,y?} | " +
                            "'move'/'drag' {element_id? OR x,y, drag?, to_element_id? OR to_x,to_y} | " +
                            "'wait' {ms}.",
                        ["items"] = new JsonObject { ["type"] = "object" }
                    },
                    ["screenshot_after"] = Prop("boolean", "Capture and return a fresh screenshot + UI tree after all steps finish (default true)."),
                    ["wait_stable"] = Prop("boolean", "Wait dynamically until UI settles before taking screenshot_after (default true)."),
                    ["wait_stable_ms"] = Prop("integer", "Max ms to wait for visual stability before screenshot_after.")
                }, "steps")),

            Tool("desktop_windows",
                "List open desktop windows, or focus, maximize, minimize, or move a window into the framed monitor.",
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
                "Draw a glowing callout box with a text label centered on a UI element or (x, y) coordinate on the framed monitor without clicking.",
                Schema(new JsonObject
                {
                    ["element_id"] = Prop("integer", "Element ID to highlight."),
                    ["x"] = Prop("integer", "Center screenshot X if not using element_id."),
                    ["y"] = Prop("integer", "Center screenshot Y if not using element_id."),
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
