using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;
using Orchestra.Engine;
using Orchestra.Host.Hosting;
using ReviewerInbox = Mofta7.Inbox.AuthenticationInbox;

namespace Orchestra.Host.Mcp;

public sealed record InboxSnapshot(IReadOnlyList<InboxRequest> Pending, IReadOnlyList<InboxAudit> History, IReadOnlyList<InboxRule> Rules)
{
	public bool AutoApprove { get; init; }
	public IReadOnlyList<string> ConnectionsOutsideInbox { get; init; } = [];
}
public sealed record InboxNotice(long Sequence, string State);
internal sealed record InboxRunWait(string RunId, string Step, string Server, string State);
internal sealed record InboxAttention(string Instance, InboxRunWait[] Waits, InboxNotice[] Notices)
{
	public int PendingCount => Waits.Length;
}
public sealed record InboxAlert(string RequestId, string State, string Server, string Workflow, string RunId, string Step);

internal sealed class InboxAccess(AccessLease lease, string connection, CancellationTokenSource lifetime) : IDisposable
{
	internal AccessLease Lease { get; } = lease;
	internal InboxRequest Request { get; } = InboxMapping.Admission(lease);
	internal string Connection { get; } = connection;
	internal string? GrantId => Request.GrantRequestId;
	internal string[] Tools => Request.Tools;
	private string? _failure;
	public string? Failure => Volatile.Read(ref _failure);
	public bool Fail(string state) => Interlocked.CompareExchange(ref _failure, state, null) is null;
	internal bool Matches(RemoteMcp server) => server.Auth is { ApprovalInbox: true, Type: "entra" } && server.Headers.Count == 0 && server.AllowedTools is { } tools &&
		Connection == InboxMapping.Connection(server) && Lease.Context.Capabilities.SequenceEqual(tools.Order(StringComparer.Ordinal));
	public void Dispose() { Lease.Dispose(); lifetime.Dispose(); }
}

/// <summary>Local operator authentication, Portal projection, notifications and the host's MCP transport bridge.</summary>
public sealed partial class AuthenticationInbox : IDisposable
{
	public const string VerifierVariable = "ORCHESTRA_AUTH_INBOX_OPERATOR_SHA256";
	private readonly IInboxIdentity _identity;
	private readonly ILogger<AuthenticationInbox> _logger;
	private readonly byte[]? _verifier;
	internal LocalInboxSessions Sessions { get; } = new(TimeProvider.System);
	internal bool HasLocalLauncher { get; set; }
	private readonly string _root;
	private readonly Lock _lock = new();
	private readonly Dictionary<string, DateTimeOffset> _recentFailures = [];
	private readonly CancellationTokenSource _stop = new();
	private int _users;
	private bool _disposed;
	private InboxNotice _notice = new(0, "Idle");
	private readonly Queue<InboxNotice> _notices = [];
	private readonly TimeSpan _waitLimit;
	private readonly AsyncLocal<InboxAccess?> _caller = new();
	private readonly AsyncLocal<string?> _tool = new();
	private Workspace? _workspace;

	// Acquire the journal only when needed. One reviewer and gate per workspace; one sign-in flight per connection.
	private sealed class Workspace : INotificationSink, IDisposable
	{
		private readonly AuthenticationInbox _host;
		private readonly ApprovalGate _gate;
		private readonly Dictionary<string, AccessCoordinator> _coordinators = new(StringComparer.Ordinal);
		internal AuthenticationJournal Journal { get; }
		internal ReviewerInbox Inbox { get; }

		internal Workspace(AuthenticationInbox host)
		{
			_host = host;
			Journal = new(host._root);
			try
			{
				Inbox = new(new() { AllowAutoApproval = true }, Journal.Store, Journal, [this]);
				_gate = new(new()
				{
					Scope = InboxMapping.Scope,
					SelectLifetime = c => c.Revision is null ? RememberPolicy.Disabled : RememberPolicy.For(InboxMapping.RuleLifetime)
				}, Inbox, Journal.Store);
			}
			catch { Journal.Dispose(); throw; }
		}

