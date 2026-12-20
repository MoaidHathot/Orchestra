# Managed MCP authentication: evidence and implementation checkpoints

## Mofta7 integration (Orchestra 0.20)

The host references `Mofta7`, `Mofta7.Entra` and `Mofta7.Sqlite` from the 0.3 SDK. Core is
transitive. Policies, coordination and inbox keep their namespaces in the primary assembly.
The package smoke test verifies exactly those four SDK assemblies, versions and binary hashes.
Orchestra 0.20.0 used six Mofta7 0.2 assemblies with the same credential and journal formats.
Orchestra keeps operator authentication, workflow-specific scope mapping, notifications, tool
discovery and the shared `McpProxy.Sdk` transport. This avoids moving the proxy's MCP 1.3.0
protocol dependencies to the version used by the optional `Mofta7.Mcp` client.

- `AuthenticationUpgradeTests` seeds the old schema, account record and independently calculated
  cache name and rule fingerprint. It checks preservation of sequence numbers and expiry, migration
  rollback, revocation before and after adoption, exact binding, and a revoked discovery attempt.
- `AuthenticationInboxTests` exercises grouped sign-in, cancellation, approvals, failure diagnostics,
  webhook redaction and desktop delivery. `EntraMcpConnectionTests` uses a real loopback MCP server,
  SDK credential fixtures and a watcher child process. `AuthenticationInboxUiTests` drives the Portal.
- Tests use synthetic accounts and credentials. A successful run does not certify a tenant's
  permissions, MFA, or Conditional Access requirements.

## Inbox presentation and desktop delivery (0.19.1)

The 0.19.0 checkbox was transient React state: reloading disabled delivery even with browser permission granted. Closing the window also removed the only local notification poller. Windows desktop alerts now subscribe to the host's coalesced inbox events and persist opt-in beside the journal. Activating an alert uses a fixed per-profile command with no URI arguments and only opens a connected inbox for an already-running host.

The Windows fixture found that a first-time unpackaged sender can return `ERROR_NOT_FOUND` when queried for its notification setting before the first toast. Verification independently reads the resulting test toast from Windows Notification Center, exercises its registered review URI from an existing ActionView window, then reopens the inbox after disconnect. Run `scripts/verify-portal-package.ps1` with `-VerifyDesktopWindow -VerifyInboxAlerts -ActionViewDll <dll> -PlaywrightModule <module>` on an interactive Windows desktop. The test removes its fixture-specific toast and registry entries. Browser tests cover separate approval actions, grouped sign-in, failure diagnostics and rule revocation. A fixture-only screenshot can be generated with `node scripts/preview-auth-inbox.mjs <playwright-module> <output> [wwwroot]`.

## Findings that determined the design

- Incident evidence: the global definition was remote, but initial tool-discovery probes exceeded
  their five-second budget. The old code allowed a Prompt step to start with an unknown count.
  Two early PR-review sessions invoked a cached npm CLI through PowerShell after checking `--help`;
  later retries called the hosted `ask` and `retrieve`. This established two distinct client paths,
  not an MCP-to-CLI fallback in Orchestra. It did not establish why the upstream was slow or the
  specific application's Entra policy decision. No business content from those runs is a test fixture.
- [Azure.Identity's contract](https://learn.microsoft.com/en-us/dotnet/api/azure.identity.interactivebrowsercredentialoptions.disableautomaticauthentication):
  silent acquisition can require explicit interaction. The pre-existing fake-credential integration
  tests confirmed that a missing/corrupt record cannot open a browser, a cancelled reconnect preserves
  the saved identity, and a fresh process reuses the protected cache.
- [Entra token protection](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-token-protection)
  requires supported device-bound authentication. UI automation does not provide it. React only
  decides Orchestra access; the SDK owns sign-in. Provider error descriptions are not parsed as policy.
- The pinned [MCP HTTP credential handler](https://github.com/MoaidHathot/mcp-proxy/blob/fcdb5c6983cb1e92e95205f5490398fa340fc276/src/McpProxy.Sdk/Authentication/DefaultAzureCredentialAuthHandler.cs)
  invokes the configured credential before sending each backend request. Capture execution identity
  before a shared connection starts, enforce it on the per-server proxy, and keep credentials out of audit data.

## Plan, review, and acceptance evidence

1. **Readiness before inference.** Review found that a null count also represents an unmanaged
   inline MCP, so a global `null == failure` change would break unrelated steps. The new bounded
   admission path is scoped to managed Entra connections. It tests a real timeout and cancellation
   and asserts zero agent starts. Subagent MCP resolution also retains model and skills across cloning.
2. **Operator decisions, independently of identity consent.** Review found that generic human-input
   replies do not authenticate the respondent and the Portal HTTP client can replay mutations.
   The inbox uses its own local operator endpoint and non-retrying actions. SQLite holds request
   history and rules, not access tokens. Tests cover concurrency, restart, expiry/reauthentication,
   revocation and re-grant, changes of scope/account/definition, policy failure, and redacted notifications.
   A real Streamable HTTP MCP fixture with a fake token issuer verifies both authenticated tool
   calls and the refusal of ungated or revoked proxy access.
3. **Browser and runtime.** The Playwright fixture drives the real Portal, API, journal, admission
   gate, and Prompt executor, substituting only the identity, discovered tool catalog and model.
   Four runs produce four records, one challenge, zero agent starts before approval; expired
   credentials produce one sign-in button and one explicit fake sign-in. A separate live Copilot
   test uses the real pinned CLI and a harmless local MCP: the model must obtain a random answer
   using `workiq-ask`, with no native shell, task tool, or unapproved sibling tool in its catalog.
   Silent read-only discovery against the existing hosted Work IQ connection listed `ask` and
   `retrieve`. No real interactive sign-in, MFA, or policy approval was automated.

```powershell
dotnet test tests/Orchestra.Host.Tests --filter 'FullyQualifiedName~AuthenticationInboxTests|FullyQualifiedName~AuthenticationUpgradeTests|FullyQualifiedName~EntraMcpConnectionTests|FullyQualifiedName~LocalInboxSessionTests'
dotnet test tests/Orchestra.Portal.E2E --filter 'FullyQualifiedName~AuthenticationInboxUiTests'
# Requires a signed-in Copilot account, Node, and an available chat model:
dotnet test tests/Orchestra.Copilot.Tests --filter 'FullyQualifiedName~AdmissionAllowlist_OffersOnlyTheDeclaredMcpToolToTheRealModel'
# Optional, explicitly read-only; does not launch interactive sign-in:
orchestra mcp test workiq
```
