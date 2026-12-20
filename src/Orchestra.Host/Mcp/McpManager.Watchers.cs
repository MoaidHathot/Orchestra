using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Orchestra.Engine;
using Orchestra.Watchers.Config;
using Orchestra.Watchers.Models;
using Orchestra.Watchers.Runtime;

namespace Orchestra.Host.Mcp;

public partial class McpManager : IWatcherMcpBroker
{
	private const string WatcherCallPath = "/watcher-mcp/call";
	private const string WatcherKeyHeader = "X-Orchestra-Watcher-Key";
	private readonly ConcurrentDictionary<string, WatcherPoll> _watcherPolls = new(StringComparer.Ordinal);
	private sealed record WatcherPoll(RemoteMcp Server, CancellationToken Lifetime, Lazy<Task<InboxAccess>> Admission);

	[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
	private sealed record WatcherCall(string Name, Dictionary<string, JsonElement>? Arguments);

	WatcherMcpChannel IWatcherMcpBroker.Open(WatcherEntry entry, CancellationToken lifetime)
	{
		lifetime.ThrowIfCancellationRequested();
		var name = entry.FetchBase.ManagedMcp;
		if (!IsRunning || _inbox is null || _globalMcpList.FirstOrDefault(m => m.Name == name) is not RemoteMcp { Auth.ApprovalInbox: true } server)
			throw new McpAdmissionException($"Watcher '{entry.Name}' requires a running, inbox-enrolled MCP named '{name}'.");
		var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
		var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _admissionsStop.Token);
		var token = stop.Token;
		// A library fetch has no immutable fingerprint of its script and imports. As for unversioned
		// workflows, allow-once and auto-approve are available but no persistent per-script rule.
		var requester = new McpStepRequester($"Watcher: {entry.Name}", "1", Guid.NewGuid().ToString("N"), "fetch", "watcher",
			"Use the managed connection declared by this watcher for one poll.",
			entry.BaseDirectory is null ? null : Path.Combine(entry.BaseDirectory, WatcherConfigLoader.FileName), null);
		_watcherPolls[key] = new(server, token, new(() => AuthorizeConnectionAsync(requester, server, token)));
		return new(name!, new Uri($"http://127.0.0.1:{_proxyPort}{WatcherCallPath}"), key, () =>
		{
			_watcherPolls.TryRemove(key, out _);
			try { stop.Cancel(); }
			finally { stop.Dispose(); }
		});
	}

	// This handler exists only on the private loopback MCP listener. Neither the child nor a
	// Portal request can choose a server, identity, scope, URL, or requester at call time.
	private async Task HandleWatcherCallAsync(HttpContext http)
	{
		http.Response.Headers.CacheControl = "no-store";
		var key = http.Request.Headers[WatcherKeyHeader].ToString();
		if (!HttpMethods.IsPost(http.Request.Method) || http.Request.Headers.ContainsKey("Origin") ||
			http.Request.Host != new HostString("127.0.0.1", _proxyPort) || http.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
			key.Length != 64 || !_watcherPolls.TryGetValue(key, out var poll) || poll.Lifetime.IsCancellationRequested)
		{
			http.Response.StatusCode = StatusCodes.Status403Forbidden; return;
		}
		if (!http.Request.HasJsonContentType() || http.Request.ContentLength is not (> 0 and <= 1_048_576))
		{
			http.Response.StatusCode = StatusCodes.Status400BadRequest; return;
		}
		using var call = CancellationTokenSource.CreateLinkedTokenSource(poll.Lifetime, http.RequestAborted);
		var token = call.Token;
		WatcherCall? request;
		try { request = await http.Request.ReadFromJsonAsync<WatcherCall>(token); }
		catch (JsonException) { http.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
		if (request?.Name is null || !poll.Server.AllowedTools!.Contains(request.Name, StringComparer.Ordinal))
		{
			http.Response.StatusCode = StatusCodes.Status403Forbidden; return;
		}
		CallToolResult result;
		try
		{
			token.ThrowIfCancellationRequested();
			var access = await poll.Admission.Value.WaitAsync(token);
			if (!await _inbox!.IsValidAsync(access, poll.Server)) throw new AuthFailure("AdmissionChanged");
			using var scope = _inbox.Enter(access);
			using var tool = _inbox.EnterTool(request.Name);
			var proxy = TryGetPerServerProxyRegistrar()!.GetProxy(poll.Server.Name);
			result = await proxy.CallToolAsync(new() { Name = request.Name, Arguments = request.Arguments }, token);
			token.ThrowIfCancellationRequested();
			if (!await _inbox.IsValidAsync(access, poll.Server)) throw new AuthFailure("AdmissionChanged");
		}
		catch (McpAdmissionException) { http.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
		catch (OperationCanceledException) { http.Response.StatusCode = StatusCodes.Status408RequestTimeout; return; }
		catch (Exception ex)
		{
			// Provider errors can contain mail contents or auth details. Log only the classification.
			LogWatcherToolFailed(_logger, poll.Server.Name, request.Name, ex.GetType().Name);
			http.Response.StatusCode = StatusCodes.Status502BadGateway; return;
		}
		await http.Response.WriteAsJsonAsync(result, McpJsonUtilities.DefaultOptions, token);
	}

	[LoggerMessage(6904, LogLevel.Warning, "Watcher tool call to {McpServer}/{Tool} failed ({ErrorType}).")]
	private static partial void LogWatcherToolFailed(ILogger logger, string mcpServer, string tool, string errorType);
}
