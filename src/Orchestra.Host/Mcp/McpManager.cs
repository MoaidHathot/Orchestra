using System.Net;
using System.Net.Sockets;
using McpProxy.Abstractions;
using McpProxy.Sdk.Configuration;
using McpProxy.Sdk.Debugging;
using McpProxy.Sdk.Proxy;
using McpProxy.Sdk.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Orchestra.Engine;
using Orchestra.Host.McpServer;

namespace Orchestra.Host.Mcp;

/// <summary>
/// Manages globally shared MCP servers defined in the global orchestra.mcp.json file.
/// Uses the McpProxy SDK to host an in-process proxy with isolated Streamable HTTP
/// routes for global MCP servers. Backends are validated at startup (delegated Entra connections on first use) and shared
/// across steps. Steps that reference global MCPs have their configurations
/// transparently replaced with a <see cref="RemoteMcp"/> pointing to that server's route.
/// </summary>
public partial class McpManager : IMcpResolver, IMcpStepAdmission, IAsyncDisposable
{
	/// <summary>
	/// Effective "no transport timeout" value used when
	/// <see cref="McpServerOptions.DefaultOrchestraInvokeTimeoutSeconds"/> is <c>0</c>.
	/// The Copilot MCP SDK takes <c>Timeout</c> as <see cref="int"/> milliseconds and ships
	/// with a built-in default of roughly three minutes when the value is <c>null</c>; that
	/// default is what causes the "180-second cliff" on long-running sync
	/// <c>invoke_orchestration</c> calls. To honor <see cref="McpServerOptions"/>'s documented
	/// contract that <c>0 = no transport timeout</c>, we stamp this large but finite value
	/// (<c>int.MaxValue</c> ms ≈ 24.8 days) onto Orchestra data-plane MCPs that have no
	/// explicit per-entry override. The engine's own server-side deadlines (orchestration
	/// timeout, step timeout, sync-invoke timeout) remain authoritative.
	/// </summary>
	internal static readonly TimeSpan EffectivelyInfiniteTransportTimeout =
		TimeSpan.FromMilliseconds(int.MaxValue);

	private readonly ILogger<McpManager> _logger;
	private readonly McpServerOptions _mcpServerOptions;
	// An explicit connection test must return the actual backend error. Ordinary startup leaves
	// delegated sign-in until first use so an expired work account doesn't block unrelated runs.
	internal bool ProbeDelegatedAtStartup { get; init; }

	/// <summary>
	/// The names of global MCP servers managed by this instance.
	/// Used for name-based matching in <see cref="Resolve"/> so that cloned/template-resolved
	/// copies of global MCPs are still correctly identified and routed through the proxy.
	/// </summary>
	private readonly HashSet<string> _globalMcpNames = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// The original global <see cref="Engine.Mcp"/> objects from orchestra.mcp.json,
	/// exposed via <see cref="GlobalMcps"/> for other components to inspect.
	/// </summary>
	private readonly List<Engine.Mcp> _globalMcpList = [];

	/// <summary>
	/// The in-process WebApplication hosting the MCP proxy.
	/// </summary>
	private WebApplication? _proxyApp;

	/// <summary>
	/// The per-server proxy base URL (e.g. <c>http://localhost:{port}/mcp</c>).
	/// Individual server routes are at <c>{baseUrl}/{serverName}</c>.
	/// </summary>
	private string? _proxyBaseUrl;

	/// <summary>
	/// The port the proxy is listening on.
	/// </summary>
	private int _proxyPort;

	/// <summary>
	/// Whether the manager has been initialized with global MCPs.
	/// </summary>
	private bool _initialized;
	private bool _stopped;

	private readonly AuthenticationInbox? _inbox;
	private readonly EntraMcpCredentials _credentials;
	public McpManager(ILogger<McpManager> logger, McpServerOptions? mcpServerOptions = null,
		AuthenticationInbox? inbox = null, EntraMcpCredentials? credentials = null)
	{
		_logger = logger;
		_mcpServerOptions = mcpServerOptions ?? new McpServerOptions();
		_inbox = inbox;
		_credentials = credentials ?? new();
	}

	/// <summary>
	/// Gets all globally managed MCPs (the original config objects from orchestra.mcp.json).
	/// </summary>
	public IReadOnlyCollection<Engine.Mcp> GlobalMcps => _globalMcpList;

	/// <summary>
	/// Gets whether the proxy is running and managing global MCPs.
	/// </summary>
	public bool IsRunning => _proxyApp is not null;

