# One-window Portal: research and delivery plan

## Evidence before implementation

- An isolated **ActionView.Api 0.23.1** using temporary data on a random loopback port rendered its real React dashboard inside a Chromium iframe on a second origin. With `allow-scripts allow-same-origin allow-forms`, SignalR negotiation succeeded and the frame kept its `performance.timeOrigin` across tab switches. No ActionView plugin or reverse proxy was necessary.
- [MDN's installability criteria](https://developer.mozilla.org/en-US/docs/Web/Progressive_web_apps/Guides/Making_PWAs_installable) call for a manifest, standalone display, start URL and 192/512-pixel icons. Loopback is a secure context (also checked in headless Chromium). Installation is browser-dependent; a PWA shortcut cannot bootstrap a stopped .NET process. No offline cache of run data or authenticated APIs is needed.
- [Iframe load/error semantics](https://developer.mozilla.org/en-US/docs/Web/HTML/Reference/Elements/iframe#error_and_load_event_behavior) do not distinguish a successful cross-origin load from a blocked or missing page. Use process-host state for known outages and offer retry/open separately for pages that refuse framing. Keep companion apps on their own origins.
- `ServiceManager` starts configured processes, but its process dictionary omits optional services that failed to start. Build the public catalog from declarations, not just live processes. Expose only display metadata and state.
- `PortalApp` initializes external infrastructure **before** Kestrel binds, including cleanup of tracked orphan processes. Starting a speculative second host to see if its port binds is unsafe. The launcher must coordinate before process startup, distinguish an existing Portal from an unrelated HTTP server, and leave desktop and host lifetimes independent.

## Checkpoints

1. **Catalog:** optional `ui` in process service configuration, validated public URL and display mode, read-only Portal API. Check failed optional processes, disabled/headless services, and absence of process arguments/environment from the API contract.
2. **Window:** lazy, retained companion views and selected-tab restoration alongside the existing dashboard; external fallback and installable manifest. Exercise real Chromium, including reload, tab state, offline service behavior and packaged assets.
3. **Launcher:** `orchestra open` attaches to the matching local Portal or starts it independently. Verify simultaneous opens, slow startup, foreign listeners, launch failure and graceful stop without terminating someone else's host. Make a shortcut invoke the launcher rather than a URL for cold starts.
4. **Release:** review the integrated behavior, run regressions and package smoke checks, commit the version bump, publish only to the configured local NuGet feed, and verify a clean install from that feed.
