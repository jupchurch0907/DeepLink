# DeepLink

**Native Windows Computer-Use Plugin for Google Antigravity**

[![Platform: Windows 10/11 x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](#dependencies)
[![Runtime: .NET 9](https://img.shields.io/badge/Runtime-.NET%209%20WPF-512BD4?logo=dotnet&logoColor=white)](#dependencies)
[![Client: Google Antigravity](https://img.shields.io/badge/Client-Google%20Antigravity-4285F4)](#compatibility-scope)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](./LICENSE)

DeepLink gives **Google Antigravity** eyes and hands across your entire Windows desktop. Built as a native `.NET 9` WPF desktop host and local MCP server, it lets Antigravity see across all of your connected monitors, interact directly with native Windows applications, manage windows, fill forms, automate multi-step desktop workflows, and visually guide you on screen with full transparency and instant hardware kill-switch control.

> [!IMPORTANT]
> **Compatibility Scope (Antigravity Only):** DeepLink currently **only works through Google Antigravity prompting** (Antigravity App, Antigravity CLI, or Antigravity IDE on Windows). It relies on Antigravity's plugin system, bundled `deeplink-operator` subagent (`agents/deeplink-operator.md`), skill (`skills/windows-computer-use/SKILL.md`), routing rules (`rules/AGENTS.md`), and local MCP integration. Standalone packaging for other AI clients is not currently supported.

---

## What DeepLink Enables

Most AI coding tools are limited to terminals, files, and isolated headless browsers. DeepLink brings full visual desktop computer use directly to your live Windows environment:

1. **Native Windows App Control:** Click buttons, type into desktop apps, scroll lists, drag items, press keyboard shortcuts, read/write the clipboard, and launch programs directly on your real Windows desktop.
2. **Multi-Monitor Awareness and Window Management:** Capture every connected display simultaneously in a labeled panoramic grid, focus or arrange windows across monitors, and constrain clicks strictly inside the active framed display.
3. **Cross-App Desktop Workflows:** Move information between spreadsheets, local desktop software, browser tabs already open on your PC, and native Windows utilities without brittle scripts or manual copy-pasting.
4. **Guided Visual Interaction and Human-in-the-Loop Control:** Highlight specific UI controls without clicking, pause smoothly in an amber **"Your Turn"** state whenever logins, MFA prompts, or approvals are needed, lock everything read-only via **Observer Mode**, or hit physical **`ESC`** at any instant to halt immediately.
5. **Custom UIs, VMs, and Remote Windows:** For canvas apps, virtual machines, or remote desktop windows where standard Windows UI Automation cannot see inside the frame, DeepLink overlays an invisible 100px precision coordinate ruler grid (`grid: true`) and supports native-resolution region zoom.

Because DeepLink runs locally as an Antigravity plugin, it runs on your existing Google Antigravity plan with no separate API key or external cloud relay.

---

## Key Features (v1.7.0)

- **GPU-Accelerated DXGI Capture & Zero-Readback Dirty-Rect Observation:** Uses zero-dependency COM `IDXGIOutputDuplication` (~3–6ms warm capture, ~2ms GPU-retained dirty-rect polling with deferred CPU readback, automatic GDI fallback on HDR/rotated outputs) and a single-owner multi-consumer display broker so pages and animations settle cleanly without redundant frame copies.
- **3-Way Parallel Capture (DXGI + Native COM UIA3 + ROI-First Windows OCR):** Captures GPU pixels, single-IPC COM UIA3 trees (with `SetWinEventHook` change coalescing, popup/dropdown discovery, Z-order occlusion filtering, and clean pattern-verified states), and offline 1:1 native-resolution `Windows.Media.Ocr` (inspecting dirty regions first with bounded expansion) — zero external NuGet packages, zero API keys, and ~100ms end-to-end.
- **Verified Semantic Batching (`ensure_checked`, `expect`, `changes_only`):** Chain multi-step desktop workflows inside a single `desktop_run_actions` call (~50–150ms/step locally without screenshot-per-click round-trips) with upfront whole-batch validation, `ensure_checked` idempotent toggle verification, optional `expect` postconditions, strict normalized `near_text` disambiguation, and compact `changes_only` baseline diffs.
- **Adaptive Speed Profiles (Balanced / Turbo / Hyper) + Pre-Mouse-Down Recheck:** Eliminates Windows' default 15.6ms `Task.Delay` quantization via `timeBeginPeriod(1)`, adapts cursor glide to travel distance and target size, re-verifies live control identity right before mouse-down, and serializes ownership-verified clipboard pastes.
- **Direct Verified Batches + Fast Executor Subagent (`deeplink-operator`):** Executes short unambiguous sequences directly in one verified batch or delegates exploratory multi-turn workflows to the bundled `flash` executor (`agents/deeplink-operator.md`) alongside 7 eager-loaded core MCP tools.
- **Native Glowing DeepLink Cursor, Live Step Progress & Redaction:** Swaps the active Windows cursor to a high-DPI 32-bit ARGB glowing DeepLink pointer during live sessions with live HUD progress (`Step 1 of 3`, `Verifying 2 of 3`) while keeping raw typed text, secrets, and clipboard contents out of overlays and diagnostics.
- **0ms Physical Mouse & Keyboard Takeover + Instant `ESC` Kill-Switch:** Clicking or moving your physical mouse—or typing on your physical keyboard—during active control yields immediately into latched warm-amber *"Your Turn"* pause mode until you resume, alongside a low-level `WH_KEYBOARD_LL` global `ESC` kill-switch, observation-blocked `desktop_pause_for_user` credential hand-offs, non-replay IPC (`OUTCOME_UNKNOWN`), UIPI elevated-window blocking, and host-enforced **Read-Only Observer Mode**.

---

## Dependencies

DeepLink requires **Windows 10 or Windows 11 (64-bit / `win-x64`)** and **Google Antigravity**.

| Install Method | Required Dependencies |
| :--- | :--- |
| **Prebuilt GitHub Release** *(Recommended)* | Windows 10/11 (64-bit), Google Antigravity, built-in Windows PowerShell 5.1+. **No .NET installation required** (releases bundle the .NET 9 runtime). |
| **Build from Source** | Windows 10/11 (64-bit), Google Antigravity, [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (`net9.0-windows`), and Git. |

---

## Installation

All installation methods install DeepLink as a global Antigravity plugin at:

```text
%USERPROFILE%\.gemini\config\plugins\windows-computer-use\
```

The installer automatically generates a machine-local `mcp_config.json` (with core tools marked eager for faster startup) and adds a **DeepLink Control Panel** shortcut to your Start Menu.

> [!NOTE]
> **Unsigned Binary / Windows SmartScreen:** Prebuilt releases are compiled directly from this public repository by GitHub Actions (with published SHA-256 checksums), but `GeminiDesktop.exe` is currently **unsigned**. On first launch, Windows SmartScreen or antivirus software may prompt or require an exception (click **More info > Run anyway** on SmartScreen, or allow `%USERPROFILE%\.gemini\config\plugins\windows-computer-use\bin\GeminiDesktop.exe` in Windows Security). If you prefer to compile locally, use Method 3 (`.\install.ps1 -FromSource`).

### Method 1: One-Line PowerShell Install (Prebuilt Release)

Open PowerShell and run:

```powershell
irm https://raw.githubusercontent.com/jupchurch0907/DeepLink/main/install.ps1 | iex
```

This downloads the latest `DeepLink-win-x64.zip` from [GitHub Releases](https://github.com/jupchurch0907/DeepLink/releases), verifies its SHA-256 checksum, installs the plugin bundle into Antigravity, and writes your local `mcp_config.json`.

### Method 2: Manual Download from GitHub Releases

1. Download `DeepLink-win-x64.zip` from the [Releases page](https://github.com/jupchurch0907/DeepLink/releases).
2. Extract the zip file to a temporary folder.
3. Open PowerShell inside the extracted folder and run:

```powershell
.\install.ps1
```

### Method 3: Build and Install from Source

Requires the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) and Git:

```powershell
git clone https://github.com/jupchurch0907/DeepLink.git
cd DeepLink
.\install.ps1 -FromSource
```

Pass `-SelfContained` alongside `-FromSource` if you want a standalone runtime bundle, or `-NoShortcut` to skip creating the Start Menu shortcut.

### Verify Installation in Antigravity

1. Open or restart **Google Antigravity** so it discovers the new plugin directory.
2. Open **Plugins > Installed** (or **Customizations > Plugins**).
3. Confirm **DeepLink** appears in the list and is enabled.

### Uninstalling

Run the bundled uninstaller from the repo or from your installed plugin folder:

```powershell
& "$env:USERPROFILE\.gemini\config\plugins\windows-computer-use\uninstall.ps1"
```

Add `-RemoveSettings` to also delete saved preferences under `%LOCALAPPDATA%\GeminiDesktop\`. Restart Antigravity afterward to refresh the plugin list.

---

## How to Use DeepLink

Once installed and enabled, you do not need to launch `GeminiDesktop.exe` manually before chatting. When you ask Antigravity to view or interact with your desktop, Antigravity automatically connects to the DeepLink MCP server and starts the System Tray overlay host in the background.

### Prompting Examples in Antigravity

Because DeepLink bundles routing rules (`rules/AGENTS.md`), a skill (`skills/windows-computer-use/SKILL.md`), and a fast `deeplink-operator` subagent (`agents/deeplink-operator.md`), natural prompts trigger it automatically:

| Goal | Example Antigravity Prompt |
| :--- | :--- |
| **See all connected monitors** | *"Take a look at all my monitors and tell me what I have open."* |
| **Automate a desktop task** | *"Open Notepad on Monitor 1, type a checklist for today's release, and save it to my Desktop."* |
| **Work inside an open app or tab** | *"Look at the spreadsheet open on Monitor 2 and fill in the missing totals from the browser tab on Monitor 1."* |
| **Highlight without clicking** | *"Look at the Windows Settings window on my screen and highlight the exact option I need to change."* |
| **Guided interactive workflow** | *"Using DeepLink on Monitor 2, walk through the setup wizard and pause whenever it asks for credentials or confirmation."* |

You can also select **`deeplink-operator`** directly as your primary session agent in Antigravity when you want a dedicated fast desktop-control session from start to finish.

### Visual Frame States

DeepLink shows its live state around the target monitor at all times:

| Frame Color | State | Meaning |
| :--- | :--- | :--- |
| **Blue / Purple Gradient** | Active | DeepLink is viewing or interacting inside this monitor with the native glowing DeepLink cursor active. Press `ESC` anytime to stop. |
| **Warm Amber** | Paused (*Your Turn*) | Antigravity paused control via `desktop_pause_for_user` and restored the standard Windows cursor so you can type credentials, click freely, or approve the next step. |
| **Teal** | Read-Only Observer | Viewing and `desktop_highlight` callouts are allowed; all clicks, typing, shortcuts, and app launches are blocked by the host. |
| **Red Flash** | Stopped by `ESC` | Physical `ESC` kill-switch was triggered. All actions halted immediately, held inputs were released, and the standard Windows cursor was restored. |

### Control Panel and System Tray

Open the **DeepLink Control Panel** anytime from the Start Menu (**DeepLink Control Panel**) or by clicking the DeepLink icon in your Windows System Tray:

- **Target Monitor & Preview Frame:** Choose your default framed display and preview the overlay before starting a session.
- **Speed Profile (Balanced / Turbo / Hyper):** Pick between smooth visual glides (`Balanced`), brisk default execution (`Turbo`), or maximum native speed (`Hyper` — adaptive micro-glides and 12ms batch pacing) — with crisp 1280px capture across all three modes.
- **Custom Glowing DeepLink Cursor:** Toggle the native glowing DeepLink cursor, halo, comet trail, and attached action pill on or off.
- **Windows Native OCR (Native-Res Parallel):** Runs offline Windows 10/11 OCR in parallel with UIA3 on every capture so browsers, hybrid/WebView/Electron apps, remote desktops, and security dialogs are immediately readable and clickable by text.
- **Yield Control on Physical Mouse Move:** Automatically pauses DeepLink into warm amber *"Your Turn"* mode the instant you move or click your physical mouse.
- **Restrict Clicks Inside Framed Monitor:** Clamps mouse targets strictly inside the active framed display.
- **Smooth Cursor Glide:** Animates pointer movement smoothly between targets so you can follow every click visually.
- **Read-Only Observer Mode:** Host-enforced safety toggle that blocks all input actions while allowing screen reading and highlights.
- **Require Clicking Resume After ESC:** Keeps automation locked after an `ESC` stop until you explicitly click **Resume / Clear ESC**.
- **Live Action Feed:** Real-time timestamped log of every tool call and desktop action.

---

## Available MCP Tools

DeepLink exposes 18 tools under the `windows-computer-use_desktop` MCP server (the 7 most common tools are eager-loaded by default):

| Tool | Eager | Description |
| :--- | :---: | :--- |
| `desktop_see_screen` | Yes | Captures one monitor (DXGI + UIA3 + native-res OCR), auto-jumps via `window_title`/`process_name`, captures all monitors via `all_monitors: true`, zooms nested regions, or runs fast text-only scans via `include_image: false`. |
| `desktop_read_ui` | Yes | Ultra-fast (~15–60ms) zero-image UIA3 interactive element + window state scan (never affects screenshot coordinate scaling). |
| `desktop_click` | Yes | Clicks by `element_id`, semantic `element_name`/`automation_id`, native-res OCR `text` (+ optional `near_text` anchor), or `(x, y)` / normalized `0..1000` coords with `direct_uia`, `see_after`, last-click crosshair, and DXGI visual settle. |
| `desktop_type` | Yes | Types Unicode text via chunked SendInput bursts + race-free async clipboard restore (auto-safe for terminals & remote sessions), targeting by `element_id`, `element_name`, `target_text`, `near_text`, or `(x, y)`. |
| `desktop_run_actions` | Yes | Executes a multi-step semantic workflow in a single MCP tool call with local UIA3/OCR/`near_text` resolution, mid-batch `wait_for`, DXGI settle, and automatic failure recovery capture. |
| `desktop_pause_for_user` | Yes | Hands input cleanly back to the user (warm amber *"Your Turn"* frame, restores standard cursor, disarms `ESC`). |
| `desktop_end_session` | Yes | Ends the session, disarms `ESC`/mouse takeover, fades out the overlay, and restores the standard Windows cursor. |
| `desktop_read_text` | No | Fast (~40–80ms) zero-image offline native-res Windows OCR scan returning every visible line and coordinate. |
| `desktop_list_monitors` | No | Lists connected Windows monitors with 1-based index, resolution, speed profile, UIA/OCR status, and targeted monitor. |
| `desktop_start_session` | No | Activates the glowing monitor frame, native DeepLink cursor, and global `ESC`/mouse takeover hooks. |
| `desktop_wait_for` | No | Event-driven polling until a matching window, UIA3 `element_name`, OCR `text`, or DXGI `visual_change` settles. |
| `desktop_move_or_drag` | No | Smoothly hovers or drags between any `element_id`, `element_name`, `text` (+ `near_text`), or coordinate targets. |
| `desktop_scroll` | No | Scrolls vertically or horizontally in wheel notches (auto-normalizes pixel inputs) at a target element, text, or point. |
| `desktop_press_keys` | No | Sends a single key or shortcut chord (for example `Ctrl+S`, `Alt+Tab`, `Enter`). |
| `desktop_windows` | No | Lists open windows (with monitor & Admin/UIPI status), or focuses, maximizes, minimizes, or moves windows onto the framed monitor. |
| `desktop_launch_app` | No | Launches an app, file, folder, or URL and automatically moves/focuses its window onto the framed monitor. |
| `desktop_clipboard` | No | Reads or writes plain text on the Windows clipboard on the existing STA dispatcher. |
| `desktop_highlight` | No | Draws a glowing labeled callout box on any UIA element, OCR text (+ `near_text`), or coordinate without clicking. |

### Verified Actions and Safety Refusal Codes

All 18 tool names and required parameters remain backward-compatible while enforcing stricter pre-dispatch target verification and honest postcondition reporting:

- **Additive Optional Arguments & Batch Actions:** `desktop_run_actions` supports `ensure_checked` (skips already-satisfied toggles with zero clicks, toggles once, verifies state transition, and refuses indeterminate controls) and optional `expect` postcondition objects on mutating steps, returning `[verified]`, `[skipped_already_satisfied]`, or `[executed_unverified]`. Optional `changes_only: true` returns compact diffs against a scoped monitor/session baseline while preserving warnings and verification evidence.
- **Explicit Refusal of Ambiguous or Unsafe Targets (Zero Input Dispatched):**
  - `TARGET_AMBIGUOUS`: Multiple matching controls exist and neither a unique `near_text` anchor nor an explicit `match_index` was supplied.
  - `TARGET_STALE`: An `element_id` belongs to an older capture generation, monitor, window, or pre-scroll/pre-mutation state, or pre-mouse-down live verification detected that the control moved or changed identity.
  - `TARGET_OUT_OF_SCOPE`: Coordinates lie outside the captured image or framed monitor bounds (refused instead of clamping to monitor edges).
  - `BATCH_INVALID`: Upfront whole-batch validation rejected a malformed step or invalid key chord before Step 1 ran.
  - `WAIT_TIMEOUT`: `desktop_wait_for` (or batch `wait_for`) reached `timeout_ms` without jointly satisfying all specified `window_title`, `element_name`, `text`, and `visual_change` clauses (`isError: true` even when `see_after: true` attaches a recovery image).
  - `OUTCOME_UNKNOWN`: An IPC reply was lost after a mutating request was written and completion could not be verified from the host request ledger without risking duplicate execution (inspect live UI state read-only before retrying).
  - `ABORTED_BY_ESC` / `LOCKED_AFTER_ESC` / `PAUSED_USER_TAKEOVER` / `PAUSED_FOR_USER_HANDOFF` / `READ_ONLY_OBSERVER_MODE`: Immediate host-enforced stop or read-only lock states.

---

## Architecture

DeepLink pairs Antigravity's plugin Orchestrator/Executor architecture with a single `.NET 9` WPF executable (`GeminiDesktop.exe`) operating in two coordinated modes:

```text
Google Antigravity (Main Chat / Orchestrator)
   |
   |  Delegates multi-step desktop runs to bundled `deeplink-operator` (flash)
   v
GeminiDesktop.exe --mcp   (lightweight MCP JSON-RPC stdio bridge)
   |
   |  Per-user Named Pipe IPC (<1ms warm, auto-launches host if needed)
   v
GeminiDesktop.exe --tray  (persistent WPF Overlay, Native Cursor, Control Panel, UIA, Input Engine, ESC Hook)
```

- **Plugin Manifest (`plugin.json`):** Registers DeepLink's display name, icon, metadata, and starter prompts.
- **Fast Executor Agent (`agents/deeplink-operator.md`):** Bundled `flash` agent for rapid visual desktop loops.
- **Routing Rule (`rules/AGENTS.md`):** Routes live Windows desktop requests to DeepLink instead of Antigravity's isolated webview browser and delegates multi-step runs to `deeplink-operator`.
- **Skill (`skills/windows-computer-use/SKILL.md`):** Documents multi-monitor capture, action batching, smart visual settle, coordinate grids, and safety guardrails.

---

## Security, Privacy, and Windows SmartScreen

- **100% Local Execution:** DeepLink opens no inbound network ports and collects zero telemetry. Screenshots are captured only when you ask Antigravity to view your screen and are sent solely to your active Antigravity session.
- **Standard User Privileges (`asInvoker`):** DeepLink does not request administrator elevation. Windows UIPI naturally prevents it from injecting input into elevated UAC prompts or Administrator windows.
- **Safety Guardrails:** Bundled rules enforce read-only behavior when you only ask Antigravity to look, pause cleanly for logins/PINs/MFA, and never modify network/firewall/remote-access services or trigger reboots without explicit approval.
- **Unsigned Binary / SmartScreen Notice:** Prebuilt releases are compiled automatically by GitHub Actions from this public repository with SHA-256 checksums, but binaries are currently **unsigned**. Because DeepLink uses `SendInput`, `SetSystemCursor`, and a global `ESC` hook (`WH_KEYBOARD_LL`), Windows SmartScreen or antivirus tools may require an exception on first launch:
  - **Windows SmartScreen:** Click **More info > Run anyway**.
  - **Windows Security / Antivirus:** Add an exclusion for `%USERPROFILE%\.gemini\config\plugins\windows-computer-use\bin\GeminiDesktop.exe`, or compile locally from source with `.\install.ps1 -FromSource`.

---

## Troubleshooting

| Issue | Resolution |
| :--- | :--- |
| **Windows SmartScreen or antivirus blocks `GeminiDesktop.exe`** | Click **More info > Run anyway** on SmartScreen, allow `%USERPROFILE%\.gemini\config\plugins\windows-computer-use\bin\GeminiDesktop.exe` in Windows Security, or build locally via `.\install.ps1 -FromSource`. |
| **DeepLink does not appear in Antigravity after installing** | Restart Google Antigravity completely so it rescans `%USERPROFILE%\.gemini\config\plugins\`. Check **Plugins > Installed** to verify it is enabled. |
| **Clicks do not work inside an Administrator window or UAC prompt** | Expected Windows security behavior (UIPI) because DeepLink runs as a standard user (`asInvoker`). Pause or interact with elevated dialogs yourself. |
| **Antigravity says DeepLink is locked after `ESC`** | Open the DeepLink Control Panel (or right-click the System Tray icon) and click **Resume / Clear ESC**. |
| **Installation blocked because `GeminiDesktop.exe` is in use** | Close DeepLink from the System Tray (**Quit DeepLink**) and re-run `.\install.ps1`. |

---

## Development and Releases

To build locally during development:

```powershell
dotnet publish .\src\GeminiDesktop\GeminiDesktop.csproj -c Release -o .\dist --no-self-contained
```

To publish a new GitHub Release automatically via GitHub Actions (`.github/workflows/release.yml`), tag a commit with a `v`-prefixed version and push the tag:

```powershell
git tag v1.7.0
git push origin v1.7.0
```

GitHub Actions builds a self-contained `win-x64` release bundle, computes its SHA-256 checksum, and creates the GitHub Release with `DeepLink-win-x64.zip` and `DeepLink-win-x64.zip.sha256` attached.

---

## License

Released under the [MIT License](./LICENSE).