		internal AccessCoordinator Coordinator(RemoteMcp server, string connection)
		{
			lock (_host._lock)
			{
				if (_coordinators.TryGetValue(connection, out var coordinator))
					return coordinator;
				var options = new CoordinationOptions
				{
					RequestTimeout = _host._waitLimit,
					InteractionTimeout = TimeSpan.FromMinutes(3),
					TrackSignInParticipants = true
				};
				TokenSource tokens;
				if (_host._identity is EntraMcpCredentials credentials)
					tokens = credentials.Tokens(server);
				else
				{
					var provider = new HostIdentity(_host._identity, server);
					tokens = new(provider);
					options = options with { VerifyAccount = provider.VerifyAsync };
				}
				return _coordinators[connection] = new(tokens, _gate, Inbox, Journal, options);
			}
		}

		public bool TryNotify(Mofta7.Inbox.InboxNotice notice)
		{
			var pending = Inbox.Pending.FirstOrDefault(p => p.Id == notice.Id);
			if (pending is null)
				return false;
			_host.Notify(InboxMapping.Pending(pending));
			return true;
		}

		public void Dispose() { Inbox.Dispose(); Journal.Dispose(); }
	}

	public AuthenticationInbox(OrchestrationHostOptions options, IInboxIdentity identity, ILogger<AuthenticationInbox> logger)
		: this(options.DataPath, identity, logger, Environment.GetEnvironmentVariable(VerifierVariable), TimeSpan.FromMinutes(10)) { }
	internal AuthenticationInbox(string root, IInboxIdentity identity, ILogger<AuthenticationInbox> logger, string? verifier, TimeSpan waitLimit)
	{
		_identity = identity;
		_logger = logger;
		_waitLimit = waitLimit;
		_verifier = verifier is { Length: 64 } && verifier.All(char.IsAsciiHexDigit) ? Convert.FromHexString(verifier) : null;
		_root = root;
	}
	internal bool Enabled => HasLocalLauncher || _verifier is not null;
	internal bool Verify(string key) => _verifier is not null && key.Length is >= 32 and <= 256 &&
		CryptographicOperations.FixedTimeEquals(_verifier, SHA256.HashData(Encoding.UTF8.GetBytes(key)));
	internal string? LegacyReviewer(string key) => Verify(key) ? "operator-key:" + Convert.ToHexStringLower(_verifier!)[..12] : null;
	internal event Action<InboxAlert>? Notification;
	internal string Instance { get; } = Guid.NewGuid().ToString("N");
	public InboxNotice LatestNotice { get { lock (_lock) return _notice; } }
	internal int PendingCount { get { lock (_lock) return _workspace?.Inbox.Pending.Count ?? 0; } }
	private IEnumerable<InboxRequest> WaitingRequests() => _workspace?.Inbox.Pending.Select(InboxMapping.Pending) ?? [];
	internal InboxAttention Attention(string? instance, long after)
	{
		lock (_lock)
			return new(Instance,
			WaitingRequests().Select(r => new InboxRunWait(r.Requester.RunId, r.Requester.Step, r.Server, r.State)).ToArray(),
			NoticesSince(instance, after));
	}
	internal InboxRequest[] PendingForRun(string runId)
	{
		lock (_lock)
			return WaitingRequests().Where(r => r.Requester.RunId == runId).ToArray();
	}
	internal InboxNotice[] NoticesSince(string? instance, long after)
	{
		lock (_lock)
			return instance == Instance ? _notices.Where(n => n.Sequence > after).ToArray() : _notices.TakeLast(1).ToArray();
	}
	public InboxSnapshot Snapshot(long before = long.MaxValue)
	{
		using var operation = BeginOperation(out var workspace);
		return new(workspace.Inbox.Pending.Select(InboxMapping.Pending).ToArray(), workspace.Journal.History(before, 50),
			workspace.Journal.Rules())
		{ AutoApprove = workspace.Inbox.AutoApprove };
	}
	internal void SetAutoApprove(bool enabled, string reviewer)
	{
		if (!Enabled)
			throw new AuthFailure("OperatorNotConfigured");
		using var operation = BeginOperation(out var workspace);
		workspace.Inbox.SetAutoApproveAsync(enabled, reviewer).AsTask().GetAwaiter().GetResult();
	}
	public bool Revoke(string id, string reviewer = "local-operator")
	{
		if (!Enabled)
			return false;
		using var operation = BeginOperation(out var workspace);
		return workspace.Journal.Revoke(id, reviewer);
	}

