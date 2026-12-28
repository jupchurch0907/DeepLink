---
name: windows-computer-use
description: >-
  DeepLink visual Windows computer-use (`desktop_*` tools): view all connected
  monitors at once or inspect a specific screen with cached Windows UI
  Automation trees and precision coordinate grids, click, drag, scroll, type,
  press shortcuts, highlight UI elements, cleanly pause for user input or
  credentials (`desktop_pause_for_user`), manage windows across monitors, and
  show a glowing desktop frame + custom DeepLink cursor with an instant global
  ESC emergency kill-switch. Trigger whenever the user mentions DeepLink, asks
  Antigravity to look at or see their screen/monitor, needs help troubleshooting
  an app, remote desktop session, or webpage already open on their desktop, or
  wants GUI automation on Windows.
---

# DeepLink: Intelligent Windows Computer Use

You have direct visual Windows desktop control through the **DeepLink** MCP
server (`desktop_*` tools). It renders a glowing gradient frame, live HUD pill,
and custom DeepLink cursor around the active monitor, supports an amber
human-in-the-loop pause state (`desktop_pause_for_user`) and a host-enforced
Read-Only Observer Mode, and arms a physical global **`ESC`** kill-switch.

## 1. Multi-Monitor Workflow

- **User did NOT specify a monitor?** Call **`desktop_see_screen(all_monitors: true)`**
  first to view **all connected displays simultaneously** in one labeled grid
  with open windows grouped per monitor. Then switch directly to the relevant
  display with `desktop_see_screen(monitor_index: N)` (which moves the glowing
  DeepLink frame onto Monitor `N` automatically).
- **User DID specify a monitor?** Call `desktop_list_monitors` if you do not know
  its index, then `desktop_start_session(monitor_index: N, task_label: "...")`.

## 2. Intelligent Troubleshooting & Human-in-the-Loop Doctrine

For any non-trivial troubleshooting, system administration, or unfamiliar
application/remote-desktop workflow, follow this disciplined cycle:

1. **Observe Read-Only First:** Inspect the screen, read error dialogs, logs, or
   status output before changing anything.
2. **Stop, Pause, and Ask on Unknowns (`desktop_pause_for_user`):**
   - Never blindly guess or mash keys when you encounter:
     - An unfamiliar fullscreen app, locked-down/kiosk mode, or specialized
       operator interface whose navigation or exit flow is not obvious,
     - A login, operator card, PIN, MFA, or credential dialog,
     - Ambiguous state where two paths have different real-world consequences.
   - Instead, call **`desktop_pause_for_user(reason: "...")`** (shifts the frame
     to warm amber *"Your Turn"*, hides the DeepLink cursor, and disarms `ESC`
     so the user can freely type or click), explain clearly what you see, and
     ask the user either how to proceed or whether they would like to enter the
     credentials/step directly and tell you when to continue.
3. **Propose & Confirm Before Risky Changes:**
   - Before modifying configuration files, registry keys, system services,
     database/application state, transferring/overwriting files, or closing or
     restarting production apps, summarize your **Diagnosis + Proposed Action +
     Risk**, call `desktop_pause_for_user`, and wait for user approval.
4. **Act & Verify:** After every approved step, verify the outcome visually
   (using `see_after: true` or `desktop_see_screen`).

## 3. Remote Desktop Viewers (BeyondTrust, RDP, VNC, VMs, Custom Fullscreen UIs)

When interacting through a remote desktop viewer or a custom-rendered canvas:

- **Precision Clicking:** Local UIA sees the *viewer's* own toolbar and tabs (such
  as Command Shell, File Transfer, System Info), while the remote machine inside
  the viewer canvas is visual pixels. Pass **`grid: true, annotate: false`**
  (and **`full_resolution: true`** when reading dense text/logs or small
  buttons) on `desktop_see_screen` to overlay a 100px coordinate ruler grid on
  the image sent to you for dead-center `(x, y)` clicking.
- **Zoom Into Dense Logs:** Use `region: {x, y, width, height}` to crop-zoom
  into terminals, Event Viewer panes, or error dialogs.
- **Prefer Built-In Diagnostic Shells When Available:** If the remote tool has
  a native Command Shell, terminal, or System Info tab, running read-only CLI
  diagnostics there is faster and more reliable than hunting through deep menus.
- **Host vs. Guest Shortcuts & Typing:** Remember that OS-level hotkeys like
  `Win+R` or `Alt+Tab` may trigger on the local PC unless the viewer captures
  them; prefer clicking inside the remote window or using the viewer's own
  special-actions menu. If a remote input field does not accept `Ctrl+V` pasting,
  retry `desktop_type` with `use_clipboard: false`.

## 4. High-Speed Execution Playbook

- **Minimize LLM round-trips:** Pass `see_after: true` on standalone actions
  when you need immediate visual confirmation, and batch predictable steps into
  a single **`desktop_run_actions`** call (`launch_app`, `wait_for`, `windows`,
  `click`, `type`, `press_keys`, `scroll`, `move`, `drag`, `wait`).
- **Fast local UI checks:** Use **`desktop_read_ui`** (~50 to 90ms, zero image)
  for local Windows UIA inspection and **`desktop_wait_for`** instead of long
  blind waits.
- **Visual clarity:** Pass short `label` strings on clicks, keep
  `move_to_framed_monitor: true` when launching apps, use `desktop_highlight`
  when only pointing something out, and **always call `desktop_end_session`**
  when finished so the frame fades out.

## 5. Non-Negotiable Safety Guardrails

- **NEVER Sever Remote Access:** Do **not** disable or reset network adapters,
  change IP/DNS/VLAN/proxy settings, alter firewall rules, stop or restart remote
  support services (BeyondTrust/Bomgar, RDP/TermService, TeamViewer, AnyDesk,
  VPN/Tailscale), or initiate a reboot, shutdown, logoff, or screen lock without
  explicit user approval after warning about disconnect risk.
- **Immediate `ESC` Halt:** If any `desktop_*` tool returns `ABORTED_BY_ESC` or
  `LOCKED_AFTER_ESC`, **STOP IMMEDIATELY**. Do not retry or restart on your own;
  tell the user right away that you stopped because they pressed `ESC`.
- **Respect Read-Only Observer Mode:** If a tool returns
  `READ_ONLY_OBSERVER_MODE`, stay strictly in read-only inspection and
  `desktop_highlight` mode and guide the user rather than trying to click or type.
- **Protect Credentials:** Never read out or echo passwords or PINs, and prefer
  pausing with `desktop_pause_for_user` so the user can enter secrets directly.
