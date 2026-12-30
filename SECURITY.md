# Security Policy

DeepLink gives Google Antigravity direct visual observation and GUI automation on a live Windows desktop. Because desktop automation carries meaningful security responsibility, this document explains DeepLink's security architecture, trust boundaries, built-in safeguards, known limitations, and how to report vulnerabilities.

---

## Supported Versions

| Version | Supported | Notes |
| :--- | :---: | :--- |
| `1.7.x` | Yes | Current release line (verified batches, zero-grace mouse & typing takeover, non-replay IPC v2, deferred GPU DXGI) |
| `< 1.7.0` | No | Please upgrade to the latest release |

---

## Reporting a Vulnerability

Please **do not** report security vulnerabilities through public GitHub issues.

Instead, report them privately using **GitHub Private Vulnerability Reporting**:

1. Open the repository's **Security** tab at `https://github.com/jupchurch0907/DeepLink/security/advisories/new`.
2. Provide:
   - A clear description of the vulnerability and its potential impact.
   - Reproduction steps or a minimal proof of concept.
   - The affected DeepLink version, Windows version, and whether DeepLink was run standard (`asInvoker`) or elevated.
3. We aim to acknowledge reports within **72 hours** and coordinate a fix and disclosure timeline before any details are published.

---

## Security Architecture & Trust Boundaries

DeepLink is built as a single `.NET 9` WPF executable (`GeminiDesktop.exe`) with **zero third-party NuGet dependencies** (only the .NET 9 runtime and built-in Windows OS APIs).

| Area | Design & Enforcement |
| :--- | :--- |
| **Privilege Level** | Manifest enforces `requestedExecutionLevel level="asInvoker" uiAccess="false"`. DeepLink never requests Administrator elevation. Windows UIPI (User Interface Privilege Isolation) blocks it from injecting input into elevated Admin windows, UAC prompts, Windows Security/Firewall dialogs, or SYSTEM services, and DeepLink flags elevated foreground windows with an `ELEVATED WINDOW (UIPI)` warning. |
| **Network & Telemetry** | **100% local execution.** DeepLink opens **no inbound network ports**, makes **no outbound network calls** at runtime, embeds **no third-party API keys**, and collects **zero telemetry**. Screenshots and UI metadata flow only over local stdio/Named Pipe IPC to your active Google Antigravity session. |
| **Local IPC Isolation** | The MCP stdio bridge (`GeminiDesktop.exe --mcp`) talks to the tray host (`GeminiDesktop.exe --tray`) over a per-user Named Pipe (`GeminiDesktop.IPC.v1.<user>`) configured with `PipeOptions.CurrentUserOnly` on both server and client, preventing cross-user access on shared or RDS machines. |
| **Same-User Trust Boundary** | Any process running under the **same Windows user account** can connect to the per-user Named Pipe while the host is running (equivalent to the privileges any same-user process already holds to call Win32 `SendInput` or capture the desktop). **Do not run DeepLink elevated as Administrator**, as doing so would widen this local boundary and bypass UIPI protections. |
| **Global Hooks Privacy** | `WH_KEYBOARD_LL` (`EscKillSwitch`) checks physical `VK_ESCAPE` presses (consumed for emergency stop) and, when physical takeover is enabled during active control, treats any non-injected physical key-down strictly as a boolean user-takeover signal, without reading, translating, logging, storing key histories, or suppressing user typing. `WH_MOUSE_LL` (`UserTakeoverMonitor`) detects physical clicks from the first instant and pointer movement past a jitter threshold while active control is armed so you can take back control immediately. |
| **Password & Credential Handling** | Windows UI Automation skips reading values from password-masked controls (`IsPassword == true`), reporting `[password]` instead. Typed text is never persisted to disk; the Control Panel Live Action Feed records only character counts (`Typed N chars`), not typed strings. |
| **Cursor & Overlay Integrity** | The custom glowing cursor is generated in memory (no temporary cursor files) and restored via `SPI_SETCURSORS` on Pause, `ESC`, End Session, Observer Mode, `ProcessExit`, and unhandled exceptions. The monitor frame uses `WDA_EXCLUDEFROMCAPTURE` so overlays stay visible to the user without contaminating captures. |

---

## Built-In Human-in-the-Loop Safeguards

