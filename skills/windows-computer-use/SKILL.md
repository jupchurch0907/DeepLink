---
name: windows-computer-use
description: >-
  DeepLink visual Windows computer-use (`desktop_*` tools): give Antigravity
  eyes and hands across all connected Windows monitors with native UI Automation
  trees, precision coordinate grids, multi-step action batching, smart visual
  settle, interactive human-in-the-loop pauses (`desktop_pause_for_user`),
  Read-Only Observer Mode, a glowing monitor frame + native custom DeepLink
  cursor, a fast bundled `deeplink-operator` executor subagent, and an instant
  global ESC kill-switch. Trigger whenever the user mentions DeepLink, asks
  Antigravity to view or control their Windows desktop, or wants interaction
  with apps, windows, or browser tabs already open on their PC.
---

# DeepLink: Visual Windows Computer Use

You have direct visual Windows desktop control through the **DeepLink** MCP
server (`desktop_*` tools) and its bundled fast executor subagent
(**`deeplink-operator`**, running on `flash`). DeepLink renders a glowing
gradient frame, live HUD pill, native glowing DeepLink system cursor (with
comet trail and click ripples), supports an amber human-in-the-loop pause state
(`desktop_pause_for_user`) and host-enforced Read-Only Observer Mode, and arms
a physical global **`ESC`** kill-switch.

## 1. Orchestrator + Executor Pattern (Fast Mode)

- **Multi-step workflows (2+ screen interactions):** Delegate to the bundled
  **`deeplink-operator`** subagent via `invoke_subagent` so rapid clicking,
  scrolling, typing, and visual verification run on `flash` while your main
  conversation handles planning and synthesis. Pass:
  1. The exact objective and stopping criteria (so the executor stops as soon
     as the task is complete),
  2. Target monitor index if known (otherwise it calls `all_monitors: true`),
  3. Whether the run is **read-only** or **interactive** (and any approval
     boundaries).
  - When `deeplink-operator` pauses via `desktop_pause_for_user` for a login,
    clarification, or approval, ask the user and resume the **same** subagent
    via `send_message`.
- **Single-shot look or highlight:** For one quick check ("what is on my
  screen?") or pointing out a control, call `desktop_see_screen` /
  `desktop_highlight` directly, then call `desktop_end_session`.

## 2. Multi-Monitor Workflow

- **User did NOT specify a monitor?** Call **`desktop_see_screen(all_monitors: true)`**
  first to view **all connected displays simultaneously** in one labeled grid
  with open windows grouped per monitor. Then switch directly to the relevant
  display with `desktop_see_screen(monitor_index: N)` (which moves the glowing
  DeepLink frame onto Monitor `N` automatically).
- **User DID specify a monitor?** Call `desktop_list_monitors` if you do not
  know its index, then target it via `desktop_see_screen(monitor_index: N)` or
  `desktop_start_session(monitor_index: N, task_label: "...")`.

## 3. High-Speed Execution Playbook

- **Batch predictable steps:** Use **`desktop_run_actions`** to execute
  multi-step sequences (`launch_app`, `wait_for`, `windows`, `click`, `type`,
  `press_keys`, `scroll`, `move`, `drag`, `wait`) in one MCP call.
- **Smart visual settle:** `see_after: true` on mutating tools and
  `screenshot_after: true` on `desktop_run_actions` automatically wait for UI
  repaints and loading spinners to stabilize (`wait_stable: true` by default).
  For slower web apps or remote sessions, increase `wait_stable_ms` (for
  example `3000`) instead of taking duplicate screenshots of loading spinners.
- **Zero-image UI checks:** Use **`desktop_read_ui`** (~50 to 90ms, zero image)
  for fast local Windows UIA inspection and **`desktop_wait_for`** instead of
  fixed delays.
- **Visual clarity & cleanup:** Pass short `label` strings on clicks, keep
  `move_to_framed_monitor: true` when launching apps, use `desktop_highlight`
  when only pointing something out, and **always call `desktop_end_session`**
  when finished so the frame fades out and Windows' default cursor restores.

## 4. Custom Canvases, VMs, and Remote Desktop Viewers

When interacting with canvas-based apps, virtual machines, or remote desktop
viewers (RDP, VNC, BeyondTrust) where local UI Automation does not see inside
the rendered frame:

- Pass **`grid: true, annotate: false`** (and **`full_resolution: true`** when
  reading dense text or small buttons) on `desktop_see_screen` to overlay a
  100px coordinate ruler grid on the captured image (invisible on the user's
  real monitor) for accurate `(x, y)` clicking.
- Use `region: {x, y, width, height}` to crop-zoom into dense areas.
- If a remote or custom text box ignores `Ctrl+V` pasting, retry `desktop_type`
  with `use_clipboard: false`.

## 5. Human-in-the-Loop & Safety Guardrails

- **Pause on Credentials, Unknowns, or Risky Changes (`desktop_pause_for_user`):**
  Call `desktop_pause_for_user(reason: "...")` (switches the frame to warm
  amber *"Your Turn"*, restores the standard Windows cursor, and disarms `ESC`)
  whenever encountering login/PIN/MFA prompts, unfamiliar interfaces, or
  destructive/system-changing steps, and wait for user input or confirmation.
- **NEVER Sever Remote Access:** Do **not** disable or reset network adapters,
  modify IP/DNS/proxy/firewall settings, stop or restart remote support
  services, or reboot/logoff without explicit user approval.
- **Immediate `ESC` Halt:** If any `desktop_*` tool returns `ABORTED_BY_ESC` or
  `LOCKED_AFTER_ESC`, **STOP IMMEDIATELY**. Do not retry; tell the user right
  away that you stopped because they pressed `ESC`.
- **Respect Read-Only Observer Mode:** If a tool returns
  `READ_ONLY_OBSERVER_MODE`, stay strictly in read-only inspection and
  `desktop_highlight` mode.
