---
layout: default
title: Orchestra app and companion tabs
---

# One window for Orchestra and companion apps

```powershell
orchestra open                      # start the local host if needed and show its window
orchestra open --install-shortcut   # once: add Orchestra to your applications menu
```

On Windows, find **Orchestra** in Start and pin the shortcut there or to the taskbar. On macOS
the launcher is placed in `~/Applications`; on Linux it creates a desktop entry under the user's
applications directory. Installing a shortcut doesn't start a server. It remembers the effective
configuration file (if present) and working directory. To target a particular configuration, use
`orchestra open --config <path-to-orchestra.json> --install-shortcut`. For a desktop shortcut or
another destination, pass `--shortcut-dir <directory>`. Remove the old shortcut to replace it.

Clicking the launcher starts the same Portal and managed services as `orchestra portal`, or
reconnects to the Portal that already owns this configuration. Clicking the desktop window’s **×** asks what to do:

| Choice | Result |
|---|---|
| **Disconnect** (default) | Close only this window. Workflows, the Portal, and its managed services keep running. Open Orchestra again to reconnect. |
| **Stop Orchestra and close** | Gracefully shut down the connected Portal and its managed services, then close the window. This also works when someone started `orchestra portal` in another terminal under your account. Other clients lose their connection. |
| **Cancel** | Keep the same window and tab open. |

The dialog shows the current number of running workflows; stopping the host can interrupt them.
Desktop shutdown uses the local, current-user control channel and identifies the **specific host instance**.
If the host has exited, restarted, or predates 0.17.0, you can still disconnect, but the window cannot
stop a different or unidentified host. When upgrading, restart an older background Portal with
`orchestra open --stop` followed by `orchestra open`, or stop an older foreground Portal with **Ctrl+C** first.
On the command line, `open --stop` retains its existing **background-only** behavior.

## Put ActionView (or another dashboard) in a tab

Add **only the `ui` block** to your existing ActionView process in `orchestra.services.json`,
next to the effective `orchestra.json`. For example, with ActionView listening on port 5180:

```json
{
  "services": [
    {
      "name": "ActionView",
      "type": "process",
      "command": "dnx",
      "arguments": ["ActionView.Api", "--yes", "--", "--port", "5180"],
      "ui": { "title": "ActionView", "url": "http://localhost:5180", "openIn": "workspace" }
    }
  ]
}
```

Restart the host to load the sidecar. You will see **Dashboard | ActionView**. Add the same
block to any other managed web service; no code or plugin is needed. The service must actually
serve the URL you declare. Orchestra doesn't infer it from launch arguments or health probes,
and a child that opens its own browser must be configured using that child's own options.

- `title` defaults to the service name. Use a public HTTP(S) URL with an optional path; omit
  credentials, query strings and fragments. `localhost` means the **viewer's** machine.
- `openIn: "workspace"` (default) displays a separate-origin, sandboxed view. Tabs load on first
  selection, retain their page while switching, and restore the last selected app on reopening
  in the same browser profile and Portal origin. A new window reloads the companion itself.
- `openIn: "external"` always opens a browser link. Use it for apps that forbid framing or
  need top-level sign-in/pop-ups. Same-origin entries are also links. **Open in browser** is
  always available: a browser doesn't reliably tell Orchestra that a server refused framing.
- Optional services that failed remain listed. **Retry** refreshes the state and reloads the
  view; it doesn't rerun a command. Process restarts follow the service's own `restartPolicy`.

## Window and host options

`orchestra open` uses a desktop window and focuses it on repeat launches for the same Portal.
On Windows it uses .NET 10 Windows Desktop and the Edge WebView2 Runtime; macOS uses the system
AppKit/WebKit; Linux uses GTK 3 and WebKitGTK 4.1 via Python 3 (on Debian/Ubuntu: `python3-gi`,
`gir1.2-gtk-3.0`, `gir1.2-webkit2-4.1`). The desktop WebView has its own browsing data, separate
from an existing browser profile. If the desktop runtime is unavailable, the launcher reports the
Portal URL. `--browser` opens your default browser; `--print-url` starts/reconnects without opening
a window. Closing a normal browser tab or browser-installed PWA just disconnects: browsers own
their close button and do not show the desktop prompt. A
browser-installed PWA icon opens the site but cannot cold-start .NET; use the **launcher
shortcut** for that. The service worker provides an offline recovery page without caching API
responses, credentials, or workflow data.

Host discovery is local and per configuration, using a current-user pipe and an OS-released
ownership lock. A random HTTP listener is not proof of an Orchestra host. Cold startup requires
a fixed local or wildcard `urls` binding (default `http://localhost:5000`); a foreground Portal
can also advertise the actual address of a dynamic port. `DOTNET_URLS` / `ASPNETCORE_URLS`
override configured bindings for the launcher. `--timeout <seconds>` defaults to 180; a slow
host can keep starting after that wait expires. Diagnostics name the startup log. If an older
Portal (pre-0.16) occupies the port, stop that instance once before using the launcher. The
launcher will not kill an unidentified host or its tracked live services.