	internal async Task<InboxAccess> AuthorizeAsync(McpStepRequester requester, RemoteMcp server, Func<CancellationToken, Task<string[]>> discover,
		CancellationToken token, Func<string, bool>? pinAccount = null)
	{
		using var operation = BeginOperation(out var workspace);
		EntraMcpAuth.ValidateManagedConnection(server);
		var connection = InboxMapping.Connection(server);
		var validPurpose = !string.IsNullOrWhiteSpace(requester.Purpose) && requester.Purpose.Length <= 256 &&
			!requester.Purpose.Any(char.IsControl) && !requester.Purpose.Contains("{{", StringComparison.Ordinal);
		if (!Enabled || !validPurpose)
		{
			var failure = !Enabled ? new AuthFailure("OperatorNotConfigured", instruction: "Use a local Orchestra Portal to review managed MCP access.") : new AuthFailure("InvalidPurpose");
			var row = new InboxRequest(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, validPurpose ? requester : requester with { Purpose = "[invalid purpose]" },
				server.Name, server.Endpoint, server.Auth!.TenantId, server.Auth.ClientId, server.Auth.Scopes, server.AllowedTools!, failure.State);
			workspace.Journal.Append(row);
			NotifyFailure(connection, row);
			throw failure;
		}

		var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
		InboxAccess? access = null;
		try
		{
			var coordinator = workspace.Coordinator(server, connection);
			await workspace.Journal.ObserveAsync(() => coordinator.AuthorizeAsync(InboxMapping.Access(requester, server),
				async (lease, ct) =>
				{
					if (pinAccount?.Invoke(lease.Context.Account!.Id) == false)
						throw new AuthFailure("AccountChanged", instruction: "Restart the host to establish a new upstream MCP session after switching accounts.");
					access = new(lease, connection, lifetime);
					using var ambient = Enter(access);
					var actual = await discover(ct).ConfigureAwait(false);
					if (access.Tools.Except(actual, StringComparer.Ordinal).Any())
						throw new AuthFailure("DiscoveryFailed");
					if (access.Failure is { } failure)
						throw new AuthFailure(failure);
					if (!access.Matches(server))
						throw new AuthFailure("AdmissionChanged");
				}, lifetime.Token), row => NotifyFailure(connection, row)).ConfigureAwait(false);
			return access!;
		}
		catch
		{
			lifetime.Dispose();
			token.ThrowIfCancellationRequested();
			throw;
		}
	}

	internal bool IsValid(InboxAccess access, RemoteMcp server) => IsValidAsync(access, server).AsTask().GetAwaiter().GetResult();

	internal async ValueTask<bool> IsValidAsync(InboxAccess access, RemoteMcp server)
	{
		if (access.Lease.Lifetime.IsCancellationRequested || access.Failure is not null)
			return false;
		using var operation = BeginOperation(out _);
		try
		{
			if (access.Matches(server))
			{
				await access.Lease.EnsureActiveAsync().ConfigureAwait(false);
				return true;
			}
		}
		catch (OperationCanceledException) { return false; }
		catch (Mofta7Exception) { }
		if (access.Fail("AdmissionChanged"))
		{
			await access.Lease.ReportAsync(Guid.NewGuid(), AccessStage.Failed, error: AuthError.Revoked).ConfigureAwait(false);
			NotifyFailure(access.Connection, access.Request with { State = "AdmissionChanged" });
		}
		return false;
	}

	internal IDisposable Enter(InboxAccess access)
	{
		var previous = _caller.Value;
		_caller.Value = access;
		var tool = _tool.Value;
		_tool.Value = null;
		return new Scope(() => { _caller.Value = previous; _tool.Value = tool; });
	}
	internal IDisposable? EnterTool(string? name)
	{
		if (name is null || _caller.Value is not { } access)
			return null;
		if (!access.Lease.Context.Capabilities.Contains(name, StringComparer.Ordinal))
			throw new AuthFailure("CapabilityDenied");
		var previous = _tool.Value;
		_tool.Value = name;
		return new Scope(() => _tool.Value = previous);
	}
	private sealed class Scope(Action leave) : IDisposable { public void Dispose() => leave(); }

