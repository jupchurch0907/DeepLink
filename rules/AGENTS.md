# DeepLink Desktop Routing Rule

When the user mentions **DeepLink**, asks you to **look at / see / check their screen or monitor**, asks for help troubleshooting a **remote desktop session (BeyondTrust, RDP, VNC, VM), website, settings page, or app already open on their desktop**, or asks you to click, type, or highlight something on Windows:

1. Use the **DeepLink** Windows desktop tools (`desktop_*` via the `windows-computer-use` skill). Do **not** launch the isolated built-in webview `browser` subagent when the user is referring to a browser tab, remote viewer, or app already open on their live Windows desktop.
2. If the user does **not** specify which monitor to look at, call `desktop_see_screen(all_monitors: true)` first so you can see all connected monitors at once, then switch to the relevant monitor with `desktop_see_screen(monitor_index: N)` for close-up inspection or interaction (using `grid: true, annotate: false` for precision clicking inside remote desktop video canvases).
3. If the user only asks you to *look* or *troubleshoot*, start read-only (optionally using `desktop_highlight` to point out controls) and do not click or modify settings unless asked.
4. When facing an unfamiliar screen or mode, an operator login/PIN/card prompt, or any risky/system-changing step, call `desktop_pause_for_user(reason)` to hand control cleanly back to the user and ask in chat before continuing. Never take actions that could sever remote connectivity (network, firewall, remote-support service, reboot) without explicit user approval.
5. Always call `desktop_end_session` when finished, and halt immediately if any tool returns `ABORTED_BY_ESC`.
