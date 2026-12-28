# DeepLink

**Visual Windows Computer-Use Plugin for Google Antigravity**

[![Platform: Windows 10/11 x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](#dependencies)
[![Runtime: .NET 9](https://img.shields.io/badge/Runtime-.NET%209%20WPF-512BD4?logo=dotnet&logoColor=white)](#dependencies)
[![Client: Google Antigravity](https://img.shields.io/badge/Client-Google%20Antigravity-4285F4)](#compatibility-scope)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](./LICENSE)

DeepLink is a native Windows `.NET 9` WPF desktop host and local MCP server packaged as a **Google Antigravity plugin**. It lets Antigravity see across all of your connected monitors, troubleshoot local apps or remote desktop sessions visually, highlight controls on screen, and perform guided GUI actions with transparent visual overlays and a physical `ESC` kill-switch.

> [!IMPORTANT]
> **Compatibility Scope (Antigravity Only):** DeepLink currently **only works through Google Antigravity prompting** (Antigravity App, Antigravity CLI, or Antigravity IDE on Windows). It relies on Antigravity's plugin loader, bundled skill (`skills/windows-computer-use/SKILL.md`), always-on routing rules (`rules/AGENTS.md`), and local MCP integration. Standalone packaging for other AI clients is not currently supported.

---

## Use Cases

Standard coding agents are blind to what is already open on your desktop, and traditional UI automation tools break inside remote support viewers or custom fullscreen apps. DeepLink is designed for four core workflows:

1. **Live Visual Troubleshooting and IT Support:** Ask Antigravity to look across all of your monitors, read error dialogs, Event Viewer panes, or settings windows, and diagnose problems read-only before changing anything.
2. **Remote Desktop Sessions (BeyondTrust, RDP, VNC, VMs):** Local Windows UI Automation cannot inspect pixels inside a remote video stream. DeepLink overlays a translucent 100px precision coordinate ruler grid on captured screenshots (invisible on your real display) and supports region crop-zooming so Antigravity can read dense remote logs and click accurately inside remote sessions.
3. **Transparent Multi-Monitor Desktop Automation:** Instead of invisible background scripts hijacking your pointer, DeepLink frames the active monitor with a glowing click-through border, displays a live HUD status pill, and renders a custom pointer with an attached action label so you can follow every step in real time.
4. **Human-in-the-Loop Control:** Built for real work environments where logins, MFA prompts, and production changes require human oversight. Antigravity can hand control cleanly back to you with an amber **"Your Turn"** pause state, you can lock DeepLink into **Read-Only Observer Mode** at any time, and pressing physical **`ESC`** immediately halts all actions.

Because DeepLink runs as a local Antigravity plugin, it uses your existing Google Antigravity plan with no separate AI Studio API key or extra vision API billing.

---

## Key Features

- **Simultaneous Multi-Monitor Viewing (`all_monitors: true`):** Captures every connected display into a single labeled overview grid when you do not specify a monitor, then switches the glowing frame directly onto the relevant screen.
- **Glowing Monitor Frame and Custom Cursor:** Hardware-accelerated, click-through animated border, top-center HUD status pill, custom glowing vector pointer with 60 FPS trail, and live action tag. Excluded from Antigravity's screenshots via `WDA_EXCLUDEFROMCAPTURE`.
- **Precision Coordinate Grid and Region Zoom:** Optional 100px coordinate ruler overlay (`grid: true`) and native-resolution crop zooming (`region` + `full_resolution: true`) for remote desktop viewers, terminals, and dense logs.
- **Fast Cached Windows UI Automation + Batched Actions:** Uses batched `CacheRequest` UIA snapshots (~50 to 90ms), Set-of-Mark numbered bounding boxes, persistent Named Pipe IPC (<1ms warm), and multi-step `desktop_run_actions` batching to minimize model round-trips.
- **Interactive Pause and Hand-Off (`desktop_pause_for_user`):** Shifts the frame to warm amber (*"Your Turn"*), hides the DeepLink cursor, and disarms `ESC` whenever you need to enter credentials/PINs or confirm a risky change.
- **Host-Enforced Read-Only Observer Mode:** Toggleable directly in the Control Panel or System Tray. Displays a teal Observer frame and blocks all clicks, keystrokes, and app launches at the host level while still permitting screen viewing and `desktop_highlight` callouts.
- **Instant Physical `ESC` Kill-Switch:** Low-level global keyboard hook (`WH_KEYBOARD_LL`) immediately halts active automation, releases held modifier keys or mouse buttons, flashes the frame red, and latches `ABORTED_BY_ESC`.
- **Persistent Preferences:** Automatically saves monitor selection, Observer Mode, Turbo Speed Mode, and cursor settings to `%LOCALAPPDATA%\GeminiDesktop\settings.json`.

---

## Dependencies

DeepLink requires **Windows 10 or Windows 11 (64-bit / `win-x64`)** and **Google Antigravity**. Additional prerequisites depend on how you choose to install it:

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

The installer automatically generates a local `mcp_config.json` pointing to the installed `GeminiDesktop.exe` on your machine and adds a **DeepLink Control Panel** shortcut to your Start Menu.

### Method 1: One-Line PowerShell Install (Prebuilt Release)

Open PowerShell and run:

```powershell
irm https://raw.githubusercontent.com/jupchurch0907/DeepLink/main/install.ps1 | iex
```

This downloads the latest `DeepLink-win-x64.zip` from [GitHub Releases](https://github.com/jupchurch0907/DeepLink/releases), verifies its SHA-256 checksum, installs the plugin into Antigravity, and configures `mcp_config.json`.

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

1. Open or restart **Google Antigravity** so it loads the new plugin directory.
2. Open **Plugins > Installed** (or **Customizations > Plugins**).
3. Confirm **DeepLink** appears in the list and is enabled.

### Uninstalling

Run the bundled uninstaller from the repo or from your installed plugin folder:

```powershell
& "$env:USERPROFILE\.gemini\config\plugins\windows-computer-use\uninstall.ps1"
```

Add `-RemoveSettings` if you also want to delete saved preferences under `%LOCALAPPDATA%\GeminiDesktop\`. Restart Antigravity afterward to refresh the plugin list.

---

## How to Use DeepLink

Once installed and enabled, you do not need to manually launch `GeminiDesktop.exe` before chatting. Whenever you prompt Antigravity to inspect or interact with your desktop, Antigravity starts the DeepLink MCP server and auto-launches the System Tray overlay host in the background.

### Prompting Examples in Antigravity

Because DeepLink ships with built-in routing rules (`rules/AGENTS.md`) and a dedicated skill (`skills/windows-computer-use/SKILL.md`), natural requests trigger it automatically:

| Goal | Example Antigravity Prompt |
| :--- | :--- |
| **Inspect all monitors** | *"Take a look at all my screens and tell me what I have open."* |
| **Read-only troubleshooting** | *"Look at the error dialog on my screen, diagnose what is wrong read-only, and ask me before changing anything."* |
| **Remote desktop assistance** | *"Inspect the remote desktop session on Monitor 2, read the error log, and guide me through the fix."* |
| **Visual pointer without clicking** | *"Look at the Windows Settings window and highlight the exact option I need to change."* |
| **Multi-step GUI task** | *"Using DeepLink on Monitor 1, open Notepad, paste a summary of our findings, and stop there."* |

### Visual Frame States

DeepLink communicates its live state directly through the colored glowing frame around your target monitor:

| Frame Color | State | Meaning |
| :--- | :--- | :--- |
| **Blue / Purple Gradient** | Active | DeepLink is inspecting or interacting inside this monitor. Press `ESC` anytime to stop. |
| **Warm Amber** | Paused (*Your Turn*) | Antigravity paused control via `desktop_pause_for_user` so you can type credentials, click freely, or approve the next step. |
| **Teal** | Read-Only Observer | Viewing and `desktop_highlight` callouts are allowed; all clicks, typing, shortcuts, and app launches are blocked by the host. |
| **Red Flash** | Stopped by `ESC` | Physical `ESC` kill-switch was triggered. Automation halted immediately and all held inputs were released. |

### Control Panel and System Tray

Open the **DeepLink Control Panel** anytime from the Start Menu (**DeepLink Control Panel**) or by clicking the DeepLink icon in your Windows System Tray:

- **Target Monitor & Preview Frame:** Pick your default framed monitor and preview the overlay before starting a session.
- **Custom Glowing DeepLink Cursor:** Toggle the custom vector pointer and comet trail on or off.
- **Turbo Speed Mode:** Reduces settle delays and speeds up clicks, clipboard pastes, and captures for repetitive tasks.
- **Restrict Clicks Inside Framed Monitor:** Prevents clicks from landing outside the currently framed display.
- **Smooth Cursor Glide:** Animates cursor movement smoothly between targets so you can see where clicks are heading.
- **Read-Only Observer Mode:** Hard host-side safety switch that blocks all input actions while keeping visual inspection and highlights working.
- **Require Clicking Resume After ESC:** Keeps automation locked after an `ESC` stop until you explicitly click **Resume / Clear ESC**.
- **Live Action Feed:** Real-time timestamped log of every tool call and action taken during the session.

---

## Available MCP Tools

DeepLink exposes 17 tools under the `windows-computer-use_desktop` MCP server:

| Tool | Description |
| :--- | :--- |
| `desktop_list_monitors` | Lists connected Windows monitors with 1-based index, resolution, position, and primary flag. |
| `desktop_start_session` | Activates the glowing monitor frame, custom cursor, and global `ESC` kill-switch. |
| `desktop_pause_for_user` | Hands input cleanly back to the user (amber frame, hides cursor, disarms `ESC`). |
| `desktop_end_session` | Ends the session, disarms `ESC`, and fades out the overlay. |
| `desktop_see_screen` | Captures one monitor (or all monitors via `all_monitors: true`) with optional UIA boxes, 100px coordinate grid, full resolution, or crop region. |
| `desktop_read_ui` | Fast (~50 to 90ms) zero-image Windows UI Automation tree and open window refresh. |
| `desktop_wait_for` | Event-driven polling until a window title, process, or UI element appears. |
| `desktop_click` | Clicks by UIA `element_id` or `(x, y)` coordinates with optional modifiers and `see_after` screenshot. |
| `desktop_move_or_drag` | Hovers or drags smoothly between targets. |
| `desktop_scroll` | Scrolls vertically or horizontally at a target element or coordinate. |
| `desktop_type` | Types Unicode text (with automatic clipboard paste fallback and clipboard restoration). |
| `desktop_press_keys` | Sends a single key or shortcut chord (for example `Ctrl+S`, `Alt+Tab`, `Enter`). |
| `desktop_run_actions` | Executes a multi-step batch of actions in a single MCP tool call. |
| `desktop_windows` | Lists, focuses, maximizes, minimizes, or moves windows onto the framed monitor. |
| `desktop_launch_app` | Launches an app, file, folder, or URL and moves it onto the framed monitor. |
| `desktop_clipboard` | Reads or writes plain text on the Windows clipboard. |
| `desktop_highlight` | Draws a glowing labeled callout box on screen without clicking. |

---

## Architecture

DeepLink runs as a single `.NET 9` WPF executable (`GeminiDesktop.exe`) operating in two coordinated modes:

```text
Google Antigravity
   |
   |  MCP JSON-RPC over stdio
   v
GeminiDesktop.exe --mcp   (lightweight stdio bridge)
   |
   |  Per-user Named Pipe IPC (<1ms warm, auto-launches host if needed)
   v
GeminiDesktop.exe --tray  (persistent WPF Overlay, Control Panel, UIA, Input Engine, ESC Hook)
```

- **Plugin Manifest (`plugin.json`):** Registers DeepLink's name, icon, metadata, and starter prompts in Antigravity.
- **Routing Rule (`rules/AGENTS.md`):** Tells Antigravity when to prefer DeepLink over its isolated built-in webview browser and enforces read-only-first and safety checks.
- **Skill (`skills/windows-computer-use/SKILL.md`):** Guides multi-monitor workflows, remote desktop coordinate grids, human-in-the-loop pauses, and high-speed action batching.

---

## Security, Privacy, and Windows SmartScreen

- **100% Local Execution:** DeepLink opens no inbound network ports and collects zero telemetry. Screenshots are only captured when you prompt Antigravity to inspect your screen and are sent solely to your active Antigravity session.
- **Standard User Privileges (`asInvoker`):** DeepLink does not request administrator elevation. Windows UIPI naturally prevents it from injecting input into elevated UAC prompts or Administrator windows unless you intentionally run it elevated.
- **Remote Connectivity Guardrails:** Bundled plugin rules explicitly instruct Antigravity never to disable network adapters, modify firewall rules, restart remote support services, or trigger a reboot/logoff without your explicit confirmation.
- **Windows SmartScreen Notice:** Prebuilt releases are compiled directly from this public repository by GitHub Actions (with published SHA-256 checksums). Because the executable is currently unsigned and uses `SendInput` plus a low-level `ESC` keyboard hook (`WH_KEYBOARD_LL`), Windows SmartScreen or antivirus software may show a warning on first launch. If you prefer to verify and compile the binary yourself, use `.\install.ps1 -FromSource`.

---

## Troubleshooting

| Issue | Resolution |
| :--- | :--- |
| **DeepLink does not appear in Antigravity after installing** | Restart Google Antigravity completely so it rescans `%USERPROFILE%\.gemini\config\plugins\`. Check **Plugins > Installed** to verify it is enabled. |
| **Clicks do not work inside an Administrator window or UAC prompt** | Expected Windows security behavior (UIPI) because DeepLink runs as a standard user (`asInvoker`). Pause or interact with elevated dialogs yourself. |
| **Antigravity says DeepLink is locked after `ESC`** | Open the DeepLink Control Panel (or right-click the System Tray icon) and click **Resume / Clear ESC**. |
| **Cannot click accurately inside BeyondTrust, RDP, or VNC** | Ask Antigravity to use DeepLink's coordinate grid (`grid: true, annotate: false`) or zoom into the specific region. |
| **Installation blocked because `GeminiDesktop.exe` is in use** | Close DeepLink from the System Tray (**Quit DeepLink**) and re-run `.\install.ps1`. |

---

## Development and Releases

To build locally during development:

```powershell
dotnet publish .\src\GeminiDesktop\GeminiDesktop.csproj -c Release -o .\dist --no-self-contained
```

To publish a new GitHub Release automatically via GitHub Actions (`.github/workflows/release.yml`), tag a commit with a `v`-prefixed version and push the tag:

```powershell
git tag v1.4.0
git push origin v1.4.0
```

GitHub Actions compiles a self-contained `win-x64` release bundle, computes its SHA-256 checksum, and creates the GitHub Release with `DeepLink-win-x64.zip` and `DeepLink-win-x64.zip.sha256` attached.

---

## License

Released under the [MIT License](./LICENSE).
