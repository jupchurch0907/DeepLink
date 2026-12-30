using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeminiDesktop.Automation;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;

namespace DeepLink.Tests;

internal static class AssertEx
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    public static void False(bool condition, string message) =>
        True(!condition, message);

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed ({message}): expected '{expected}', got '{actual}'.");
    }

    public static void Contains(string expectedSubstring, string actual, string message)
    {
        if (actual == null || !actual.Contains(expectedSubstring, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Assertion failed ({message}): expected '{expectedSubstring}' inside:\n{actual}");
    }
}

internal static class Program
{
    private static readonly string[] ExpectedTools =
    {
        "desktop_list_monitors",
        "desktop_start_session",
        "desktop_pause_for_user",
        "desktop_end_session",
        "desktop_see_screen",
        "desktop_read_ui",
        "desktop_read_text",
        "desktop_wait_for",
        "desktop_click",
        "desktop_move_or_drag",
        "desktop_scroll",
        "desktop_type",
        "desktop_press_keys",
        "desktop_run_actions",
        "desktop_windows",
        "desktop_launch_app",
        "desktop_clipboard",
        "desktop_highlight"
    };

    private static readonly string[] ExpectedEagerTools =
    {
        "desktop_see_screen",
        "desktop_read_ui",
        "desktop_click",
        "desktop_type",
        "desktop_run_actions",
        "desktop_pause_for_user",
        "desktop_end_session"
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--bench-p9", StringComparer.OrdinalIgnoreCase))
        {
            await P9LocalExecutionTests.RunBenchmarksAsync();
            return 0;
        }

        bool canaryFail = args.Contains("--canary-fail", StringComparer.OrdinalIgnoreCase);

        var tests = new List<(string Name, Func<Task> Run)>
        {
            ("P0.1_ToolInventoryAndEagerRegistrationsMatch", P0_ToolInventoryAndEagerRegistrationsMatchAsync),
            ("P0.2_IsolatedPipeFailureNeverFallsBackOrSpawnsHost", P0_IsolatedPipeFailureNeverFallsBackOrSpawnsHostAsync),
            ("P0.3_UniqueSaveButtonDispatchesSingleHeadlessClick", P0_UniqueSaveButtonDispatchesSingleHeadlessClickAsync),
            ("P0.4_AbsentLabelFailsWithZeroHeadlessInput", P0_AbsentLabelFailsWithZeroHeadlessInputAsync)
        };
        tests.AddRange(P1TargetSafetyTests.GetTests());
        tests.AddRange(P2HonestWaitsTests.GetTests());
        tests.AddRange(P3ReliabilityAndStopTests.GetTests());
        tests.AddRange(P4UserControlAndFocusTests.GetTests());
        tests.AddRange(P5VerifiedBatchesTests.GetTests());
        tests.AddRange(P6EfficientObservationTests.GetTests());
        tests.AddRange(P7InteractionAndTurnsTests.GetTests());
        tests.AddRange(P8CompatibilityAndPackagingTests.GetTests());
        tests.AddRange(P9LocalExecutionTests.GetTests());

        if (canaryFail)
        {
            tests.Add(("P0.Canary_IntentionalBrokenAssertion", () =>
            {
                AssertEx.True(false, "Intentional canary failure check");
                return Task.CompletedTask;
            }));
        }

        if (tests.Count == 0)
        {
            Console.Error.WriteLine("FAIL: Zero tests registered.");
            return 1;
        }

        int passed = 0;
        int failed = 0;

        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        Console.WriteLine($"Summary: {passed} passed, {failed} failed, {tests.Count} total.");
        return (failed == 0 && passed > 0) ? 0 : 1;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")) &&
                File.Exists(Path.Combine(dir.FullName, "mcp_config.template.json")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing plugin.json.");
    }

    private static Task P0_ToolInventoryAndEagerRegistrationsMatchAsync()
    {
        var tools = McpStdioServer.BuildToolDefinitions();
        var names = tools.Select(t => t?["name"]?.GetValue<string>() ?? string.Empty).ToList();

        AssertEx.Equal(18, names.Count, "MCP tool count must remain 18");
        AssertEx.Equal(18, names.Distinct(StringComparer.Ordinal).Count(), "MCP tool names must be unique");
        foreach (var expected in ExpectedTools)
        {
            AssertEx.True(names.Contains(expected, StringComparer.Ordinal), $"Missing expected tool '{expected}'");
        }

        string repoRoot = FindRepoRoot();
        string templateJson = File.ReadAllText(Path.Combine(repoRoot, "mcp_config.template.json"));
        using var doc = JsonDocument.Parse(templateJson);
        var toolsObj = doc.RootElement.GetProperty("mcpServers").GetProperty("desktop").GetProperty("tools");
        var eagerFromTemplate = toolsObj.EnumerateObject()
            .Where(p => p.Value.TryGetProperty("eager", out var e) && e.GetBoolean())
            .Select(p => p.Name)
            .ToList();

        AssertEx.Equal(7, eagerFromTemplate.Count, "Eager tool count in mcp_config.template.json must remain 7");
        foreach (var eager in ExpectedEagerTools)
        {
            AssertEx.True(eagerFromTemplate.Contains(eager, StringComparer.Ordinal), $"Missing eager tool '{eager}' in template");
            AssertEx.True(names.Contains(eager, StringComparer.Ordinal), $"Eager tool '{eager}' missing from server definitions");
        }

        string installPs1 = File.ReadAllText(Path.Combine(repoRoot, "install.ps1"));
        foreach (var eager in ExpectedEagerTools)
        {
            AssertEx.Contains($"\"{eager}\"", installPs1, $"install.ps1 Write-McpConfig must include eager tool '{eager}'");
        }

        return Task.CompletedTask;
    }

    private static async Task P0_IsolatedPipeFailureNeverFallsBackOrSpawnsHostAsync()
    {
        string isolatedPipe = $"GeminiDesktop.IPC.Test.Absent.{Guid.NewGuid():N}";
        using var transport = new NamedPipeIpcClientTransport(isolatedPipe, allowAutoStart: false, connectTimeoutMs: 60);

        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 99,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "desktop_list_monitors",
                ["arguments"] = new JsonObject()
            }
        };

        var resp = await McpStdioServer.ProcessJsonRpcLineAsync(req.ToJsonString(), transport);
        AssertEx.True(resp != null, "Expected JSON-RPC response node");
        bool isError = resp!["result"]?["isError"]?.GetValue<bool>() ?? false;
        string text = resp["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;

        AssertEx.True(isError, "Isolated absent test pipe must fail closed without falling back to live pipe");
        AssertEx.Contains("PIPE_UNAVAILABLE", text, "Expected PIPE_UNAVAILABLE diagnostic");
    }

    private static async Task P0_UniqueSaveButtonDispatchesSingleHeadlessClickAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1,
            ControlType = "Button",
            Name = "Save",
            AutomationId = "btnSave",
            ScreenX = 400,
            ScreenY = 300,
            ScreenW = 80,
            ScreenH = 32,
            ClickScreenX = 440,
            ClickScreenY = 316
        });

        var (isError, text, _) = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_name = "Save",
            control_type = "Button",
            see_after = false
        });

        AssertEx.False(isError, $"Expected unique Save button click to succeed, got: {text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 recorded click");
        AssertEx.Equal("click", rig.Input.Actions[0].Kind, "Expected click action");
        AssertEx.Equal(440, rig.Input.Actions[0].X, "Click X coordinate");
        AssertEx.Equal(316, rig.Input.Actions[0].Y, "Click Y coordinate");
    }

    private static async Task P0_AbsentLabelFailsWithZeroHeadlessInputAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1,
            ControlType = "Button",
            Name = "Cancel",
            ScreenX = 500,
            ScreenY = 300,
            ScreenW = 80,
            ScreenH = 32,
            ClickScreenX = 540,
            ClickScreenY = 316
        });

        var (isError, text, _) = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_name = "Publish Now",
            see_after = false
        });

        AssertEx.True(isError, $"Absent label must return isError=true, got: {text}");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Absent label must dispatch zero input actions");
    }
}
