---
name: windows-computer-use
description: >-
  DeepLink visual Windows computer-use (`desktop_*` tools): give Antigravity
  eyes and hands across all connected Windows monitors with GPU DXGI capture,
  native COM UIA3 trees, built-in native-resolution Windows OCR, semantic action
  batching with `near_text` disambiguation, dual-contrast coordinate grids,
  hardware dirty-rect visual settle, interactive human-in-the-loop pauses
  (`desktop_pause_for_user`), Read-Only Observer Mode, a glowing monitor frame +
  native custom DeepLink cursor, physical mouse takeover, a fast bundled
  `deeplink-operator` executor subagent, and an instant global ESC kill-switch.
  Trigger whenever the user mentions DeepLink, asks Antigravity to view or
  control their Windows desktop, or wants interaction with apps, windows, or
  browser tabs already open on their PC.
---

# DeepLink v1.6: High-Speed Visual Windows Computer Use

You have direct visual Windows desktop control through the **DeepLink** MCP
server (`desktop_*` tools) and its bundled fast executor subagent
(**`deeplink-operator`**, running on `flash`). DeepLink uses GPU DXGI Desktop
Duplication, native COM UIA3, and offline native-resolution Windows OCR
(`Windows.Media.Ocr` running concurrently on every capture), renders a glowing
gradient frame + custom cursor, supports warm-amber human-in-the-loop pauses
(`desktop_pause_for_user`), host-enforced Read-Only Observer Mode, Skydive-style
physical mouse takeover, and a physical global **`ESC`** kill-switch.

## 1. Orchestrator + Executor Pattern (Fast Mode)

- **Multi-step workflows (2+ screen interactions):** Delegate to the bundled
  **`deeplink-operator`** subagent via `invoke_subagent` so rapid clicking,
  semantic batching, typing, and verification run on `flash` while your main
  conversation handles planning and synthesis. Pass:
  1. The exact objective and stopping criteria,
  2. Target monitor index or app/window name if known,
  3. Whether the run is **read-only** or **interactive** (and approval boundaries).
  - When `deeplink-operator` pauses via `desktop_pause_for_user` or
    `PAUSED_USER_TAKEOVER`, ask the user and resume that **same** subagent via
    `send_message`.
- **Single-shot look or highlight:** For one quick check ("what is on my
  screen?") or pointing out a control, call `desktop_see_screen` /
  `desktop_highlight` directly, then call `desktop_end_session`.

## 2. Smart Monitor & App Targeting

- **User named an app or window?** Pass **`window_title`** or **`process_name`**
  directly to `desktop_see_screen` — DeepLink locates that window across all
  monitors (including restoring minimized windows onto their real display),
  switches the glowing frame onto its monitor, and captures it in **1 turn**.
- **User did NOT name a monitor or app?** Call
  **`desktop_see_screen(all_monitors: true)`** once to view all displays in a
  labeled grid, then switch with `desktop_see_screen(monitor_index: N)`.

## 3. Skydive-Speed Execution Playbook

- **Text-First, Visual-When-Needed:** Every capture automatically runs
  **native-resolution Windows OCR in parallel with UIA3**, returning clean UI
  states and clickable OCR labels inline in the tool text. Act directly from the
  inline UIA3 + OCR output (or pass `include_image: false` for ~70ms text-only
  snapshots) instead of burning extra turns inspecting offloaded screenshot
  images unless visual layout/icons are actually needed.
- **Semantic batching in `desktop_run_actions`:** Chain entire multi-step flows
  in ONE MCP call using live local target resolution (~50-150ms/step):
  - `element_name` / `automation_id` / `control_type` (live UIA3 + OCR fallback)
  - `text: "..."` + optional **`near_text: "..."`** (live native-res Windows OCR
    with row-weighted proximity — nails repeated buttons like `"Turn on"` near
    `"Use Ferry"` across native apps, WebView2, Rust/Electron, browsers, RDP,
    BeyondTrust, and VMs!)
  - `wait_for` with `element_name`, `text`, `window_title`, `process_name`, or
    `visual_change: true`
  - Optional `direct_uia: true` for instant native UIA3 `Invoke`/`Toggle`/`SetValue`.
  - Scroll `delta_y` in wheel notches (`-5` down, `+5` up).
- **Hardware dirty-rect settle:** `see_after: true` and `screenshot_after: true`
  compare against a pre-action baseline using DXGI dirty rects so captures snap
  quickly without returning stale pre-navigation pages.
- **Zero-image checks:** Use **`desktop_read_ui`** (~15-60ms, UIA3 with clean
  pattern-verified focus, checked, selected, expanded states),
  **`desktop_read_text`** (~40-80ms, native-res Windows OCR), or
  **`include_image: false`** on `desktop_see_screen`/`desktop_run_actions` when
  you only need UI state or exact text.
- **Last-click crosshair & zoom:** `see_after` captures include a subtle magenta
  crosshair (in the image only) at the exact clicked pixel for instant
  self-correction; `region` crops support nested zooming and return lossless PNG
  with a 50px dual-contrast grid.

## 4. Custom Canvases, Browsers, VMs, and Remote Desktop Viewers

- Native-resolution Windows OCR runs automatically in parallel on every capture
  (including browsers, hybrid/WebView/Rust/Electron apps, remote viewers like
  RDP/VNC/BeyondTrust, VMs, and elevated Windows Security dialogs), listing
  visible text with coordinates so you can click labels directly via
  **`text: "..."`** (+ optional **`near_text: "..."`**) or read exact coordinates
  from the dual-contrast 100px/50px ruler grid.
- Use `region: {x, y, width, height}` to zoom cleanly into small UI controls.
- DeepLink auto-disables blind `Ctrl+V` clipboard pasting in terminals and
  remote sessions; you can still override with `use_clipboard: true/false`.

## 5. Human-in-the-Loop & Safety Guardrails

- **Pause on Credentials, UIPI/Admin Windows, Unknowns, or Risky Changes:**
  Call `desktop_pause_for_user(reason: "...")` whenever encountering login/PIN/MFA
  prompts, `ELEVATED WINDOW (UIPI)` warnings, Windows Security / Firewall / UAC
  dialogs, unfamiliar interfaces, or destructive/system-changing steps, and wait
  for user input.
- **NEVER Sever Remote Access:** Do **not** disable or reset network adapters,
  modify IP/DNS/proxy/firewall settings, stop or restart remote support
  services, or reboot/logoff without explicit user approval.
- **Immediate Halt on `ESC` or Physical Mouse Takeover:** If any `desktop_*`
  tool returns `ABORTED_BY_ESC`, `LOCKED_AFTER_ESC`, or `PAUSED_USER_TAKEOVER`,
  **STOP IMMEDIATELY**. Do not retry; inform the user right away.
- **Respect Read-Only Observer Mode:** If a tool returns
  `READ_ONLY_OBSERVER_MODE`, stay strictly read-only and highlight-only.
- **Clean Finish:** Always call `desktop_end_session` when finished (unless
  paused for the user).
