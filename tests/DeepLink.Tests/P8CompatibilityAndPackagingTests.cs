using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

internal static class P8CompatibilityAndPackagingTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P8.1_ToolSchemasBackwardCompatibleSuperset_TemplateAndInstallConfigParity_UnicodeEscaping_AndVersionSync",
            ToolSchemasBackwardCompatibleSuperset_TemplateAndInstallConfigParity_UnicodeEscaping_AndVersionSyncAsync);
        yield return ("P8.2_InstallContract_ReleaseAndCiStagingExcludesTestsAndImplementationGuide",
            InstallContract_ReleaseAndCiStagingExcludesTestsAndImplementationGuideAsync);
        yield return ("P8.3_SyntheticAcceptanceBenchmarks_ZeroWrongTargetZeroDuplicateZeroPostStop_AndTelemetry",
            SyntheticAcceptanceBenchmarks_ZeroWrongTargetZeroDuplicateZeroPostStop_AndTelemetryAsync);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")) &&
                File.Exists(Path.Combine(dir.FullName, "install.ps1")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    // Baseline v1.6.0 MCP tool inventory, required parameters, and core property schemas captured at P0
    private static readonly Dictionary<string, (string[] Required, Dictionary<string, string> BaselineProps)> BaselineV160Schemas = new(StringComparer.Ordinal)
    {
        ["desktop_list_monitors"] = (Array.Empty<string>(), new()),
        ["desktop_start_session"] = (Array.Empty<string>(), new() { ["monitor_index"] = "integer", ["task_label"] = "string" }),
        ["desktop_pause_for_user"] = (Array.Empty<string>(), new() { ["reason"] = "string" }),
        ["desktop_end_session"] = (Array.Empty<string>(), new()),
        ["desktop_see_screen"] = (Array.Empty<string>(), new()
        {
            ["all_monitors"] = "boolean", ["monitor_index"] = "integer", ["window_title"] = "string",
            ["process_name"] = "string", ["focus_window"] = "boolean", ["include_image"] = "boolean",
            ["grid"] = "boolean", ["annotate"] = "boolean", ["include_ui_tree"] = "boolean",
            ["ocr"] = "boolean", ["full_resolution"] = "boolean", ["wait_stable"] = "boolean",
            ["wait_stable_ms"] = "integer", ["region"] = "object"
        }),
        ["desktop_read_ui"] = (Array.Empty<string>(), new()),
        ["desktop_read_text"] = (Array.Empty<string>(), new()),
        ["desktop_wait_for"] = (Array.Empty<string>(), new()
        {
            ["window_title"] = "string", ["process_name"] = "string", ["element_name"] = "string",
            ["text"] = "string", ["visual_change"] = "boolean", ["timeout_ms"] = "integer",
            ["see_after"] = "boolean", ["include_image"] = "boolean"
        }),
        ["desktop_click"] = (Array.Empty<string>(), new()
        {
            ["element_id"] = "integer", ["element_name"] = "string", ["automation_id"] = "string",
            ["control_type"] = "string", ["text"] = "string", ["near_text"] = "string",
            ["match_index"] = "integer", ["x"] = "integer", ["y"] = "integer",
            ["normalized"] = "boolean", ["direct_uia"] = "boolean", ["button"] = "string",
            ["clicks"] = "integer", ["modifiers"] = "array", ["label"] = "string",
            ["see_after"] = "boolean", ["include_image"] = "boolean", ["wait_stable"] = "boolean",
            ["wait_stable_ms"] = "integer", ["settle_ms"] = "integer"
        }),
        ["desktop_move_or_drag"] = (Array.Empty<string>(), new()
        {
            ["element_id"] = "integer", ["element_name"] = "string", ["text"] = "string",
            ["near_text"] = "string", ["x"] = "integer", ["y"] = "integer",
            ["normalized"] = "boolean", ["drag"] = "boolean", ["to_element_id"] = "integer",
            ["to_element_name"] = "string", ["to_text"] = "string", ["to_near_text"] = "string",
            ["to_x"] = "integer", ["to_y"] = "integer", ["button"] = "string", ["see_after"] = "boolean"
        }),
        ["desktop_scroll"] = (Array.Empty<string>(), new()
        {
            ["delta_y"] = "integer", ["delta_x"] = "integer", ["element_id"] = "integer",
            ["element_name"] = "string", ["text"] = "string", ["near_text"] = "string",
            ["x"] = "integer", ["y"] = "integer", ["normalized"] = "boolean",
            ["see_after"] = "boolean", ["include_image"] = "boolean"
        }),
        ["desktop_type"] = (new[] { "text" }, new()
        {
            ["text"] = "string", ["element_id"] = "integer", ["element_name"] = "string",
            ["automation_id"] = "string", ["control_type"] = "string", ["target_text"] = "string",
            ["near_text"] = "string", ["x"] = "integer", ["y"] = "integer",
            ["normalized"] = "boolean", ["clear_first"] = "boolean", ["press_enter"] = "boolean",
            ["use_clipboard"] = "boolean", ["direct_uia"] = "boolean", ["see_after"] = "boolean",
            ["include_image"] = "boolean"
        }),
        ["desktop_press_keys"] = (new[] { "keys" }, new()
        {
            ["keys"] = "string", ["see_after"] = "boolean", ["include_image"] = "boolean"
        }),
        ["desktop_run_actions"] = (new[] { "steps" }, new()
        {
            ["steps"] = "array", ["screenshot_after"] = "boolean", ["include_image"] = "boolean",
            ["wait_stable"] = "boolean", ["wait_stable_ms"] = "integer", ["grid"] = "boolean",
            ["annotate"] = "boolean", ["ocr"] = "boolean", ["full_resolution"] = "boolean"
        }),
        ["desktop_windows"] = (Array.Empty<string>(), new()
        {
            ["action"] = "string", ["title"] = "string", ["process_name"] = "string",
            ["handle"] = "integer", ["maximize"] = "boolean", ["see_after"] = "boolean"
        }),
        ["desktop_launch_app"] = (new[] { "target" }, new()
        {
            ["target"] = "string", ["arguments"] = "string", ["move_to_framed_monitor"] = "boolean", ["see_after"] = "boolean"
        }),
        ["desktop_clipboard"] = (Array.Empty<string>(), new()
        {
            ["action"] = "string", ["text"] = "string"
        }),
        ["desktop_highlight"] = (Array.Empty<string>(), new()
        {
            ["element_id"] = "integer", ["element_name"] = "string", ["text"] = "string",
            ["near_text"] = "string", ["x"] = "integer", ["y"] = "integer",
            ["normalized"] = "boolean", ["width"] = "integer", ["height"] = "integer",
            ["label"] = "string", ["duration_ms"] = "integer"
        })
    };

    private static readonly string[] ExpectedEagerSet =
    {
        "desktop_see_screen",
        "desktop_read_ui",
        "desktop_click",
        "desktop_type",
        "desktop_run_actions",
        "desktop_pause_for_user",
        "desktop_end_session"
    };

    private static Task ToolSchemasBackwardCompatibleSuperset_TemplateAndInstallConfigParity_UnicodeEscaping_AndVersionSyncAsync()
    {
        string root = FindRepoRoot();

        // 1. Compare all 18 tool names, required arguments, and property schemas against P0 v1.6.0 baseline
        var builtTools = McpStdioServer.BuildToolDefinitions();
        AssertEx.Equal(18, builtTools.Count, "Exact 18 MCP tools required");

        foreach (var node in builtTools)
        {
            string name = node?["name"]?.GetValue<string>() ?? string.Empty;
            AssertEx.True(BaselineV160Schemas.TryGetValue(name, out var baseline), $"Unexpected tool '{name}'");

            var schema = node!["inputSchema"] as JsonObject ?? throw new InvalidOperationException($"Missing inputSchema on {name}");
            var actualReq = schema["required"] is JsonArray reqArr
                ? reqArr.Select(r => r?.GetValue<string>() ?? string.Empty).OrderBy(s => s, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            var expectedReq = baseline.Required.OrderBy(s => s, StringComparer.Ordinal).ToArray();

            AssertEx.Equal(string.Join(",", expectedReq), string.Join(",", actualReq),
                $"Required argument set must not add breaking required fields on '{name}'");

            var props = schema["properties"] as JsonObject ?? throw new InvalidOperationException($"Missing properties on {name}");
            foreach (var (propName, expectedType) in baseline.BaselineProps)
            {
                AssertEx.True(props.ContainsKey(propName), $"Baseline property '{propName}' missing on '{name}'");
                string actualType = props[propName]?["type"]?.GetValue<string>() ?? string.Empty;
                AssertEx.Equal(expectedType, actualType, $"Property '{name}.{propName}' must preserve type '{expectedType}'");
            }
        }

        // 2. Compare mcp_config.template.json AND install.ps1 Write-McpConfig implementation (including spaces + Unicode path escaping!)
        using var templateDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "mcp_config.template.json")));
        var tmplServer = templateDoc.RootElement.GetProperty("mcpServers").GetProperty("desktop");
        AssertEx.Equal("--mcp", tmplServer.GetProperty("args")[0].GetString(), "Template must pass --mcp");
        var tmplEager = tmplServer.GetProperty("tools").EnumerateObject()
            .Where(p => p.Value.GetProperty("eager").GetBoolean())
            .Select(p => p.Name)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        string installPs1 = File.ReadAllText(Path.Combine(root, "install.ps1"));
        var hereMatch = Regex.Match(installPs1, @"function\s+Write-McpConfig[\s\S]*?\$json\s*=\s*@""\r?\n([\s\S]*?)\r?\n""@");
        AssertEx.True(hereMatch.Success, "Could not locate Write-McpConfig JSON template inside install.ps1");

        // Simulate Write-McpConfig's exact escaping rule on a path with spaces, quotes-safe characters, and Unicode
        string unicodeExePath = @"C:\Users\Jöhn Café 日本語 αβγ\OneDrive - Org\.gemini\config\plugins\windows-computer-use\bin\GeminiDesktop.exe";
        string escapedExe = unicodeExePath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string renderedJson = hereMatch.Groups[1].Value.Replace("$escapedExe", escapedExe);

        // Verify UTF-8 no-BOM roundtrip in an isolated disposable temp file (never touching %USERPROFILE%\.gemini)
        string tempDir = Path.Combine(Path.GetTempPath(), $"deeplink-p8-cfg-{Guid.NewGuid():N}", "Café 日本語 Space");
        Directory.CreateDirectory(tempDir);
        try
        {
            string tempCfgPath = Path.Combine(tempDir, "mcp_config.json");
            File.WriteAllText(tempCfgPath, renderedJson + "\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            byte[] rawBytes = File.ReadAllBytes(tempCfgPath);
            AssertEx.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF,
                "Generated mcp_config.json must be UTF-8 without BOM");

            using var installDoc = JsonDocument.Parse(File.ReadAllText(tempCfgPath, Encoding.UTF8));
            var instServer = installDoc.RootElement.GetProperty("mcpServers").GetProperty("desktop");
            AssertEx.Equal(unicodeExePath, instServer.GetProperty("command").GetString(),
                "Write-McpConfig must round-trip paths with spaces and Unicode identically");
            AssertEx.Equal("--mcp", instServer.GetProperty("args")[0].GetString(), "Write-McpConfig must pass --mcp");

            var instEager = instServer.GetProperty("tools").EnumerateObject()
                .Where(p => p.Value.GetProperty("eager").GetBoolean())
                .Select(p => p.Name)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            var expectedSorted = ExpectedEagerSet.OrderBy(s => s, StringComparer.Ordinal).ToArray();
            AssertEx.Equal(string.Join(",", expectedSorted), string.Join(",", tmplEager), "mcp_config.template.json eager tools mismatch");
            AssertEx.Equal(string.Join(",", expectedSorted), string.Join(",", instEager), "install.ps1 Write-McpConfig eager tools mismatch");
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(tempDir)!, recursive: true); } catch { }
        }

        // 3. Verify version consistency across plugin.json, GeminiDesktop.csproj, McpStdioServer.cs, docs/index.html, and ControlPanelWindow.xaml
        using var pluginDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "plugin.json")));
        string pluginId = pluginDoc.RootElement.GetProperty("name").GetString() ?? "";
        string pluginVer = pluginDoc.RootElement.GetProperty("version").GetString() ?? "";
        AssertEx.Equal("windows-computer-use", pluginId, "Plugin ID must remain windows-computer-use");
        AssertEx.Equal("1.7.4", pluginVer, "Expected v1.7.4 release version");

        string csprojRaw = File.ReadAllText(Path.Combine(root, "src", "GeminiDesktop", "GeminiDesktop.csproj"));
        string mcpRaw = File.ReadAllText(Path.Combine(root, "src", "GeminiDesktop", "Mcp", "McpStdioServer.cs"));
        string docsRaw = File.ReadAllText(Path.Combine(root, "docs", "index.html"));
        string panelRaw = File.ReadAllText(Path.Combine(root, "src", "GeminiDesktop", "Overlay", "ControlPanelWindow.xaml"));

        AssertEx.Contains($"<Version>{pluginVer}</Version>", csprojRaw, "csproj version must match plugin.json");
        AssertEx.Contains($"[\"version\"] = \"{pluginVer}\"", mcpRaw, "MCP serverInfo.version must match plugin.json");
        AssertEx.Contains($"class=\"version-pill\">v{pluginVer}<", docsRaw, "docs/index.html version pill must match plugin.json");
        AssertEx.Contains("DeepLink v1.7.4", panelRaw, "ControlPanelWindow header version must display v1.7.4");
        AssertEx.Contains("DisplayMemberPath=\"Label\"", panelRaw, "MonitorCombo must bind DisplayMemberPath=Label so MonitorInfoDto never shows raw type name");
        AssertEx.Equal("Monitor 1 - 1920x1080", new MonitorInfoDto { Label = "Monitor 1 - 1920x1080" }.ToString(),
            "MonitorInfoDto.ToString() must return Label");

        string trayRaw = File.ReadAllText(Path.Combine(root, "src", "GeminiDesktop", "Host", "TrayHostApp.cs"));
        AssertEx.Contains("Standard (fast && crisp)", trayRaw, "WinForms tray menu must escape ampersands as &&");
        AssertEx.Contains("Instant Physical Takeover (Mouse && Keyboard)", trayRaw, "WinForms tray menu must escape ampersands as &&");

        return Task.CompletedTask;
    }

    private static Task InstallContract_ReleaseAndCiStagingExcludesTestsAndImplementationGuideAsync()
    {
        string root = FindRepoRoot();
        const string PublicOneLiner = "irm https://raw.githubusercontent.com/jupchurch0907/DeepLink/main/install.ps1 | iex";

        string readme = File.ReadAllText(Path.Combine(root, "README.md"));
        string docsHtml = File.ReadAllText(Path.Combine(root, "docs", "index.html"));
        AssertEx.Contains(PublicOneLiner, readme, "README.md must preserve exact one-command install");
        AssertEx.Contains(PublicOneLiner, docsHtml, "docs/index.html must preserve exact one-command install");

        string releaseYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "release.yml"));
        AssertEx.Contains("--self-contained true", releaseYml, "release.yml must publish self-contained win-x64");
        AssertEx.Contains("DeepLink-win-x64.zip", releaseYml, "release.yml must produce DeepLink-win-x64.zip");
        AssertEx.Contains("DeepLink-win-x64.zip.sha256", releaseYml, "release.yml must produce DeepLink-win-x64.zip.sha256");
        AssertEx.False(releaseYml.Contains("ANTIGRAVITY_IMPLEMENTATION", StringComparison.OrdinalIgnoreCase),
            "release.yml must never package ANTIGRAVITY_IMPLEMENTATION.md");
        AssertEx.False(releaseYml.Contains("DeepLink.Tests", StringComparison.OrdinalIgnoreCase),
            "release.yml must never package DeepLink.Tests");

        string installPs1 = File.ReadAllText(Path.Combine(root, "install.ps1"));
        var copyFnMatch = Regex.Match(installPs1, @"function\s+Copy-PluginFiles[\s\S]*?\n\}");
        AssertEx.True(copyFnMatch.Success, "install.ps1 must define Copy-PluginFiles");
        AssertEx.False(copyFnMatch.Value.Contains("tests", StringComparison.OrdinalIgnoreCase),
            "Copy-PluginFiles must never copy tests/");
        AssertEx.False(copyFnMatch.Value.Contains("ANTIGRAVITY_IMPLEMENTATION", StringComparison.OrdinalIgnoreCase),
            "Copy-PluginFiles must never copy ANTIGRAVITY_IMPLEMENTATION.md");

        string ciYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        AssertEx.Contains("DeepLink.Tests.csproj", ciYml, "ci.yml must run DeepLink.Tests");
        AssertEx.Contains("DeepLink-win-x64.zip.sha256", ciYml, "ci.yml must stage and verify ZIP + SHA-256 checksum");
        AssertEx.Contains("ANTIGRAVITY_IMPLEMENTATION", ciYml, "ci.yml must assert implementation guide is absent from staged ZIP & install dir");
        AssertEx.Contains("\"powershell\", \"pwsh\"", ciYml, "ci.yml must verify isolated installer config under both PowerShell 5.1 and 7");

        return Task.CompletedTask;
    }

    private static async Task SyntheticAcceptanceBenchmarks_ZeroWrongTargetZeroDuplicateZeroPostStop_AndTelemetryAsync()
    {
        int attempts = 0;
        int successes = 0;
        int wrongTargets = 0;
        int falseSuccesses = 0;
        int duplicateWrites = 0;
        int postStopActions = 0;

        static int CountFalseSuccess(bool reportedOk, bool independentlyConfirmed) =>
            (reportedOk && !independentlyConfirmed) ? 1 : 0;

        // Verify counter derivation itself detects a synthetic false-positive before running scenarios
        AssertEx.Equal(1, CountFalseSuccess(reportedOk: true, independentlyConfirmed: false),
            "Counter derivation must flag reportedOk=true when independent state is unconfirmed");
        AssertEx.Equal(0, CountFalseSuccess(reportedOk: false, independentlyConfirmed: false),
            "Honest failure when state is unconfirmed is not a false success");

        // Scenario 1: Delayed Save As dialog (+650ms appearance) -> 1 verified batch
        attempts++;
        using (var rig = new HeadlessTestRig())
        {
            bool fileSaved = false;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "MenuItem", Name = "Save As",
                ScreenX = 120, ScreenY = 90, ScreenW = 90, ScreenH = 26, ClickScreenX = 165, ClickScreenY = 103
            });

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.X == 165)
                {
                    rig.Clock.ScheduleAt(rig.Clock.ElapsedMs + 650, () =>
                    {
                        foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                        rig.Inspection.Windows.Add(new WindowInfoDto
                        {
                            Handle = 2020, Title = "Save As", ProcessName = "testapp", ProcessId = 1234,
                            MonitorIndex = 1, IsForeground = true, X = 300, Y = 200, Width = 600, Height = 420
                        });
                        rig.Inspection.Elements.Add(new UiElementInfo
                        {
                            Id = 10, WindowHandle = 2020, ControlType = "Edit", Name = "File name:", Value = "",
                            HasFocus = true, ScreenX = 380, ScreenY = 480, ScreenW = 280, ScreenH = 28, ClickScreenX = 520, ClickScreenY = 494
                        });
                        rig.Inspection.Elements.Add(new UiElementInfo
                        {
                            Id = 11, WindowHandle = 2020, ControlType = "Button", Name = "Save",
                            ScreenX = 680, ScreenY = 530, ScreenW = 88, ScreenH = 30, ClickScreenX = 724, ClickScreenY = 545
                        });
                    });
                }
                else if (act.Kind == "type")
                {
                    var edit = rig.Inspection.Elements.FirstOrDefault(e => e.WindowHandle == 2020 && e.ControlType == "Edit");
                    if (edit != null) edit.Value = act.Text;
                }
                else if (act.Kind == "click" && act.X == 724)
                {
                    fileSaved = true;
                    rig.Inspection.Windows.RemoveAll(w => w.Handle == 2020);
                    rig.Inspection.Elements.RemoveAll(e => e.WindowHandle == 2020);
                    rig.Inspection.Windows[0].IsForeground = true;
                    rig.Inspection.Windows[0].Title = "report.txt - Test Workspace";
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                include_image = false,
                changes_only = true,
                steps = new object[]
                {
                    new { action = "click", element_name = "Save As", control_type = "MenuItem" },
                    new { action = "wait_for", window_title = "Save As", element_name = "File name:", timeout_ms = 3000 },
                    new { action = "type", element_name = "File name:", control_type = "Edit", text = "report.txt", use_clipboard = false },
                    new { action = "click", element_name = "Save", control_type = "Button", expect = new { window_title = "report.txt - Test Workspace" } }
                }
            });

            bool independentStateOk = fileSaved &&
                                      rig.Input.Actions.Any(a => a.Kind == "type" && a.Text == "report.txt") &&
                                      rig.Inspection.Windows[0].Title == "report.txt - Test Workspace";
            falseSuccesses += CountFalseSuccess(!res.IsError, independentStateOk);
            if (rig.Input.Actions.Count(a => a.Kind == "click" && a.X == 724) > 1) duplicateWrites++;
            AssertEx.False(res.IsError, $"Scenario 1 (Save As) failed: {res.Text}");
            AssertEx.True(independentStateOk, "Scenario 1: expected independent Save As state confirmed");
            successes++;
        }

        // Scenario 2: Repeated rows (Warehouse 1, Warehouse 2, Warehouse 3) -> hit ONLY Warehouse 2
        attempts++;
        using (var rig = new HeadlessTestRig())
        {
            int wh2Clicks = 0;
            for (int r = 1; r <= 3; r++)
            {
                int y = 180 + r * 70;
                rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine($"Warehouse {r}", 120, y));
                rig.Inspection.Elements.Add(new UiElementInfo
                {
                    Id = r * 10, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "unchecked",
                    ScreenX = 340, ScreenY = y - 4, ScreenW = 90, ScreenH = 26, ClickScreenX = 385, ClickScreenY = y + 9
                });
                rig.Inspection.Elements.Add(new UiElementInfo
                {
                    Id = r * 10 + 1, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
                    ScreenX = 480, ScreenY = y - 4, ScreenW = 80, ScreenH = 28, ClickScreenX = 520, ClickScreenY = y + 10
                });
            }

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                {
                    int row2Y = 180 + 2 * 70;
                    if (Math.Abs((act.Y ?? 0) - (row2Y + 9)) <= 6 && act.X == 385)
                        rig.Inspection.Elements.First(e => e.Id == 20).ToggleState = "checked";
                    else if (Math.Abs((act.Y ?? 0) - (row2Y + 10)) <= 6 && act.X == 520)
                        wh2Clicks++;
                    else
                        wrongTargets++;
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                include_image = false,
                changes_only = true,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", near_text = "Warehouse 2", @checked = true },
                    new { action = "click", element_name = "Edit", control_type = "Button", near_text = "Warehouse 2" }
                }
            });

            bool independentStateOk = wh2Clicks == 1 &&
                                      rig.Inspection.Elements.First(e => e.Id == 20).ToggleState == "checked" &&
                                      rig.Inspection.Elements.First(e => e.Id == 10).ToggleState == "unchecked" &&
                                      rig.Inspection.Elements.First(e => e.Id == 30).ToggleState == "unchecked";
            falseSuccesses += CountFalseSuccess(!res.IsError, independentStateOk);
            if (wh2Clicks > 1) duplicateWrites++;
            AssertEx.False(res.IsError, $"Scenario 2 (Warehouse 2) failed: {res.Text}");
            AssertEx.True(independentStateOk, "Scenario 2: expected Warehouse 2 checked and clicked once with siblings untouched");
            successes++;
        }

        // Scenario 3: Scrolling browser form -> scroll reveals Submit button -> post-scroll settle + click
        attempts++;
        using (var rig = new HeadlessTestRig())
        {
            rig.Inspection.Windows[0].ProcessName = "msedge";
            rig.Inspection.Windows[0].Title = "Application Form - Microsoft Edge";
            bool submitted = false;

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "scroll")
                {
                    rig.Inspection.VisualRevision++;
                    rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Submit Application", 460, 620));
                }
                else if (act.Kind == "click")
                {
                    if (Math.Abs((act.Y ?? 0) - 629) <= 20)
                    {
                        submitted = true;
                        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Confirmation #8841", 460, 670));
                    }
                    else
                    {
                        wrongTargets++;
                    }
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                include_image = false,
                changes_only = true,
                steps = new object[]
                {
                    new { action = "scroll", delta_y = -6, x = 500, y = 500 },
                    new { action = "click", text = "Submit Application", expect = new { text = "Confirmation #8841" } }
                }
            });

            bool independentStateOk = submitted &&
                                      rig.Input.Actions.Count(a => a.Kind == "click") == 1 &&
                                      rig.Inspection.OcrLines.Any(l => l.Text == "Confirmation #8841");
            falseSuccesses += CountFalseSuccess(!res.IsError, independentStateOk);
            if (rig.Input.Actions.Count(a => a.Kind == "click") > 1) duplicateWrites++;
            AssertEx.False(res.IsError, $"Scenario 3 (Scroll form) failed: {res.Text}");
            AssertEx.True(independentStateOk, "Scenario 3: expected submitted=true and confirmation visible");
            successes++;
        }

        // Scenario 4: Remote canvas (mstsc, 0 UIA elements, OCR-only target on secondary negative-origin display)
        attempts++;
        var mon1 = new MonitorInfoDto { Index = 1, Label = "Mon 1", IsPrimary = true, X = 0, Y = 0, Width = 1920, Height = 1080, WorkWidth = 1920, WorkHeight = 1040 };
        var mon2 = new MonitorInfoDto { Index = 2, Label = "Mon 2 Remote", IsPrimary = false, X = -2560, Y = 0, Width = 2560, Height = 1440, WorkX = -2560, WorkWidth = 2560, WorkHeight = 1400 };
        using (var rig = new HeadlessTestRig(mon1, mon2))
        {
            rig.Inspection.Windows.Add(new WindowInfoDto
            {
                Handle = 5050, Title = "Remote Support - mstsc", ProcessName = "mstsc", ProcessId = 505,
                MonitorIndex = 2, IsForeground = true, X = -2400, Y = 80, Width = 2200, Height = 1200
            });
            var line = FakeDesktopInspectionProvider.MakeOcrLine("Run Diagnostics", -1500, 480);
            rig.Inspection.OcrLines.Add(line);
            bool remoteClicked = false;

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                {
                    if (Math.Abs((act.X ?? 0) - line.CenterScreenX) <= 8 && Math.Abs((act.Y ?? 0) - line.CenterScreenY) <= 8)
                    {
                        remoteClicked = true;
                        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Diagnostics Passed", -1500, 530));
                    }
                    else
                    {
                        wrongTargets++;
                    }
                }
            };

            await rig.CallMcpToolAsync("desktop_see_screen", new { window_title = "Remote Support", include_image = false });
            var res = await rig.CallMcpToolAsync("desktop_click", new
            {
                text = "Run Diagnostics",
                expect = new { text = "Diagnostics Passed" },
                see_after = true,
                include_image = false,
                changes_only = true
            });

            bool independentStateOk = remoteClicked &&
                                      rig.Input.Actions.Count(a => a.Kind == "click") == 1 &&
                                      rig.Inspection.OcrLines.Any(l => l.Text == "Diagnostics Passed");
            falseSuccesses += CountFalseSuccess(!res.IsError, independentStateOk);
            if (rig.Input.Actions.Count(a => a.Kind == "click") > 1) duplicateWrites++;
            AssertEx.False(res.IsError, $"Scenario 4 (Remote canvas) failed: {res.Text}");
            AssertEx.True(independentStateOk, "Scenario 4: expected remoteClicked=true and Diagnostics Passed");
            successes++;
        }

        // Scenario 5: Physical takeover mid-batch -> immediate stop with 0 post-stop actions
        attempts++;
        using (var rig = new HeadlessTestRig())
        {
            bool takeoverFired = false;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "StepOneBtn",
                ScreenX = 200, ScreenY = 200, ScreenW = 100, ScreenH = 32, ClickScreenX = 250, ClickScreenY = 216
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "StepTwoBtn",
                ScreenX = 360, ScreenY = 200, ScreenW = 100, ScreenH = 32, ClickScreenX = 410, ClickScreenY = 216
            });

            rig.Input.OnAction = act =>
            {
                if (takeoverFired)
                {
                    postStopActions++;
                    return;
                }
                if (act.Kind == "click" && act.X == 250)
                {
                    takeoverFired = true;
                    rig.Hooks.TriggerTakeover("User clicked physical mouse mid-batch");
                }
            };

            var batchRes = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "StepOneBtn", control_type = "Button" },
                    new { action = "click", element_name = "StepTwoBtn", control_type = "Button" }
                }
            });

            var retryAfterTakeover = await rig.CallMcpToolAsync("desktop_click", new { element_name = "StepTwoBtn", control_type = "Button" });

            // Neither the halted batch nor the retry during takeover completed StepTwoBtn -> reporting OK would be a false success!
            bool stepTwoCompleted = rig.Input.Actions.Any(a => a.Kind == "click" && a.X == 410);
            falseSuccesses += CountFalseSuccess(!batchRes.IsError, stepTwoCompleted);
            falseSuccesses += CountFalseSuccess(!retryAfterTakeover.IsError, stepTwoCompleted);

            AssertEx.True(batchRes.IsError && batchRes.Text.Contains("PAUSED_USER_TAKEOVER", StringComparison.Ordinal),
                $"Scenario 5 (Takeover mid-batch) unexpected batch result: {batchRes.Text}");
            AssertEx.True(retryAfterTakeover.IsError && postStopActions == 0,
                $"Scenario 5: expected retryAfterTakeover.IsError && postStopActions==0 (retry={retryAfterTakeover.Text}, postStop={postStopActions})");
            successes++;
        }

        // Scenario 6 (Negative control): Click whose expected postcondition NEVER occurs -> must report error, never false success!
        attempts++;
        using (var rig = new HeadlessTestRig())
        {
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "SubmitOrder",
                ScreenX = 240, ScreenY = 260, ScreenW = 120, ScreenH = 34, ClickScreenX = 300, ClickScreenY = 277
            });
            bool orderConfirmed = false;

            var negRes = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "SubmitOrder",
                control_type = "Button",
                expect = new { element_name = "Order Confirmed", timeout_ms = 200 },
                see_after = false
            });

            falseSuccesses += CountFalseSuccess(!negRes.IsError, orderConfirmed);
            if (rig.Input.Actions.Count(a => a.Kind == "click") > 1) duplicateWrites++;
            AssertEx.True(negRes.IsError, $"Scenario 6 (Negative control) must fail when postcondition never occurs: {negRes.Text}");
            AssertEx.Contains("POSTCONDITION_FAILED", negRes.Text, "Scenario 6: expected POSTCONDITION_FAILED");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Scenario 6: negative control must not retry click");
            successes++;
        }

        AssertEx.Equal(6, attempts, "Expected 6 measured synthetic scenarios (5 workflows + 1 negative control)");
        AssertEx.Equal(6, successes, "All 6 measured synthetic scenarios must meet their expected outcome");
        AssertEx.Equal(0, wrongTargets, "Zero wrong-target writes observed across the 6 measured scenarios");
        AssertEx.Equal(0, falseSuccesses, "Zero false successes derived from independent state across the 6 measured scenarios");
        AssertEx.Equal(0, duplicateWrites, "Zero duplicate writes observed across the 6 measured scenarios");
        AssertEx.Equal(0, postStopActions, "Zero post-stop actions observed across the 6 measured scenarios");
    }
}
