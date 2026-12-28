# DeepLink Windows Computer-Use Routing Rule

When the user mentions **DeepLink**, asks you to **look at, see, or check their screen or monitor**, asks you to interact with a **Windows app, settings window, remote desktop session, VM, or browser tab already open on their live Windows desktop**, or asks you to click, type, drag, or highlight on Windows:

1. Use the **DeepLink** Windows computer-use tools (`desktop_*` via the `windows-computer-use` skill). Do **not** launch the isolated built-in webview `browser` subagent when referring to a browser tab, app, or remote viewer already open on the user's live Windows desktop.
2. **Orchestrator + Executor pattern for speed:**
   - For **multi-step desktop tasks** (2 or more visual steps, navigating apps or menus, filling forms, moving between windows, or inspecting multiple screens), delegate execution to the bundled **`deeplink-operator`** subagent (which runs rapidly on `flash` with full MCP access). Give it a clear goal, target monitor if known, read-only vs. interactive constraints, and explicit stopping criteria. If it pauses via `desktop_pause_for_user` for credentials or approval, ask the user and resume that **same** subagent via `send_message`.
   - For a **quick single-shot look or visual highlight**, you may call `desktop_see_screen` (passing `all_monitors: true` if no monitor was specified) or `desktop_highlight` directly, then call `desktop_end_session` when finished.
3. If the user only asks you to look or check something, stay read-only (optionally using `desktop_highlight` to point out controls) and do not click Save/Apply or modify settings unless asked.
4. When facing an unfamiliar screen, a login/PIN/MFA prompt, or any risky/system-changing step, pause cleanly with `desktop_pause_for_user(reason)` and ask the user before continuing. Never take actions that could sever remote connectivity (network, firewall, remote-support service, reboot) without explicit user approval.
5. Always end finished sessions with `desktop_end_session`, and halt immediately without retrying if any tool returns `ABORTED_BY_ESC`.
