using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

public partial class McpManager
{
	private const string LeaseHeader = "X-Orchestra-Mcp-Lease";
	private readonly CancellationTokenSource _admissionsStop = new();
	private readonly ConcurrentDictionary<string, InboxAccess> _leases = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, string> _backendAccounts = new(StringComparer.OrdinalIgnoreCase);
	private Engine.Mcp Definition(Engine.Mcp requested) => _globalMcpList.FirstOrDefault(g => g.Name.Equals(requested.Name, StringComparison.OrdinalIgnoreCase)) ?? requested;
	public bool RequiresToolIsolation(IReadOnlyList<Engine.Mcp> requested) => requested.Any(m => Definition(m) is RemoteMcp { Auth.ApprovalInbox: true });

	public async Task<McpStepLease?> AdmitAsync(McpStepRequester requester, IReadOnlyList<Engine.Mcp> requested, CancellationToken token)
	{
		var definitions = requested.DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
			.Select(Definition).ToArray();
		var isolated = definitions.Any(m => m is RemoteMcp { Auth.ApprovalInbox: true });
		// A sibling's discovery can start an external program with its own sign-in. Complete
		// managed admissions first, regardless of the order in the workflow/subagents.
		var required = isolated ? definitions.OrderByDescending(m => m is RemoteMcp { Auth.ApprovalInbox: true }).ToArray()
			: definitions.Where(m => m is RemoteMcp { Auth: not null }).ToArray();
		if (required.Length == 0) return null;
		if (required.FirstOrDefault(m => !_globalMcpNames.Contains(m.Name)) is { } missing)
			throw new McpAdmissionException($"MCP '{missing.Name}' must be a registered host connection for this step.");
		var counts = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
		var tools = new List<string>();
		var tickets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _admissionsStop.Token);
		var active = lifetime.Token;
		try
		{
			foreach (var server in required)
			{
				string[] names;
				if (server is RemoteMcp { Auth.ApprovalInbox: true } reviewed)
				{
					var admission = await AuthorizeConnectionAsync(requester, reviewed, active);
					names = admission.Tools;
					var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
					_leases[ticket] = admission;
					tickets.Add(server.Name, ticket);
				}
				else names = await DiscoverRequiredAsync(server.Name, active);
				counts.Add(server.Name, names.Length);
				tools.AddRange(names.Select(n => $"mcp:{server.Name}-{n}"));
			}
			// A later approval or sibling discovery may have outlived an earlier grant.
			foreach (var server in required.OfType<RemoteMcp>().Where(s => s.Auth?.ApprovalInbox == true))
			{
				active.ThrowIfCancellationRequested();
				if (!await _inbox!.IsValidAsync(_leases[tickets[server.Name]], server)) throw new AuthFailure("AdmissionChanged");
			}
			active.ThrowIfCancellationRequested();
			return new McpStepLease(counts, isolated ? [.. tools] : null, route =>
			{
				if (!tickets.TryGetValue(route.Name, out var ticket)) return route;
				if (active.IsCancellationRequested || !_leases.TryGetValue(ticket, out var lease)) throw new AuthFailure("AdmissionChanged");
				if (route is not RemoteMcp remote || !string.Equals(remote.Endpoint, $"{_proxyBaseUrl}/{lease.Request.Server}", StringComparison.OrdinalIgnoreCase))
					throw new McpAdmissionException("Cannot bind an admission to a foreign MCP endpoint.");
				return new RemoteMcp { Name = remote.Name, Type = McpType.Remote, Endpoint = remote.Endpoint,
					Headers = new(remote.Headers) { [LeaseHeader] = ticket }, Timeout = remote.Timeout };
			}, Release, () => tickets.Values.Select(t => _leases.GetValueOrDefault(t)?.Failure).FirstOrDefault(f => f is not null));
		}
		catch { Release(); throw; }
		void Release()
		{
			foreach (var t in tickets.Values) _leases.TryRemove(t, out _);
			try { lifetime.Cancel(); }
			finally { lifetime.Dispose(); }
		}
	}
	private async Task<InboxAccess> AuthorizeConnectionAsync(McpStepRequester requester, RemoteMcp server, CancellationToken token)
	{
		if (_inbox is null) throw new McpAdmissionException("The authentication inbox is unavailable on this host.");
		var access = await _inbox.AuthorizeAsync(requester, server, ct => DiscoverRequiredAsync(server.Name, ct), token,
			account => _backendAccounts.GetOrAdd(server.Name, account) == account);
		// Both step and poll own a cancellation source. This also retires a late admission racing disposal.
		token.Register(static value => ((InboxAccess)value!).Dispose(), access);
		token.ThrowIfCancellationRequested();
		return access;
	}

	private async Task<string[]> DiscoverRequiredAsync(string name, CancellationToken token)
	{
		// One bounded retry for transport / discovery, never for a credential rejection. No agent is started on unknown.
		for (var attempt = 0; ; attempt++)
		{
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
			deadline.CancelAfter(ToolProbeTimeout);
			try
			{
				var names = await ListAdmissionToolsAsync(name, deadline.Token).WaitAsync(deadline.Token);
				if (names.Length == 0) throw new McpAdmissionException($"Required MCP '{name}' returned no tools.");
				return names;
			}
			catch (Exception) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); throw; }
			catch (Exception ex) when (AuthFailure.IsIdentityFailure(ex)) { throw AuthFailure.From(ex); }
			catch (Exception ex) when (attempt == 0 && ex is not McpAdmissionException) { }
			catch (Exception ex) when (ex is not McpAdmissionException) { throw new McpAdmissionException($"Tool discovery for required MCP '{name}' failed after two attempts. No agent was started."); }
		}
	}

	protected virtual async Task<string[]> ListAdmissionToolsAsync(string name, CancellationToken token)
	{
		var proxy = TryGetPerServerProxyRegistrar()?.GetProxy(name) ?? throw new InvalidOperationException("MCP proxy unavailable.");
		var list = await proxy.ListToolsAsync(token);
		return list.Tools.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
	}
	internal Task<string[]> ListForOperatorAsync(string name, CancellationToken token) => DiscoverRequiredAsync(name, token);

	private void GuardReviewedRoutes(WebApplication app, Engine.Mcp[] servers)
	{
		var reviewed = servers.OfType<RemoteMcp>().Where(s => s.Auth?.ApprovalInbox == true).ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
		if (reviewed.Count == 0) return;
		// Only named MCP transports are exposed in this mode. Aggregate / REST aliases must not sidestep admission.
		var routes = servers.ToDictionary(s => $"/mcp/{s.Name}", s => s.Name, StringComparer.OrdinalIgnoreCase);
		app.Use(async (http, next) =>
		{
			if (http.Request.Path == WatcherCallPath)
			{
				await HandleWatcherCallAsync(http);
				return;
			}
			if (!routes.TryGetValue(http.Request.Path.Value ?? "", out var name))
			{
				// Preserve SDK REST subroutes on unreviewed connections. Do not mount alternate routes to reviewed credentials.
				if (routes.Any(r => !reviewed.ContainsKey(r.Value) && http.Request.Path.StartsWithSegments(r.Key, StringComparison.OrdinalIgnoreCase)))
				{ await next(); return; }
				http.Response.StatusCode = 404; return;
			}
			if (reviewed.TryGetValue(name, out var server))
			{
				var key = http.Request.Headers[LeaseHeader].ToString();
				if (_inbox is null || !_leases.TryGetValue(key, out var lease) || lease.Request.Server != name || !await _inbox.IsValidAsync(lease, server))
				{ http.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
				http.Request.Headers.Remove(LeaseHeader);
				using var scope = _inbox.Enter(lease);
				await next(); return;
			}
			await next();
		});
	}
}
