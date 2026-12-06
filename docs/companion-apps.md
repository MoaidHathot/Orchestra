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
| **Force stop…** (Windows) | If the original process can be verified, you can end it and its remaining child processes immediately. A second dialog defaults to Cancel. Force skips shutdown hooks; active work may be lost. |
| **Cancel** | Keep the same window and tab open. |

The dialog identifies the connected Portal by address and process ID, shows whether `open` started it
in the background or it was started in the foreground, and gives the active workflow count when available.
Desktop shutdown uses the local, current-user control channel. A 0.17.1 window can also gracefully stop
a **0.16 background Portal**: it verifies the OS process serving the pipe before sending that version’s
stop request. A 0.16 **foreground** Portal rejects that request; on Windows, **Force stop…** is available
for the verified original process. A window whose original host exited cannot stop its replacement.
On the command line, `open --stop` retains its existing **background-only** behavior.

Open **Authentication inbox** directly in this window. The desktop launcher (and `open --browser`)
connects your local user session automatically. If you open a foreground `orchestra portal` by URL,
choose **Show code in terminal** in the inbox to connect that tab. Choose **Sign in** there when
Microsoft needs you. Tool access uses manual review by default; **Approval mode → Enable auto-approve** grants
pending and future inbox access requests automatically.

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

On the Dashboard, the version beside **Orchestra** is the version reported by the running host. It is also shown in **Host → Health**.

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

On Windows 11 the native title bar and border use the dashboard’s dark palette. Windows still handles
dragging, resizing, Snap Layouts, shadows, and whether rounded corners are shown. High-contrast mode
uses system colors. A browser or PWA window uses its browser’s frame instead.

Host discovery is local and per configuration, using a current-user pipe and an OS-released
ownership lock. A random HTTP listener is not proof of an Orchestra host. Cold startup requires
a fixed local or wildcard `urls` binding (default `http://localhost:5000`); a foreground Portal
can also advertise the actual address of a dynamic port. `DOTNET_URLS` / `ASPNETCORE_URLS`
override configured bindings for the launcher. `--timeout <seconds>` defaults to 180; a slow
host can keep starting after that wait expires. Diagnostics name the startup log. If an older
Portal (pre-0.16) occupies the port, stop that instance once before using the launcher. The
launcher will not kill an unidentified host or its tracked live services.