	/// <summary>
	/// Initializes the MCP proxy with the given global MCPs from orchestra.mcp.json.
	/// Connects and validates non-delegated backends before starting the proxy. A failed
	/// backend aborts initialization and disposes all connections already opened.
	/// </summary>
	public async Task InitializeAsync(Engine.Mcp[] globalMcps, CancellationToken cancellationToken = default)
	{
		if (_initialized)
			throw new InvalidOperationException("McpManager has already been initialized.");

		cancellationToken.ThrowIfCancellationRequested();
		_initialized = true;

		if (globalMcps.Length == 0)
		{
			LogNoGlobalMcps();
			return;
		}

		// Track the global MCP names for name-based matching in Resolve
		foreach (var mcp in globalMcps)
		{
			_globalMcpNames.Add(mcp.Name);
			_globalMcpList.Add(mcp);
		}

		// Find an available port
		_proxyPort = GetAvailablePort();

		// Build the per-server proxy base URL
		_proxyBaseUrl = $"http://localhost:{_proxyPort}/mcp";

		// Start the in-process proxy
		try
		{
			await StartProxyAsync(globalMcps, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			await StopProxyAsync(CancellationToken.None);
			throw;
		}
		catch (Exception ex)
		{
			LogProxyStartFailed(ex);
			await StopProxyAsync(CancellationToken.None);
			throw;
		}

		if (_proxyBaseUrl is not null)
			LogProxyStarted(_proxyPort, globalMcps.Length, string.Join(", ", globalMcps.Select(m => m.Name)));
	}

	/// <summary>
	/// Resolves MCPs for a step. Each global MCP (identified by name) is replaced
	/// with a <see cref="RemoteMcp"/> pointing to its per-server proxy route
	/// (e.g. <c>http://localhost:{port}/mcp/{name}</c>).
	/// Inline MCPs are returned unchanged, except that any <see cref="RemoteMcp"/>
	/// targeting Orchestra's own data-plane endpoint without an explicit
	/// <see cref="Engine.Mcp.Timeout"/> has the configured
	/// <see cref="McpServerOptions.DefaultOrchestraInvokeTimeoutSeconds"/> applied
	/// so that long-running <c>invoke_orchestration</c> calls in sync mode do not
	/// hit the Copilot SDK's ~3-minute default MCP request timeout.
	///
	/// When <paramref name="parent"/> is supplied, additionally stamps parent-execution
	/// headers (see <see cref="OrchestraHeaders"/>) on any <see cref="RemoteMcp"/> whose
	/// endpoint targets this Orchestra host. The headers let server-side MCP tool handlers
	/// (e.g. <c>DataPlaneTools.InvokeOrchestration</c>) auto-populate <c>parentExecutionId</c>
	/// for nested invocations, restoring run lineage that was previously lost when an LLM
	/// agent recursively invoked orchestrations through MCP.
	/// Endpoints that are NOT Orchestra-owned receive no headers (avoiding leakage of
	/// internal execution IDs to foreign servers).
	/// </summary>
	/// <remarks>
	/// Name-based matching is used instead of reference equality because upstream
	/// template resolution (<see cref="TemplateResolver.ResolveStaticMcp"/>) creates
	/// new MCP object instances, which would break reference-equality checks.
	/// </remarks>
	public Engine.Mcp[] Resolve(Engine.Mcp[] mcps, ParentExecutionAnnotation? parent = null)
	{
		if (mcps.Length == 0)
			return mcps;

		var result = new List<Engine.Mcp>(mcps.Length);
		var changed = false;

		foreach (var mcp in mcps)
		{
			Engine.Mcp current = mcp;
			if (mcp is RemoteMcp { RequiresHost: true } && (!_globalMcpNames.Contains(mcp.Name) || _proxyBaseUrl is null))
				throw new InvalidOperationException($"Managed MCP '{mcp.Name}' requires an initialized Orchestra host connection.");

			// Step 1 — replace global MCPs (defined in orchestra.mcp.json) with a
			// RemoteMcp pointing at the per-server proxy route.
			if (_globalMcpNames.Contains(mcp.Name) && _proxyBaseUrl is not null)
			{
				// Look up the original global definition so we can preserve its semantic
				// timeout when the orchestration didn't override it.
				var originalGlobal = _globalMcpList.FirstOrDefault(g =>
					string.Equals(g.Name, mcp.Name, StringComparison.OrdinalIgnoreCase));

				current = new RemoteMcp
				{
					Name = mcp.Name,
					Type = McpType.Remote,
					Endpoint = $"{_proxyBaseUrl}/{mcp.Name}",
					Headers = [],
					Timeout = mcp.Timeout ?? originalGlobal?.Timeout, // Orchestration override > global default
				};
				changed = true;
			}

			// Step 2 — for the Orchestra data-plane MCP specifically, apply a transport
			// timeout when neither the orchestration nor a global definition supplied one.
			// Detection considers both the inline MCP (current.Endpoint == /mcp/data) and
			// global MCPs whose original definition pointed at /mcp/data, since by step 1
			// the endpoint has already been rewritten to the proxy URL for global ones.
			//
			// Two sub-cases:
			//   2a. DefaultOrchestraInvokeTimeoutSeconds > 0: stamp the configured default.
			//   2b. DefaultOrchestraInvokeTimeoutSeconds == 0: stamp the
			//       EffectivelyInfiniteTransportTimeout sentinel so the Copilot MCP SDK's
			//       built-in ~3-minute default does NOT silently kick in. The docs on
			//       McpServerOptions.DefaultOrchestraInvokeTimeoutSeconds promise that 0
			//       disables the client-side transport timeout entirely; leaving Timeout
			//       null would break that promise (the SDK's 180s default applies and
			//       aborts long sync invokes — the well-known "180-second cliff").
			if (current.Timeout is null)
			{
				var originalGlobal = _globalMcpNames.Contains(mcp.Name)
					? _globalMcpList.FirstOrDefault(g =>
						string.Equals(g.Name, mcp.Name, StringComparison.OrdinalIgnoreCase))
					: null;

				if (TargetsOrchestraDataPlane(mcp) || TargetsOrchestraDataPlane(originalGlobal))
				{
					var configured = _mcpServerOptions.DefaultOrchestraInvokeTimeoutSeconds;
					var applyingInfinite = configured <= 0;
					var defaultTimeout = applyingInfinite
						? EffectivelyInfiniteTransportTimeout
						: TimeSpan.FromSeconds(configured);

					current = current switch
					{
						RemoteMcp r => new RemoteMcp
						{
							Name = r.Name,
							Type = r.Type,
							Endpoint = r.Endpoint,
							Headers = r.Headers,
							Timeout = defaultTimeout,
						},
						LocalMcp l => new LocalMcp
						{
							Name = l.Name,
							Type = l.Type,
							Command = l.Command,
							Arguments = l.Arguments,
							WorkingDirectory = l.WorkingDirectory,
							// Carry Environment across the default-timeout clone; dropping it
							// here would silently strip env vars (commonly API keys) from
							// every MCP that goes through the data-plane catch-all path.
							Environment = l.Environment,
							Timeout = defaultTimeout,
						},
						_ => current,
					};

					if (applyingInfinite)
					{
						LogAppliedDataPlaneInfiniteTimeout(mcp.Name);
					}
					else
					{
						LogAppliedDataPlaneDefaultTimeout(mcp.Name, configured);
					}
					changed = true;
				}
			}

			// Step 2c — catch-all default for any MCP that is NOT the Orchestra data plane
			// and that still has no Timeout after steps 1+2. When the host sets
			// `mcpServer.defaultMcpToolCallTimeoutSeconds`, stamp it onto these MCPs so the
			// Copilot SDK's ~3-minute built-in default doesn't silently apply. Semantics:
			//   - null  → leave as-is (SDK 180s default remains; backward-compatible).
			//   - 0     → stamp EffectivelyInfiniteTransportTimeout (mirror of step 2 above).
			//   - > 0   → stamp TimeSpan.FromSeconds(value).
			// A per-mcps[] timeoutSeconds on the orchestration always wins because it was
			// already populated into Timeout before this step runs.
			if (current.Timeout is null && _mcpServerOptions.DefaultMcpToolCallTimeoutSeconds is { } catchAllSeconds)
			{
				// Skip Orchestra data-plane MCPs — they're already handled in step 2 above
				// (and even if they fell through there, the contract is that the data-plane
				// knob is the authoritative one for that endpoint).
				var originalGlobalForCatchAll = _globalMcpNames.Contains(mcp.Name)
					? _globalMcpList.FirstOrDefault(g =>
						string.Equals(g.Name, mcp.Name, StringComparison.OrdinalIgnoreCase))
					: null;

				if (!TargetsOrchestraDataPlane(mcp) && !TargetsOrchestraDataPlane(originalGlobalForCatchAll))
				{
					var applyingInfinite = catchAllSeconds <= 0;
					var defaultTimeout = applyingInfinite
						? EffectivelyInfiniteTransportTimeout
						: TimeSpan.FromSeconds(catchAllSeconds);

					current = current switch
					{
						RemoteMcp r => new RemoteMcp
						{
							Name = r.Name,
							Type = r.Type,
							Endpoint = r.Endpoint,
							Headers = r.Headers,
							Timeout = defaultTimeout,
						},
						LocalMcp l => new LocalMcp
						{
							Name = l.Name,
							Type = l.Type,
							Command = l.Command,
							Arguments = l.Arguments,
							WorkingDirectory = l.WorkingDirectory,
							// Same as the data-plane clone above — preserve Environment
							// across the catch-all default-timeout clone.
							Environment = l.Environment,
							Timeout = defaultTimeout,
						},
						_ => current,
					};

					if (applyingInfinite)
					{
						LogAppliedCatchAllInfiniteTimeout(mcp.Name);
					}
					else
					{
						LogAppliedCatchAllDefaultTimeout(mcp.Name, catchAllSeconds);
					}
					changed = true;
				}
			}

			// Step 3 — when a parent annotation is supplied, stamp parent-execution headers
			// on any RemoteMcp whose endpoint targets this Orchestra host. Headers are
			// overwritten (not merged with caller-supplied values) so the orchestration YAML
			// cannot spoof the parent ID.
			if (parent is not null
				&& current is RemoteMcp remoteForParent
				&& IsOrchestraOwnedEndpoint(remoteForParent.Endpoint))
			{
				var headers = new Dictionary<string, string>(remoteForParent.Headers, StringComparer.OrdinalIgnoreCase)
				{
					[OrchestraHeaders.ParentExecutionId] = parent.ExecutionId,
					[OrchestraHeaders.ParentOrchestrationName] = parent.OrchestrationName,
					[OrchestraHeaders.ParentStepName] = parent.StepName,
				};

				// The root id lets server-side tools auto-scope queries to the caller's
				// whole execution tree (e.g. list_child_runs). Falls back to the parent
				// id when the engine didn't supply one (top-level orchestrations).
				headers[OrchestraHeaders.RootExecutionId] = parent.RootExecutionId ?? parent.ExecutionId;

				current = new RemoteMcp
				{
					Name = remoteForParent.Name,
					Type = remoteForParent.Type,
					Endpoint = remoteForParent.Endpoint,
					Headers = headers,
					Timeout = remoteForParent.Timeout,
				};
				changed = true;
			}

			result.Add(current);
		}

		return changed ? [.. result] : mcps;
	}

	/// <summary>
	/// Per-server probe timeout used by <see cref="GetGlobalMcpToolCountsAsync"/>.
	/// Bounds how long a single backend can stall the step-start probe. Tunable via
	/// <see cref="McpServerOptions.ToolDiscoveryProbeTimeoutSeconds"/>.
	/// </summary>
	private TimeSpan ToolProbeTimeout =>
		TimeSpan.FromSeconds(Math.Max(1, _mcpServerOptions.ToolDiscoveryProbeTimeoutSeconds));

	/// <inheritdoc/>
	/// <remarks>
	/// Implementation queries Orchestra's in-process <c>McpProxy.Sdk</c> via
	/// <see cref="IPerServerProxyRegistrar"/> — the same surface the LLM hits at
	/// <c>http://localhost:{port}/mcp/{name}</c>, so the count is exactly what
	/// <c>tools/list</c> would return for the Copilot SDK.
	/// <para>
	/// Each probe is bounded by <see cref="ToolProbeTimeout"/>. Unknown names and
	/// timed-out probes are mapped to <see langword="null"/>. Backend failures return
	/// 0 so callers can fail fast with the recorded error rather than run without tools.
	/// </para>
	/// </remarks>
	public async Task<IReadOnlyDictionary<string, int?>> GetGlobalMcpToolCountsAsync(
		IEnumerable<string> mcpNames,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(mcpNames);

		var requested = mcpNames
			.Where(n => !string.IsNullOrWhiteSpace(n))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		var result = new Dictionary<string, int?>(requested.Length, StringComparer.OrdinalIgnoreCase);
		if (requested.Length == 0)
			return result;

		var registrar = TryGetPerServerProxyRegistrar();
		var probeTimeout = ToolProbeTimeout;

		foreach (var name in requested)
		{
			// Only probe names that match a global MCP we actually manage; for everything
			// else we report `null` (unknown) so callers don't conflate "inline / not ours"
			// with "Connected but zero tools".
			if (!_globalMcpNames.Contains(name))
			{
				result[name] = null;
				continue;
			}

			result[name] = await ProbeServerToolCountAsync(name, registrar, probeTimeout, cancellationToken)
				.ConfigureAwait(false);
		}

		return result;
	}

	/// <summary>
	/// Probes a single backend's <c>tools/list</c> via the in-process proxy's
	/// <see cref="SingleServerProxy"/>. Returns the tool count, 0 for backend failures,
	/// or <see langword="null"/> when the probe times out or the registrar isn't available.
	/// Caller cancellation propagates.
	/// </summary>
	/// <remarks>
	/// Test-only: <see cref="McpManagerTests"/>' <c>TestableMcpManager</c> overrides
	/// this so unit tests can supply deterministic counts without spinning up the
	/// proxy or any HTTP traffic.
	/// </remarks>
	protected virtual async Task<int?> ProbeServerToolCountAsync(
		string mcpName,
		IPerServerProxyRegistrar? registrar,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		if (registrar is null)
		{
			LogToolProbeNoRegistrar(mcpName);
			return null;
		}

		SingleServerProxy? proxy;
		try
		{
			proxy = registrar.GetProxy(mcpName);
		}
		catch (Exception ex)
		{
			LogToolProbeRegistrarFailed(mcpName, ex.Message);
			return null;
		}

		if (proxy is null)
		{
			LogToolProbeProxyMissing(mcpName);
			return null;
		}

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		cts.CancelAfter(timeout);

		var startedAt = DateTimeOffset.UtcNow;
		try
		{
			var listResult = await proxy.ListToolsAsync(cts.Token).ConfigureAwait(false);
			var count = listResult.Tools?.Count ?? 0;
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogToolProbeSucceeded(mcpName, count, elapsedMs);
			return count;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Outer cancellation — re-throw so the step itself can fail with the
			// caller's cancellation, not a swallowed timeout.
			throw;
		}
		catch (OperationCanceledException)
		{
			// Inner timeout (probe's own per-call budget elapsed). Unknown — the
			// backend may or may not have tools; let the post-LLM check decide.
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogToolProbeTimedOut(mcpName, elapsedMs, (long)timeout.TotalMilliseconds);
			return null;
		}
		catch (Exception ex)
		{
			// Hard exception from the proxy (e.g. McpProxy.Sdk 1.20+ propagates
			// deferred-connect failures here instead of silently returning an
			// empty Tools list). Treat as "definitely unavailable, 0 tools" so
			// the executor's pre-LLM fail-fast triggers with a precise
			// diagnostic — the matching reachability probe (which queries the
			// proxy's IHealthTracker) will then surface the underlying cause
			// in the rendered error message. Returning null here would let the
			// step proceed to the LLM with no tools available, which would
			// silently hallucinate.
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogToolProbeFailed(mcpName, elapsedMs, ex.Message);
			return 0;
		}
	}

	/// <summary>
	/// Per-MCP timeout used by <see cref="ProbeEndpointReachabilityAsync"/>. Bounded
	/// small because the probe runs on the error path after the tool-count probe has
	/// already returned 0 — keeping it tight avoids stacking diagnostic latency on top
	/// of an already-failed step start. Tunable via
	/// <see cref="McpServerOptions.EndpointReachabilityProbeTimeoutSeconds"/>.
	/// </summary>
	private TimeSpan EndpointReachabilityTimeout =>
		TimeSpan.FromSeconds(Math.Max(1, _mcpServerOptions.EndpointReachabilityProbeTimeoutSeconds));

	/// <inheritdoc/>
	/// <remarks>
	/// Implementation looks each name up in the in-memory <c>_globalMcpList</c> built
	/// from <c>orchestra.mcp.json</c> and dispatches on the original Mcp type:
	/// <see cref="LocalMcp"/> → <see cref="McpEndpointReachabilityStatus.LocalStdio"/>
	/// (no TCP probe possible without spawning the process); <see cref="RemoteMcp"/>
	/// → TCP-connect to the parsed <c>host:port</c> of <see cref="RemoteMcp.Endpoint"/>
	/// bounded by <see cref="EndpointReachabilityTimeout"/>; unknown names →
	/// <see cref="McpEndpointReachabilityStatus.Unknown"/>.
	/// <para>
	/// Critically, the probe targets the <em>upstream</em> endpoint (the one configured
	/// in orchestra.mcp.json, e.g. <c>http://localhost:5113/mcp/...</c>) — not the
	/// Orchestra-hosted proxy at <c>_proxyBaseUrl</c>. Probing the proxy would always
	/// report "reachable" because Orchestra's own process is up by definition; what we
	/// actually want to know is whether the backend the proxy was configured to talk to
	/// is alive.
	/// </para>
	/// </remarks>
	public async Task<IReadOnlyDictionary<string, McpEndpointReachability>> ProbeEndpointReachabilityAsync(
		IEnumerable<string> mcpNames,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(mcpNames);

		var requested = mcpNames
			.Where(n => !string.IsNullOrWhiteSpace(n))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		var result = new Dictionary<string, McpEndpointReachability>(
			requested.Length, StringComparer.OrdinalIgnoreCase);
		if (requested.Length == 0)
			return result;

		var probeTimeout = EndpointReachabilityTimeout;

		// Look up the proxy's health tracker once. When present, every probe
		// result is enriched with the last per-backend error the SDK recorded
		// (e.g. an auth failure). This is what turns a generic "0 tools" into
		// a specific cause like "AADSTS50105: …".
		var healthTracker = TryGetHealthTracker();
		ProxyHealthStatus? healthSnapshot = null;
		if (healthTracker is not null)
		{
			try
			{
				healthSnapshot = await healthTracker.GetHealthStatusAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// A failed health snapshot must not abort the reachability probe —
				// the snapshot is enrichment, not the primary signal. Swallow and
				// continue with a null snapshot so per-backend error fields stay null.
				LogToolProbeRegistrarFailed("<health-snapshot>", ex.Message);
			}
		}

		foreach (var name in requested)
		{
			var original = _globalMcpList.FirstOrDefault(m =>
				string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
			if (original is null)
			{
				result[name] = new McpEndpointReachability(McpEndpointReachabilityStatus.Unknown);
				continue;
			}

			McpEndpointReachability probe = original switch
			{
				LocalMcp => new McpEndpointReachability(McpEndpointReachabilityStatus.LocalStdio),
				RemoteMcp remote => await ProbeRemoteEndpointAsync(name, remote.Endpoint, probeTimeout, cancellationToken).ConfigureAwait(false),
				// Future Mcp subtype we don't yet know how to probe — surface as Unknown
				// so the error message can fall back to the generic multi-cause hint
				// rather than asserting a misleading "reachable" / "unreachable".
				_ => new McpEndpointReachability(McpEndpointReachabilityStatus.Unknown),
			};

			result[name] = EnrichWithBackendError(probe, name, healthSnapshot);
		}

		return result;
	}

	/// <summary>
	/// Adds <see cref="McpEndpointReachability.LastBackendError"/> and the matching
	/// timestamp from the proxy's health snapshot when one is available for
	/// <paramref name="mcpName"/>. Returns <paramref name="probe"/> unchanged when
	/// no snapshot exists, no entry exists for the name, or the entry has no
	/// recorded error.
	/// </summary>
	private static McpEndpointReachability EnrichWithBackendError(
		McpEndpointReachability probe,
		string mcpName,
		ProxyHealthStatus? healthSnapshot)
	{
		if (healthSnapshot is null)
			return probe;

		if (!healthSnapshot.Backends.TryGetValue(mcpName, out var backend) || backend is null)
			return probe;

		if (string.IsNullOrWhiteSpace(backend.LastError))
			return probe;

		// Pair the error string with whichever timestamp the SDK most recently
		// updated. Older SDKs may not populate LastFailedRequest, so fall back to
		// null rather than fabricating a "now" stamp.
		return probe with
		{
			LastBackendError = backend.LastError,
			LastBackendErrorAtUtc = backend.LastFailedRequest,
		};
	}

	/// <summary>
	/// TCP-connect probe against a remote MCP endpoint. Returns
	/// <see cref="McpEndpointReachabilityStatus.Reachable"/> when the TCP handshake
	/// completes within <paramref name="timeout"/>, <see cref="McpEndpointReachabilityStatus.Unreachable"/>
	/// otherwise. Outer cancellation is honored; per-probe timeouts and connect errors
	/// are caught and reported via the result's <c>FailureReason</c>.
	/// </summary>
	/// <remarks>
	/// Test-only: <c>TestableMcpManager</c> in <c>McpManagerTests</c> overrides this so
	/// unit tests can supply deterministic reachability without opening sockets.
	/// </remarks>
	protected virtual async Task<McpEndpointReachability> ProbeRemoteEndpointAsync(
		string mcpName,
		string endpoint,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		if (!TryParseEndpointHost(endpoint, out var host, out var port))
		{
			LogReachabilityProbeBadEndpoint(mcpName, endpoint);
			return new McpEndpointReachability(
				McpEndpointReachabilityStatus.Unknown,
				Endpoint: endpoint,
				FailureReason: "endpoint URL could not be parsed");
		}

		using var client = new TcpClient();
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		cts.CancelAfter(timeout);

		var startedAt = DateTimeOffset.UtcNow;
		try
		{
			await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogReachabilityProbeSucceeded(mcpName, host, port, elapsedMs);
			return new McpEndpointReachability(
				McpEndpointReachabilityStatus.Reachable,
				Endpoint: endpoint);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogReachabilityProbeTimedOut(mcpName, host, port, elapsedMs, (long)timeout.TotalMilliseconds);
			return new McpEndpointReachability(
				McpEndpointReachabilityStatus.Unreachable,
				Endpoint: endpoint,
				FailureReason: $"timed out after {(long)timeout.TotalMilliseconds}ms");
		}
		catch (SocketException ex)
		{
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogReachabilityProbeFailed(mcpName, host, port, elapsedMs, ex.SocketErrorCode.ToString(), ex.Message);
			return new McpEndpointReachability(
				McpEndpointReachabilityStatus.Unreachable,
				Endpoint: endpoint,
				FailureReason: TranslateSocketError(ex.SocketErrorCode));
		}
		catch (Exception ex)
		{
			var elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
			LogReachabilityProbeFailed(mcpName, host, port, elapsedMs, ex.GetType().Name, ex.Message);
			return new McpEndpointReachability(
				McpEndpointReachabilityStatus.Unreachable,
				Endpoint: endpoint,
				FailureReason: ex.Message);
		}
	}

	/// <summary>
	/// Parses an MCP endpoint URL into host and port. Accepts any absolute URI;
	/// returns the default port for the scheme when none is specified (80 for http,
	/// 443 for https). Returns <see langword="false"/> for malformed URLs.
	/// </summary>
	private static bool TryParseEndpointHost(string endpoint, out string host, out int port)
	{
		host = string.Empty;
		port = 0;
		if (string.IsNullOrWhiteSpace(endpoint))
			return false;
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
			return false;
		if (string.IsNullOrEmpty(uri.Host))
			return false;
		host = uri.Host;
		port = uri.Port > 0 ? uri.Port : uri.Scheme switch
		{
			"https" => 443,
			"http" => 80,
			_ => 0,
		};
		return port > 0;
	}

	/// <summary>
	/// Maps a <see cref="SocketError"/> to a short human-readable description for the
	/// failure reason surfaced on the error message. We avoid the raw Windows error
	/// text because it varies by locale and is more verbose than necessary.
	/// </summary>
	private static string TranslateSocketError(SocketError error) => error switch
	{
		SocketError.ConnectionRefused => "connection refused",
		SocketError.HostNotFound => "host not found",
		SocketError.HostUnreachable => "host unreachable",
		SocketError.NetworkUnreachable => "network unreachable",
		SocketError.TimedOut => "TCP connect timed out",
		SocketError.TryAgain => "DNS resolution temporarily failed",
		_ => error.ToString(),
	};

	/// <summary>
	/// Resolves the per-server proxy registrar from the in-process proxy's service
	/// provider. Returns <see langword="null"/> when the proxy hasn't been started
	/// (no global MCPs configured), failed to start, or is configured with a routing
	/// mode that doesn't register a registrar — in any of those cases tool-count
	/// probing is silently disabled and callers fall back to the SDK's connection-level
	/// status only.
	/// </summary>
	private IPerServerProxyRegistrar? TryGetPerServerProxyRegistrar()
	{
		var app = _proxyApp;
		if (app is null)
			return null;

		try
		{
			return app.Services.GetService<IPerServerProxyRegistrar>();
		}
		catch (Exception ex)
		{
			LogToolProbeRegistrarFailed("<lookup>", ex.Message);
			return null;
		}
	}

	/// <summary>
	/// Resolves the in-process proxy's health tracker, which records per-backend
	/// connection state and the most recent error message. Returns
	/// <see langword="null"/> when the proxy hasn't been started or doesn't expose a
	/// tracker — callers must tolerate <c>null</c> and fall back to the legacy
	/// "0 tools / pending OAuth" generic diagnostic.
	/// </summary>
	/// <remarks>
	/// A real <see cref="HealthTracker"/> is registered during proxy startup because
	/// the SDK defaults to a no-op tracker. Deferred connection failures populate
	/// it with the underlying transport, authentication, or stdio stderr diagnostic.
	/// </remarks>
	private IHealthTracker? TryGetHealthTracker()
	{
		var app = _proxyApp;
		if (app is null)
			return null;

		try
		{
			return app.Services.GetService<IHealthTracker>();
		}
		catch (Exception ex)
		{
			LogToolProbeRegistrarFailed("<health-tracker-lookup>", ex.Message);
			return null;
		}
	}

	/// <summary>
	/// Returns <c>true</c> when the given endpoint URL targets this Orchestra host's own
	/// MCP surface — either the data plane directly or the per-MCP proxy route that
	/// global MCPs are rewritten to in <see cref="Resolve(Engine.Mcp[], ParentExecutionAnnotation?)"/>.
	/// </summary>
	private bool IsOrchestraOwnedEndpoint(string? endpoint)
	{
		if (string.IsNullOrWhiteSpace(endpoint))
		{
			return false;
		}

		// Direct data-plane endpoint (handles inline orchestration MCPs that target /mcp/data).
		if (TargetsOrchestraDataPlane(new RemoteMcp { Name = "_", Type = McpType.Remote, Endpoint = endpoint!, Headers = [] }))
		{
			return true;
		}

		// Global-MCP proxy rewrites point at the local proxy base URL; those proxies forward
		// to the underlying server, which may itself be the Orchestra data plane.
		if (_proxyBaseUrl is not null
			&& endpoint!.StartsWith(_proxyBaseUrl, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return false;
	}

	/// <summary>
	/// Returns <c>true</c> when the given MCP is a <see cref="RemoteMcp"/> whose endpoint
	/// targets this host's configured data-plane route (default <c>/mcp/data</c>). The
	/// match compares the URL path component (case-insensitive) so it tolerates port
	/// numbers, schemes, and trailing slashes.
	/// </summary>
	private bool TargetsOrchestraDataPlane(Engine.Mcp? mcp)
	{
		if (mcp is not RemoteMcp remote || string.IsNullOrEmpty(remote.Endpoint))
			return false;

		var configuredRoute = (_mcpServerOptions.DataPlaneRoute ?? string.Empty).TrimEnd('/');
		if (configuredRoute.Length == 0)
			return false;

		// Try parsing as an absolute URI so we can match on the path component without
		// being fooled by scheme/host/port/query differences.
		if (Uri.TryCreate(remote.Endpoint, UriKind.Absolute, out var uri))
		{
			var path = uri.AbsolutePath.TrimEnd('/');
			return path.Equals(configuredRoute, StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith(configuredRoute, StringComparison.OrdinalIgnoreCase);
		}

		// Fallback: substring match for unparseable endpoints (e.g., still-templated values).
		return remote.Endpoint.Contains(configuredRoute, StringComparison.OrdinalIgnoreCase);
	}

	protected virtual async Task StartProxyAsync(Engine.Mcp[] globalMcps, CancellationToken cancellationToken)
	{
		var builder = WebApplication.CreateSlimBuilder();

		// Suppress Kestrel and hosting logs for the internal proxy
		builder.Logging.SetMinimumLevel(LogLevel.Warning);

		// Bind ONLY to our chosen port. UseUrls() replaces any addresses inherited
		// from the parent process (ASPNETCORE_URLS env var, launchSettings.json, etc.)
		// so Kestrel won't warn about "Overriding address(es)".
		builder.WebHost.UseUrls($"http://127.0.0.1:{_proxyPort}");

		// Configure the MCP proxy with per-server routing.
		// Each global MCP gets its own isolated route: /mcp/{serverName}.
		// The SDK's eager initializer logs connection failures and continues. Register
		// deferred backends so ValidateBackendsAsync can explicitly connect them here,
		// with per-backend deadlines and fail-fast errors, before the proxy is ready.
		builder.Services.AddSingleton<IHealthTracker, HealthTracker>();
		builder.Services.AddMcpProxy(proxy =>
		{
			proxy.WithServerInfo(
				"Orchestra MCP Proxy",
				"1.0.0",
				"Shared MCP proxy managed by Orchestra Host.");

			proxy.WithRouting(RoutingMode.PerServer, "/mcp");

			foreach (var mcp in globalMcps)
			{
				switch (mcp)
				{
					case LocalMcp local:
						var stdioBuilder = proxy.AddStdioServer(mcp.Name, local.Command, local.Arguments)
							.WithTitle(mcp.Name)
							.WithDeferConnection();
						// McpProxy.Sdk 1.19's IServerBuilder.WithEnvironment(Dictionary<string,string>)
						// forwards env vars to the spawned MCP stdio process; mirrors the new
						// LocalMcp.Environment Orchestra schema field. Skip when no env was
						// configured so the inherited host environment remains the default
						// (matches the pre-1.0 behaviour for unchanged orchestrations).
						if (local.Environment is { Count: > 0 } envEntries)
						{
							stdioBuilder.WithEnvironment(envEntries.ToDictionary(
								kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
						}
						stdioBuilder.Build();
						break;

					case RemoteMcp remote:
						EntraMcpAuth.ValidateManagedConnection(remote);
						var serverBuilder = proxy.AddHttpServer(mcp.Name, TransportEndpoint(remote))
							.WithTitle(mcp.Name)
							.WithDeferConnection();
						if (remote.Auth is {} auth)
						{
							var credential = _credentials.OpenForProxy(remote, _inbox);
							serverBuilder.WithBackendAuth(BackendAuthType.AzureDefaultCredential, ad =>
							{
								ad.TokenCredential = credential;
								ad.Scopes = auth.Scopes;
							});
						}
						if (remote.AllowedTools is {} tools)
						{
							var allowed = tools.ToHashSet(StringComparer.Ordinal);
							serverBuilder.AllowTools(tools).OnPreInvoke(ctx =>
							{
								if (!allowed.Contains(ctx.ToolName)) throw new McpException($"Tool is not permitted on MCP '{remote.Name}'.");
							});
						}
						if (remote.Headers.Count > 0)
						{
							serverBuilder.WithHeaders(remote.Headers.ToDictionary(
								h => h.Key, h => h.Value));
						}
						serverBuilder.Build();
						break;
				}
			}
		});

		// Register the unified MCP server with SDK proxy handlers.
		// In SDK 1.14.0+, WithSdkProxyHandlers() is route-aware: on per-server
		// routes it delegates to SingleServerProxy for tool isolation.
		var mcpBuilder = builder.Services
			.AddMcpServer()
			.WithHttpTransport()
			.WithSdkProxyHandlers();
		if (_inbox is not null && globalMcps.OfType<RemoteMcp>().Any(m => m.Auth?.ApprovalInbox == true))
			mcpBuilder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, ct) =>
			{
				using var operation = _inbox.EnterTool(request.Params?.Name);
				return await next(request, ct);
			}));

		_proxyApp = builder.Build();
		GuardReviewedRoutes(_proxyApp, globalMcps);
		// The SDK's default AllowList compares names case-insensitively. MCP tools and our invoke gate are exact-case.
		var config = _proxyApp.Services.GetRequiredService<ProxyConfiguration>();
		foreach (var remote in globalMcps.OfType<RemoteMcp>().Where(r => r.AllowedTools is not null))
			config.Mcp[remote.Name].Tools.Filter.CaseInsensitive = false;

		// Register deferred backends and configure SingleServerProxy hook pipelines.
		await _proxyApp.InitializeMcpProxyAsync(cancellationToken);
		await ValidateBackendsAsync(_proxyApp, globalMcps, cancellationToken);

		// Map unified endpoint (all tools aggregated) and per-server endpoints
		// (isolated tools per backend, both MCP Streamable HTTP and REST sub-routes).
		_proxyApp.MapMcp("/mcp");
		_proxyApp.MapPerServerMcpEndpoints();

		// Start the host (non-blocking)
		await _proxyApp.StartAsync(cancellationToken);

		LogProxyReady(_proxyPort);
	}

	// The transport destination is never selected by a workflow or an inbox response.
	internal virtual string TransportEndpoint(RemoteMcp definition) => definition.Endpoint;

	private async Task ValidateBackendsAsync(
		WebApplication app,
		Engine.Mcp[] globalMcps,
		CancellationToken cancellationToken)
	{
		var clients = app.Services.GetRequiredService<McpClientManager>();
		var registrar = app.Services.GetRequiredService<IPerServerProxyRegistrar>();
		var timeoutSeconds = Math.Max(1, _mcpServerOptions.BackendStartupTimeoutSeconds);
		var inboxConfigured = globalMcps.Any(m => m is RemoteMcp { Auth.ApprovalInbox: true });

		// Connect serially so local package launchers do not race one another during
		// startup, and stop immediately on the first failure. Services are already ready.
		foreach (var mcp in globalMcps)
		{
			if (mcp is RemoteMcp { Auth: not null } && !ProbeDelegatedAtStartup) continue;
			// A local helper can open its own login as soon as it starts, even on tools/list.
			// In an inbox workspace, don't launch unrelated helpers just to open the Portal.
			if (mcp is LocalMcp local && (local.ConnectOnFirstUse ?? inboxConfigured)) continue;
			var target = mcp is RemoteMcp remote ? remote.Endpoint : ((LocalMcp)mcp).Command;
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
			LogBackendValidationStarting(mcp.Name, target, timeoutSeconds);

			try
			{
				if (mcp is RemoteMcp { Headers.Count: > 0 } withHeaders)
					await ConnectWithHeadersAsync(app.Services, clients, withHeaders, timeout.Token);
				if (!await clients.EnsureDeferredClientConnectedAsync(mcp.Name, timeout.Token))
					throw new InvalidOperationException("The backend did not establish an MCP session.");

				// A proxy may accept initialize while its own backend/authentication is
				// deferred. Discover tools now to validate that extra hop before any run.
				int? toolCount = null;
				try
				{
					var tools = await registrar.GetProxy(mcp.Name).ListToolsAsync(timeout.Token);
					toolCount = tools.Tools.Count;
				}
				catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.MethodNotFound)
				{
					// MCP permits resource/prompt-only servers without a tools/list method.
					// Their successful handshake is sufficient for startup validation.
				}

				timeout.Token.ThrowIfCancellationRequested();
				LogBackendValidated(mcp.Name, toolCount);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
			{
				throw new McpInitializationException(mcp.Name, target, new TimeoutException(
					$"Connection and discovery timed out after {timeoutSeconds}s " +
					"(mcpServer.backendStartupTimeoutSeconds).", ex));
			}
			catch (Exception ex)
			{
				throw new McpInitializationException(mcp.Name, target, ex);
			}
		}
	}

	private static int GetAvailablePort()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}

	public async Task StopAsync(CancellationToken cancellationToken = default)
	{
		if (_stopped)
			return;

		_stopped = true;

		await StopProxyAsync(cancellationToken);
		LogProxyStopped();
	}

	private async Task StopProxyAsync(CancellationToken cancellationToken)
	{
		var app = _proxyApp;
		_proxyApp = null;
		_proxyBaseUrl = null;
		if (app is null)
			return;

		try
		{
			await app.StopAsync(cancellationToken);
		}
		catch (Exception ex)
		{
			LogProxyStopError(ex.Message);
		}
		finally
		{
			// Dispose even if stop failed or was cancelled. Losing the app reference
			// without disposal can orphan stdio children and retain package file locks.
			try
			{
				await app.DisposeAsync();
			}
			catch (Exception ex)
			{
				LogProxyStopError(ex.Message);
			}
		}
	}

	public async ValueTask DisposeAsync()
	{
		await StopAsync();
	}

	#region Source-Generated Logging

	[LoggerMessage(
		EventId = 1,
		Level = LogLevel.Information,
		Message = "No global MCPs configured. MCP proxy will not be started.")]
	private partial void LogNoGlobalMcps();

	[LoggerMessage(
		EventId = 2,
		Level = LogLevel.Information,
		Message = "MCP proxy started on port {Port} with {Count} validated global MCP(s): [{McpNames}].")]
	private partial void LogProxyStarted(int port, int count, string mcpNames);

	[LoggerMessage(
		EventId = 3,
		Level = LogLevel.Information,
		Message = "MCP proxy is ready on port {Port}.")]
	private partial void LogProxyReady(int port);

	[LoggerMessage(Level = LogLevel.Error, Message = "MCP startup validation failed. Orchestra startup is aborted.")]
	private partial void LogProxyStartFailed(Exception ex);

	[LoggerMessage(
		EventId = 6,
		Level = LogLevel.Warning,
		Message = "Error stopping MCP proxy: {Error}")]
	private partial void LogProxyStopError(string error);

	[LoggerMessage(
		EventId = 7,
		Level = LogLevel.Information,
		Message = "MCP proxy stopped.")]
	private partial void LogProxyStopped();

	[LoggerMessage(
		EventId = 8,
		Level = LogLevel.Information,
		Message = "Applied default Orchestra data-plane MCP timeout {DefaultTimeoutSeconds}s to MCP entry '{McpName}' (no timeoutSeconds set on the orchestration's mcps[] entry).")]
	private partial void LogAppliedDataPlaneDefaultTimeout(string mcpName, int defaultTimeoutSeconds);

	[LoggerMessage(
		EventId = 9,
		Level = LogLevel.Information,
		Message = "Applied effectively-infinite transport timeout to Orchestra data-plane MCP entry '{McpName}' (mcpServer.defaultOrchestraInvokeTimeoutSeconds is 0, so no client-side transport timeout applies; server-side engine deadlines remain authoritative).")]
	private partial void LogAppliedDataPlaneInfiniteTimeout(string mcpName);

	[LoggerMessage(
		EventId = 10,
		Level = LogLevel.Information,
		Message = "Applied catch-all MCP tool-call timeout {DefaultTimeoutSeconds}s to MCP entry '{McpName}' (no timeoutSeconds set on the orchestration's mcps[] entry; using configured mcpServer.defaultMcpToolCallTimeoutSeconds).")]
	private partial void LogAppliedCatchAllDefaultTimeout(string mcpName, int defaultTimeoutSeconds);

	[LoggerMessage(
		EventId = 11,
		Level = LogLevel.Information,
		Message = "Applied effectively-infinite catch-all transport timeout to MCP entry '{McpName}' (mcpServer.defaultMcpToolCallTimeoutSeconds is 0, so no client-side transport timeout applies; orchestration and server-side deadlines remain authoritative).")]
	private partial void LogAppliedCatchAllInfiniteTimeout(string mcpName);

	// ── Tool-discovery probe (Connected ≠ tools/list returned tools) ──
	//
	// Used by GetGlobalMcpToolCountsAsync to detect the "MCP connected but no tools"
	// race that the Copilot SDK's SessionMcpServersLoadedEvent cannot surface (the SDK
	// only carries Name/Status/Source/Error — no tool count). Logging at Debug for the
	// happy path keeps default-verbosity logs quiet; the failure paths log at Warning
	// so operators see them when triaging a step that ran without the tools it asked for.

	[LoggerMessage(
		EventId = 12,
		Level = LogLevel.Debug,
		Message = "MCP tool-discovery probe succeeded for '{McpName}': {ToolCount} tool(s) in {ElapsedMs}ms.")]
	private partial void LogToolProbeSucceeded(string mcpName, int toolCount, long elapsedMs);

	[LoggerMessage(
		EventId = 13,
		Level = LogLevel.Warning,
		Message = "MCP tool-discovery probe TIMED OUT for '{McpName}' after {ElapsedMs}ms (timeout={TimeoutMs}ms). The step will treat the tool count as unknown and rely on SDK status only.")]
	private partial void LogToolProbeTimedOut(string mcpName, long elapsedMs, long timeoutMs);

	[LoggerMessage(
		EventId = 14,
		Level = LogLevel.Warning,
		Message = "MCP tool-discovery probe FAILED for '{McpName}' after {ElapsedMs}ms: {Error}. The backend is unavailable (0 tools).")]
	private partial void LogToolProbeFailed(string mcpName, long elapsedMs, string error);

	[LoggerMessage(
		EventId = 15,
		Level = LogLevel.Debug,
		Message = "MCP tool-discovery probe skipped for '{McpName}': the in-process proxy has no IPerServerProxyRegistrar (proxy not running, or routing mode is not PerServer).")]
	private partial void LogToolProbeNoRegistrar(string mcpName);

	[LoggerMessage(
		EventId = 16,
		Level = LogLevel.Debug,
		Message = "MCP tool-discovery probe skipped for '{McpName}': the registrar returned no SingleServerProxy for that name (the MCP may not be globally registered).")]
	private partial void LogToolProbeProxyMissing(string mcpName);

	[LoggerMessage(
		EventId = 17,
		Level = LogLevel.Warning,
		Message = "MCP tool-discovery probe could not resolve registrar for '{McpName}': {Error}.")]
	private partial void LogToolProbeRegistrarFailed(string mcpName, string error);

	[LoggerMessage(
		EventId = 18,
		Level = LogLevel.Debug,
		Message = "MCP endpoint reachability probe succeeded: '{McpName}' at {Host}:{Port} ({ElapsedMs} ms).")]
	private partial void LogReachabilityProbeSucceeded(string mcpName, string host, int port, long elapsedMs);

	[LoggerMessage(
		EventId = 19,
		Level = LogLevel.Warning,
		Message = "MCP endpoint reachability probe TIMED OUT: '{McpName}' at {Host}:{Port} after {ElapsedMs} ms (limit {TimeoutMs} ms).")]
	private partial void LogReachabilityProbeTimedOut(string mcpName, string host, int port, long elapsedMs, long timeoutMs);

	[LoggerMessage(
		EventId = 20,
		Level = LogLevel.Warning,
		Message = "MCP endpoint reachability probe FAILED: '{McpName}' at {Host}:{Port} after {ElapsedMs} ms ({ErrorCode}): {Error}.")]
	private partial void LogReachabilityProbeFailed(string mcpName, string host, int port, long elapsedMs, string errorCode, string error);

	[LoggerMessage(
		EventId = 21,
		Level = LogLevel.Warning,
		Message = "MCP endpoint reachability probe skipped for '{McpName}': the configured endpoint '{Endpoint}' could not be parsed as an absolute URL.")]
	private partial void LogReachabilityProbeBadEndpoint(string mcpName, string endpoint);

	[LoggerMessage(
		EventId = 22,
		Level = LogLevel.Information,
		Message = "Validating MCP backend '{McpName}' at {Target} (startup timeout: {TimeoutSeconds}s).")]
	private partial void LogBackendValidationStarting(string mcpName, string target, int timeoutSeconds);

	[LoggerMessage(
		EventId = 23,
		Level = LogLevel.Information,
		Message = "MCP backend '{McpName}' passed startup validation ({ToolCount} tools).")]
	private partial void LogBackendValidated(string mcpName, int? toolCount);

	#endregion
}