	internal async Task<AccessToken> BackendTokenAsync(RemoteMcp server, Func<string, CancellationToken, Task<AccessToken>> acquire, CancellationToken token)
	{
		using var operation = BeginOperation(out var workspace);
		if (_caller.Value is not { } access || !access.Matches(server))
			throw new AuthFailure("MissingAdmission");
		if (access.Failure is not null || access.Lease.Lifetime.IsCancellationRequested)
			throw new AuthFailure("AdmissionChanged");
		// Only this silent credential callback may run twice. Sending the MCP request stays in the proxy.
		async ValueTask<BearerToken> Acquire(string expected, CancellationToken ct)
		{
			try
			{
				var credential = await acquire(expected, ct).ConfigureAwait(false);
				return new(credential.Token, credential.ExpiresOn, expected);
			}
			catch (Exception ex) when (ex is not Mofta7Exception && AuthFailure.RequiresInteraction(ex)) { throw new Mofta7Exception(AuthError.InteractionRequired); }
		}
		var result = await workspace.Journal.ObserveAsync(() => access.Lease.AcquireCredentialAsync(_tool.Value, Acquire, token).AsTask(), row =>
		{
			access.Fail(row.State);
			NotifyFailure(access.Connection, row);
		}).ConfigureAwait(false);
		if (access.Failure is not null || !access.Matches(server))
			throw new AuthFailure("AdmissionChanged");
		return new(result.Reveal(), result.ExpiresOn);
	}

	/// <summary>The Portal supplies both the original request and current challenge group. Never answer a later wait.</summary>
	public async Task<bool> DecideAsync(string id, string groupId, string decision, CancellationToken token, string reviewer = "local-operator")
	{
		if (!Enabled || token.IsCancellationRequested)
			return false;
		using var operation = BeginOperation(out var workspace);
		var item = workspace.Inbox.Pending.FirstOrDefault(p => p.Context.RequestId.ToString("N") == id && p.GroupId.ToString("N") == groupId);
		InboxDecision? answer = decision switch
		{
			"sign-in" => InboxDecision.SignIn,
			"allow-once" => InboxDecision.AllowOnce,
			"remember" => InboxDecision.Remember,
			"deny" => InboxDecision.Deny,
			_ => null
		};
		if (item is null || answer is null || !workspace.Inbox.TryDecide(item.Id, answer.Value, reviewer, token, out var completion))
			return false;
		if (completion is not null)
		{
			// The click follows provider completion. The individual callers audit and surface any provider failure.
			try
			{
				await completion.ConfigureAwait(false);
			}
			catch (Exception) when (completion.IsFaulted || completion.IsCanceled) { }
		}
		return true;
	}

	private void NotifyFailure(string connection, InboxRequest entry)
	{
		lock (_lock)
		{
			var now = DateTimeOffset.UtcNow;
			foreach (var pair in _recentFailures.Where(p => p.Value <= now).ToArray())
				_recentFailures.Remove(pair.Key);
			if (!_recentFailures.TryAdd(connection + ":" + entry.State, now.AddMinutes(2)))
				return;
		}
		Notify(entry);
	}
	private void Notify(InboxRequest entry)
	{
		lock (_lock)
		{
			_notice = new(_notice.Sequence + 1, entry.State);
			_notices.Enqueue(_notice);
			if (_notices.Count > 128)
				_notices.Dequeue();
		}
		LogAttention(_logger, entry.State, entry.Id, entry.Server, entry.Requester.Workflow, entry.Requester.RunId, entry.Requester.Step);
		Notification?.Invoke(new(entry.Id, entry.State, entry.Server, entry.Requester.Workflow, entry.Requester.RunId, entry.Requester.Step));
	}
	[LoggerMessage(6900, LogLevel.Warning, "Authentication inbox: {State} for {RequestId}, MCP {Server}, workflow {Workflow}, run {RunId}, step {Step}")]
	private static partial void LogAttention(ILogger logger, string state, string requestId, string server, string workflow, string runId, string step);
	private IDisposable BeginOperation(out Workspace workspace)
	{
		lock (_lock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			workspace = _workspace ??= new(this);
			_users++;
		}
		return new Scope(EndOperation);
	}
	private void EndOperation()
	{
		lock (_lock)
		{
			if (--_users != 0 || !_disposed)
				return;
		}
		_workspace?.Dispose();
		_stop.Dispose();
	}
	public void Dispose()
	{
		lock (_lock)
		{
			if (_disposed)
				return;
			_disposed = true;
			_users++;
		}
		try
		{
			_stop.Cancel();
		}
		finally { EndOperation(); }
	}
}