1. **Always-Visible Disclosure:** A glowing border, HUD pill, and custom pointer clearly show when DeepLink is observing or interacting with a display.
2. **Physical `ESC` Kill-Switch:** Pressing physical `ESC` (ignoring synthetic `SendInput` keys) immediately cancels the active operation, releases held modifier keys and mouse buttons, restores the standard cursor, and latches `ABORTED_BY_ESC` (optionally requiring a manual **Resume** click).
3. **Physical Mouse Takeover:** Moving or clicking your physical mouse during active automation immediately yields control into warm-amber **"Your Turn"** pause mode.
4. **Host-Enforced Read-Only Observer Mode:** Enforced inside `SessionController.RunGuardedAsync` in the native host, not solely via prompts. When enabled, all mouse clicks, typing, shortcuts, drags, scrolls, window manipulations, and app launches are rejected by the host while viewing and non-clicking `desktop_highlight` callouts remain available.
5. **Clean Pause & Hand-Off (`desktop_pause_for_user`):** Shifts the frame to warm amber, restores the Windows cursor, and disarms `ESC` so the user can enter credentials, approve MFA/UAC prompts, or complete sensitive steps directly.
6. **Monitor Confinement:** `Restrict clicks inside framed monitor` (enabled by default) clamps all pointer coordinates strictly within the targeted display bounds.

---

## Known Security Considerations & Limitations

Users and administrators should understand the following inherent and current-version limitations:

* **Indirect Prompt Injection (Inherent to Computer-Use Agents):** Because an AI agent reads screen text (via UIA3 and OCR) and screenshots, malicious instructions embedded in untrusted web pages, emails, chat messages, or remote desktops could attempt to steer the agent into unintended clicks, clipboard reads, or app launches (`desktop_launch_app` uses `ShellExecute`). Always supervise active sessions, use **Read-Only Observer Mode** on untrusted screens, and keep physical mouse takeover and `ESC` enabled.
* **Unsigned Binaries & Windows SmartScreen:** Prebuilt `DeepLink-win-x64.zip` releases are compiled transparently by GitHub Actions from this public repository with published SHA-256 checksums, but `GeminiDesktop.exe` is currently **unsigned**. Windows SmartScreen or endpoint security tools may flag it because it uses legitimate automation APIs (`SendInput`, `SetSystemCursor`, `WH_KEYBOARD_LL`, `WH_MOUSE_LL`). Security-sensitive users can inspect the source and compile locally with `.\install.ps1 -FromSource`.
* **Local Capture Files on Disk:** Visual captures write the most recent frame (`latest.jpg`, `latest.png`, `all_monitors.jpg`) under `%LOCALAPPDATA%\GeminiDesktop\captures\` (user-profile-private directory) for debugging/reference. Because the latest capture can remain on disk after a session ends, avoid leaving sensitive data on screen if shared local profile access is a concern, and pass `-RemoveSettings` to `uninstall.ps1` to remove `%LOCALAPPDATA%\GeminiDesktop\`.
* **Clipboard Access Scope:** `desktop_clipboard` can read and write plain text on the Windows clipboard, and long `desktop_type` strings temporarily use the clipboard in non-terminal/non-remote apps (restoring the previous clipboard asynchronously if unchanged). Avoid leaving sensitive secrets copied on your clipboard during automated sessions.

---

## Recommended User Practices

1. **Verify downloads or build from source:** Prefer inspecting `install.ps1` before running it, verifying the published `DeepLink-win-x64.zip.sha256` checksum, or building locally via `.\install.ps1 -FromSource`.
2. **Never run DeepLink as Administrator:** Keep standard `asInvoker` privileges so Windows UIPI protects UAC dialogs, security prompts, and elevated consoles.
3. **Use Read-Only Observer Mode for untrusted or sensitive workflows:** Toggle **Read-Only Observer Mode** in the Control Panel or System Tray whenever you only want Antigravity to inspect screens or point out UI controls.
4. **Never delegate passwords, PINs, MFA, or destructive system changes:** Handle authentication and security prompts yourself while DeepLink is paused.
5. **Keep safety toggles enabled:** Leave **Yield control when I move/click my physical mouse** and **Restrict clicks inside framed monitor** turned on (the defaults).
