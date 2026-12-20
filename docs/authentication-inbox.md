---
layout: default
title: Managed MCP authentication inbox
---

# Managed MCP authentication inbox

Use the inbox when an unattended Copilot step needs a delegated, hosted MCP such as Work IQ.
It records **which workflow, version, run, trigger and step requested access, what tools and
scopes it needs, why, and how the request ended**. An approved connection uses the identity
provider's silent token flow. Only an operator's **Sign in** action can start interactive
authentication for a waiting request. An Orchestra approval is not Entra consent or MFA.

**To approve all inbox access requests automatically:** in a connected Portal window, open
**Authentication inbox → Approval mode → Enable auto-approve**. Manual review is the default.
Enabling it grants the equivalent of **Allow once** to every waiting tool-access request and to
new requests across this workspace, even with the window closed or the host restarted. Open
**Approval mode → Turn off auto-approve** to resume manual review for new requests. It creates
no saved rules and does not revoke access already granted to a running step. Existing saved
rules still apply. Activity identifies automatic decisions as **Auto-approved**.

If Microsoft needs you to choose an account, give consent, or complete MFA, the request still
waits for **Sign in** in the inbox. That button opens Microsoft's own sign-in page.

## Upgrading from 0.19.x

Orchestra 0.20 uses [Mofta7](https://github.com/MoaidHathot/Mofta7) for credential acquisition,
approval, shared sign-in and durable storage. Keep the same OS user, workspace `dataPath` and
MCP configuration. The CLI and host use the existing `Orchestra-MCP-…` account records and
protected Azure.Identity cache. There is no token export or cache conversion.

1. Stop the old host and back up `dataPath/authentication-inbox` before upgrading.
2. Start the new host. First inbox use upgrades `audit.db` in a transaction. History keeps its
   sequence numbers, auto-approval retains its last setting, and abandoned requests become
   **Interrupted**. Desktop alert preferences are kept beside the journal.
3. Review **Saved rules**. Existing rules keep their IDs and original expiry. They remain
   visible and revocable but can authorize a new request only after its **full** old fingerprint
   matches, including the selected account ID and original connection settings. A display name
   alone never selects a rule. Runs and triggers remain separate in Activity.

The upgrade archives the old tables inside the database. Use one host version per data directory.
To roll back, stop the host and restore the matching pre-upgrade backup; recheck approval mode
and any revocations made since the backup before running workflows.

## Pilot one step

1. Open **Dashboard → Authentication inbox**. With `orchestra open`, `orchestra open --browser`,
   or `orchestra portal --open`, the launcher connects the window automatically. If you started
   `orchestra portal` and browsed to its local URL yourself, select **Show code in terminal**,
   then enter the eight-digit code from that Portal's terminal and select **Connect tab**.
   The same pending requests, saved rules, and activity are available in either case.

2. In the effective `orchestra.mcp.json`, set `auth.approvalInbox` to `true` on the **hosted**
   connection. Set an exact, case-sensitive `allowedTools` list, for example `["ask", "retrieve"]`.
   To pilot just one workflow without changing others, make a distinct `workiq-reviewed`
   entry with the same endpoint, tenant, client, redirect and scopes, and reference only that
   entry from the pilot step. Existing account selection and protected credential cache are reused.
   An unreviewed alias remains an unreviewed connection; enroll the original and remove the
   pilot alias if review should be mandatory for all users of that endpoint.

   ```yaml
   # On the existing workiq-context Prompt step:
   mcps: [workiq-reviewed, powerreview]
   mcpPurpose: Find discussions and documents related to this pull request.
   ```

   `mcpPurpose` is operator-facing text, not a template. Don't put secrets, work-item contents
   or prompts in it. If omitted, the audit identifies the step's declared connection requirement.

3. Open **Authentication inbox → Desktop alerts → Enable desktop alerts**. Enabling sends a test; use **Send test** to check delivery later. On an interactive Windows 10 (2004 or later) or Windows 11 desktop, the installed Orchestra host delivers alerts and remembers your preference. You can minimize or disconnect the window. Keep the host running. Selecting a notification opens the matching inbox, including when you were viewing a companion tab.

   If there is no banner, check **Windows Notification Center** (`Win+N` on Windows 11), **Settings → System → Notifications → Orchestra**, and **Do not disturb**. On hosts without the Windows sender, the inbox offers browser notifications where supported. Allow notifications for the site and leave a dashboard tab open. Browser preferences are local to the browser and site.

   Optionally set `ORCHESTRA_AUTH_INBOX_WEBHOOK` to an operator-controlled HTTPS receiver. This independent channel and the structured host log also work without a tab.

## Reading the inbox

- In a connected window, a running dashboard card shows **Sign-in needed** or **Approval needed**. Its execution view lists the affected steps and services and marks them **Waiting for access** in the graph and timeline. Choose **Review access** in either place to see and answer just that run’s pending requests. **Back to execution** returns to the same step; the run keeps streaming while you review. A plain browser tab shows **Checking MCP access** until you connect it. Time spent waiting counts toward a configured step timeout.
- **Pending** shows requests that currently need a decision or sign-in. Each card identifies the workflow, step, run, account, purpose, tools and delegated scopes. A badge beside the dashboard’s inbox button shows the number still waiting.
- **Saved rules** shows which workflow step may use which service, which account it uses, and when its rule expires. Expand **Request details** for exact tools and identifiers. **Revoke** removes the saved rule.
- **Activity** groups the events on each page by request and labels outcomes in plain language. Expand a row for its timeline, diagnostic code and correlation ID. Routine token activity has its own disclosure. Use **Older events** for earlier entries.
- **Settings → Connections → Test** uses the running connection's inbox for an enrolled service.
  Its request is labeled **Connection test**. Use **Open authentication inbox** from Settings to
  answer it. Restart Portal before testing changes to an enrolled connection's tools or identity.
- A [library watcher with `fetch.managedMcp`](host.md#watcher-trigger) appears as **Watcher: _name_**,
  step **fetch**. **Allow once** covers the connection's configured tools for that poll, as does
  auto-approve when enabled. The script and its imports are not version-pinned, so no 30-day rule
  is offered. A watcher that does not call the connection does not request credentials.

## Decisions and failures

- **Allow once** admits only the selected execution attempt. **Remember for this step** admits
  the displayed tool set for 30 days. The rule binds the selected account ID, endpoint, tenant,
  client, redirect, delegated scopes, connection name, allowed tools, workflow document hash,
  source path, workflow name/version, step and purpose. An unversioned in-memory definition
  without a document fingerprint can only receive one-time approval. Revoke a rule in the inbox.
- Requests from runs stay separate in history. New waiting requests with the same approval scope
  share a notification. When credentials expire, waiters for the same connection share a sign-in;
  sign-in **never** grants tool access. A changed account cannot use the old account's approval.
  Restart the host after intentionally switching accounts so it creates a fresh upstream MCP session.
- Silent token requests and outcomes are audited. If interaction becomes necessary before an
  outbound call, only credential acquisition is retried after sign-in; the tool operation is not replayed.
  Known Conditional Access refusals are recorded as `PolicyBlocked`, with the provider's diagnostic
  code and correlation ID when supplied. Unknown failures do not become guesses about tenant policy.
- Required Entra MCP discovery has at most two bounded attempts using `toolDiscoveryProbeTimeoutSeconds`.
  Zero tools or unverified discovery fails the step **before inference**. `McpAdmission` failures don't
  trigger the workflow's generic retry loop. Ordinary inline/unmanaged MCPs outside the pilot retain
  their prior discovery semantics. Inbox waits expire after ten minutes or an earlier step/run deadline.
- Enrolled steps use a source-qualified tool allowlist: the verified tools of the step's declared
  host connections and its registered Orchestra engine tools. Built-in PowerShell, bash, and task
  delegation are not substitutes. Providers without exact allowlist support fail before inference.
  Admission is connection-level: **Allow once** approves the displayed exact set, not just its first
  member. Use a single-tool connection to authorize only `ask`, for example.

## Audit and operating boundary

The host stores append-only transitions, approval mode changes, and revocable rules at
`dataPath/authentication-inbox/audit.db`. Hosts using that data directory share the saved mode.
The history can be paged by sequence. Pending waits cannot be answered after cancellation or replayed
on restart. One running inbox owns a data directory at a time. Back up or archive the database with
the host stopped; no automatic deletion is performed. Restrict its directory to the operator/service
account: workflow names, purpose, account labels, and connection metadata are operational data.

The launcher requests a one-use handoff over the current-user control pipe for the exact running
Portal. A private local page posts it to that loopback origin. The handoff expires in two minutes;
no credential goes in a URL or command line. The resulting session stays in the tab's origin-scoped
session storage. Closing the tab discards it; restarting the host invalidates it. A bare dashboard
URL does not confer reviewer access. An interactive foreground Portal can pair that tab with a
one-use code (two minutes, five attempts) printed only to its attached terminal. If error output
is redirected or the host runs in the background, use `orchestra open --browser` to connect instead.
Connecting a tab does not sign in to Microsoft or approve any workflow. Browser origins, loopback peers and hostnames are checked. The audit identifies the
local session, not a verified Microsoft username. Use this on a trusted local machine; processes
with the same OS user's unrestricted filesystem authority are not isolated from each other.

Existing headless API integrations that explicitly configure `ORCHESTRA_AUTH_INBOX_OPERATOR_SHA256`
may still use their verifier-backed header. The desktop and launcher-opened browser do not use it.

Protected data-plane routes require short-lived, per-step capabilities. An aggregate MCP route
cannot grant access to an enrolled backend. Copilot sessions with an inbox allowlist use only
explicit MCP configuration and decline SDK-side OAuth challenges; the host owns authentication.

### If a sign-in window opens without an inbox request

Open **Pending → Connections outside this inbox** to see which registered connections manage
access separately. When at least one connection is enrolled, the host now leaves local (stdio)
MCP helpers stopped until used, unless explicitly configured with `"connectOnFirstUse": false`.
In a step that mixes reviewed and unreviewed MCPs, inbox admission happens before the host probes
the other connections. Without an enrolled connection, set `"connectOnFirstUse": true` on a
local helper to defer its startup.

A helper you actually use can still open its own login. For inbox-controlled Microsoft sign-in,
use the hosted Entra connection by name instead of invoking its CLI or a separate proxy. A
standalone process, Command/Script step, external service, provider setup, or an explicit
`orchestra mcp connect` has its own sign-in flow. For an unrecognized prompt, match its application
and time (or correlation ID) against the identity provider's sign-in log.

Desktop alerts use generic approval, sign-in or failure text. Windows uses a per-profile sender and a fixed review-only activation. The HTTPS webhook contains only the request ID, status, server, workflow, run and step, never a token,
prompt, callback URL or approval link. Equal failures on a connection are coalesced for two minutes;
each request still has its own audit entry. Webhook delivery is best-effort, with bounded buffering
and no redirects; failed delivery is logged. The journal remains the authoritative record.

See [research and verification](research/authentication-inbox-verification.md) for reproducible checks.
