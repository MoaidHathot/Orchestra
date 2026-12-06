using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Orchestra.Engine;
using Orchestra.Host.Hosting;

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
internal sealed record InboxAccess(InboxRequest Request, string AccountId, string[] Tools, string ScopeKey, string? GrantId, string Connection, CancellationToken Lifetime)
{
	private string? _failure;
	public string? Failure => Volatile.Read(ref _failure);
	public bool Fail(string state) => Interlocked.CompareExchange(ref _failure, state, null) is null;
}

/// <summary>Local operator control plane. No tokens, tool arguments, raw prompts or identity-provider error bodies enter the journal.</summary>
public sealed partial class AuthenticationInbox : IDisposable
{
	public const string VerifierVariable = "ORCHESTRA_AUTH_INBOX_OPERATOR_SHA256";
	private readonly IInboxIdentity _identity;
	private readonly ILogger<AuthenticationInbox> _logger;
	private readonly byte[]? _verifier;
	internal LocalInboxSessions Sessions { get; } = new(TimeProvider.System);
	internal bool HasLocalLauncher { get; set; }
	private readonly string _root;
	private AuthenticationJournal? _journal;
	private AuthenticationJournal Journal { get { lock (_lock) return _journal ??= new(_root); } }
	private readonly Lock _lock = new();
	private readonly Dictionary<string, ActionGroup> _groups = [];
	private readonly Dictionary<string, Waiter> _pending = [];
	private readonly Dictionary<string, DateTimeOffset> _recentFailures = [];
	private readonly Dictionary<string, long> _signIns = [];
	private readonly CancellationTokenSource _stop = new();
	private int _users;
	private bool _disposed;
	private InboxNotice _notice = new(0, "Idle");
	private readonly TimeSpan _waitLimit;
	private readonly AsyncLocal<InboxAccess?> _caller = new();
	private readonly AsyncLocal<string?> _tool = new();

	public AuthenticationInbox(OrchestrationHostOptions options, IInboxIdentity identity, ILogger<AuthenticationInbox> logger)
		: this(options.DataPath, identity, logger, Environment.GetEnvironmentVariable(VerifierVariable), TimeSpan.FromMinutes(10)) { }
	internal AuthenticationInbox(string root, IInboxIdentity identity, ILogger<AuthenticationInbox> logger, string? verifier, TimeSpan waitLimit)
	{
		_identity = identity; _logger = logger; _waitLimit = waitLimit;
		_verifier = verifier is { Length: 64 } && verifier.All(char.IsAsciiHexDigit) ? Convert.FromHexString(verifier) : null;
		_root = root;
	}
	internal bool Enabled => HasLocalLauncher || _verifier is not null;
	internal bool Verify(string key) => _verifier is not null && key.Length is >= 32 and <= 256 &&
		CryptographicOperations.FixedTimeEquals(_verifier, SHA256.HashData(Encoding.UTF8.GetBytes(key)));
	internal event Action<InboxAlert>? Notification;
	internal string Instance { get; } = Guid.NewGuid().ToString("N");
	public InboxNotice LatestNotice { get { lock (_lock) return _notice; } }
	internal int PendingCount { get { lock (_lock) return _pending.Count; } }
	// This projection is for the authenticated attention endpoint only. Unlike notices, waits
	// are not coalesced: two instances of one workflow may need independent decisions.
	internal InboxAttention Attention(string? instance, long after)
	{
		lock (_lock) return new(Instance,
			WaitingRequests().Select(r => new InboxRunWait(r.Requester.RunId, r.Requester.Step, r.Server, r.State)).ToArray(),
			NoticesSince(instance, after));
	}
	internal InboxRequest[] PendingForRun(string runId)
	{
		lock (_lock) return WaitingRequests().Where(r => r.Requester.RunId == runId).ToArray();
	}
	// Enumerate under _lock. A decision or cancellation can settle a waiter immediately before its finally removes it.
	private IEnumerable<InboxRequest> WaitingRequests() => _pending.Values
		.Where(w => !w.Completion.Task.IsCompleted && !w.Token.IsCancellationRequested).Select(w => w.Request);
	private readonly Queue<InboxNotice> _notices = [];
	internal InboxNotice[] NoticesSince(string? instance, long after)
	{
		lock (_lock) return instance == Instance ? _notices.Where(n => n.Sequence > after).ToArray() : _notices.TakeLast(1).ToArray();
	}
	public InboxSnapshot Snapshot(long before = long.MaxValue)
	{
		lock (_lock) return new(WaitingRequests().ToList(), Journal.History(before, 50), Journal.Rules()) { AutoApprove = Journal.AutoApproveReviewer is not null };
	}
	internal void SetAutoApprove(bool enabled, string reviewer)
	{
		lock (_lock)
		{
			if (!Enabled) throw new AuthFailure("OperatorNotConfigured");
			Journal.SetAutoApprove(enabled, reviewer);
			if (Journal.AutoApproveReviewer is not { } actor) return;
			// Each waiting run gets the equivalent of allow-once. Sign-in is always an explicit action.
			var answer = AutoApproval(actor);
			foreach (var w in _pending.Values.Where(w => !w.Group.SignIn && !w.Token.IsCancellationRequested))
				if (w.Completion.TrySetResult(answer))
					_groups.Remove(w.Group.Key); // A switch back to manual should notify even before these waiters unwind.
		}
	}
	internal string? LegacyReviewer(string key) => Verify(key) ? "operator-key:" + Convert.ToHexStringLower(_verifier!)[..12] : null;
	public bool Revoke(string id, string reviewer = "local-operator") { lock (_lock) return Enabled && Journal.Revoke(id, reviewer); }

	private sealed class ActionGroup(string key, RemoteMcp server, bool signIn)
	{
		public readonly string Id = Guid.NewGuid().ToString("N");
		public readonly string Key = key;
		public readonly RemoteMcp Server = server;
		public readonly bool SignIn = signIn;
		public CancellationTokenSource? Interaction;
	}
	private sealed class Waiter(InboxRequest request, ActionGroup group, CancellationToken token)
	{
		public InboxRequest Request = request;
		public readonly ActionGroup Group = group;
		public readonly CancellationToken Token = token;
		public readonly TaskCompletionSource<Answer> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
	private sealed record Answer(string Decision, string? GrantId = null, string? Reviewer = null);
	private static Answer AutoApproval(string reviewer) => new("AutoApproved", Reviewer: reviewer);
	private static string Fingerprint(params object?[] fields) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

	internal async Task<InboxAccess> AuthorizeAsync(McpStepRequester requester, RemoteMcp server, Func<CancellationToken, Task<string[]>> discover,
		CancellationToken token, Func<string, bool>? pinAccount = null)
	{
		using var operation = BeginOperation();
		var auth = server.Auth!;
		var scopes = auth.Scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
		var tools = server.AllowedTools!.Order(StringComparer.Ordinal).ToArray();
		var connection = Fingerprint(server.Name, server.Endpoint, auth.TenantId, auth.ClientId, auth.RedirectUri, scopes);
		var validPurpose = requester.Purpose.Length is > 0 and <= 256 && !requester.Purpose.Any(char.IsControl) && !requester.Purpose.Contains("{{", StringComparison.Ordinal);
		var entry = new InboxRequest(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, validPurpose ? requester : requester with { Purpose = "[invalid purpose]" }, server.Name, server.Endpoint, auth.TenantId, auth.ClientId, scopes, tools);
		Journal.Append(entry);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
		deadline.CancelAfter(_waitLimit);
		try
		{
			if (!Enabled) throw new AuthFailure("OperatorNotConfigured", instruction: "Use a local Orchestra Portal to review managed MCP access.");
			if (!validPurpose)
				throw new AuthFailure("InvalidPurpose");
			// Reading account metadata is local. For a new rule, do not request even a silent access token before approval.
			var account = _identity.SelectedAccount(server);
			long generation;
			lock (_lock) generation = _signIns.GetValueOrDefault(connection);
			var signedIn = account is null;
			if (account is null)
			{
				await WaitAsync(entry, server, connection, true, deadline.Token, generation);
				account = _identity.SelectedAccount(server) ?? throw new AuthFailure("SignInRequired");
			}
			var scope = Fingerprint(connection, tools, account.Id, requester.SourcePath, requester.Workflow, requester.Version, requester.DefinitionHash, requester.Step, requester.Purpose);
			entry = entry with { Account = account.Display };
			var decision = await WaitAsync(entry, server, scope, false, deadline.Token);
			entry = entry with { State = "Discovering", Decision = decision.Decision, GrantRequestId = decision.GrantId,
				ReviewedBy = decision.Reviewer };
			Journal.Append(entry);
			deadline.Token.ThrowIfCancellationRequested();
			InboxAccount checkedAccount;
			try { checkedAccount = await _identity.CheckSilentAsync(server, deadline.Token); }
			catch (Exception ex) when (!signedIn && AuthFailure.IsIdentityFailure(ex) && AuthFailure.From(ex).State == "SignInRequired")
			{
				await WaitAsync(entry, server, connection, true, deadline.Token, generation);
				checkedAccount = await _identity.CheckSilentAsync(server, deadline.Token);
			}
			if (checkedAccount.Id != account.Id) throw new AuthFailure("AccountChanged");
			if (pinAccount?.Invoke(account.Id) == false) throw new AuthFailure("AccountChanged", instruction: "Restart the host to establish a new upstream MCP session after switching accounts.");
			var access = new InboxAccess(entry, account.Id, tools, scope, decision.GrantId, connection, token);
			using var ambient = Enter(access);
			var actual = await discover(deadline.Token);
			if (tools.Except(actual, StringComparer.Ordinal).Any()) throw new AuthFailure("DiscoveryFailed");
			if (!IsValid(access, server)) throw new AuthFailure("AdmissionChanged");
			Journal.Append(entry with { State = "Ready" });
			return access;
		}
		catch (Exception ex)
		{
			var failure = ex switch
			{
				OperationCanceledException => new AuthFailure(token.IsCancellationRequested || _stop.IsCancellationRequested ? "Cancelled" : "Expired"),
				_ when AuthFailure.IsIdentityFailure(ex) => AuthFailure.From(ex),
				McpAdmissionException => new AuthFailure("DiscoveryFailed"),
				_ => new AuthFailure("ConnectionFailed"),
			};
			Journal.Append(entry with { State = failure.State, Code = failure.Code, CorrelationId = failure.Correlation,
				Decision = failure.State == "Denied" ? "OperatorDenied" : entry.Decision });
			if (failure.State != "Cancelled") NotifyFailure(connection, entry, failure.State);
			token.ThrowIfCancellationRequested();
			throw failure;
		}
	}

	internal bool IsValid(InboxAccess access, RemoteMcp server)
	{
		if (access.Lifetime.IsCancellationRequested || access.Failure is not null) return false;
		if (_identity.SelectedAccount(server)?.Id == access.AccountId &&
			(access.GrantId is null || Journal.ActiveGrant(access.ScopeKey) == access.GrantId)) return true;
		if (access.Fail("AdmissionChanged"))
		{
			Journal.Append(access.Request with { State = "AdmissionChanged" });
			NotifyFailure(access.Connection, access.Request, "AdmissionChanged");
		}
		return false;
	}
	internal IDisposable Enter(InboxAccess access)
	{
		var previous = _caller.Value; _caller.Value = access;
		return new Scope(() => _caller.Value = previous);
	}
	internal IDisposable? EnterTool(string? name)
	{
		if (name is null || _caller.Value?.Tools.Contains(name, StringComparer.Ordinal) != true) return null;
		var previous = _tool.Value; _tool.Value = name; return new Scope(() => _tool.Value = previous);
	}
	private sealed class Scope(Action leave) : IDisposable { public void Dispose() => leave(); }

	internal async Task<AccessToken> BackendTokenAsync(RemoteMcp server, Func<string, CancellationToken, Task<AccessToken>> acquire, CancellationToken token)
	{
		using var operation = BeginOperation();
		var access = _caller.Value;
		if (access is null || access.Request.Server != server.Name) throw new AuthFailure("MissingAdmission");
		var entry = access.Request with { Id = Guid.NewGuid().ToString("N"), Created = DateTimeOffset.UtcNow, State = "TokenRequested", Tool = _tool.Value };
		Journal.Append(entry);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, access.Lifetime, _stop.Token);
		deadline.CancelAfter(_waitLimit);
		try
		{
			if (!IsValid(access, server)) throw new AuthFailure("AdmissionChanged");
			long generation;
			lock (_lock) generation = _signIns.GetValueOrDefault(access.Connection);
			AccessToken result;
			try { result = await acquire(access.AccountId, deadline.Token).ConfigureAwait(false); }
			catch (Exception ex) when (AuthFailure.IsIdentityFailure(ex) && AuthFailure.From(ex).State == "SignInRequired")
			{
				// Acquire before the outbound request: retry only token acquisition, never replay a tool call.
				await WaitAsync(entry, server, access.Connection, true, deadline.Token, generation);
				if (!IsValid(access, server)) throw new AuthFailure("AdmissionChanged");
				result = await acquire(access.AccountId, deadline.Token).ConfigureAwait(false);
			}
			deadline.Token.ThrowIfCancellationRequested();
			if (!IsValid(access, server)) throw new AuthFailure("AdmissionChanged");
			Journal.Append(entry with { State = "TokenAcquiredSilently" });
			return result;
		}
		catch (Exception ex)
		{
			var failure = ex is OperationCanceledException ? new AuthFailure(token.IsCancellationRequested || access.Lifetime.IsCancellationRequested || _stop.IsCancellationRequested ? "Cancelled" : "Expired") : AuthFailure.From(ex);
			if (failure.State != "Cancelled") access.Fail(failure.State);
			Journal.Append(entry with { State = failure.State, Code = failure.Code, CorrelationId = failure.Correlation });
			if (failure.State != "Cancelled") NotifyFailure(access.Connection, entry, failure.State);
			token.ThrowIfCancellationRequested();
			throw failure;
		}
	}

	private async Task<Answer> WaitAsync(InboxRequest entry, RemoteMcp server, string key, bool signIn, CancellationToken token, long generation = 0)
	{
		Waiter w; bool created;
		lock (_lock)
		{
			token.ThrowIfCancellationRequested();
			if (signIn && _signIns.GetValueOrDefault(key) != generation) return new("OperatorSignedIn");
			if (!signIn)
			{
				if (entry.Requester.DefinitionHash is not null && Journal.ActiveGrant(key) is { } grant) return new("SavedRule", grant);
				if (Journal.AutoApproveReviewer is { } reviewer) return AutoApproval(reviewer);
			}
			created = !_groups.TryGetValue(key, out var group);
			if (created) _groups.Add(key, group = new ActionGroup(key, server, signIn));
			w = new(entry with { State = signIn ? group!.Interaction is null ? "AwaitingSignIn" : "SigningIn" : "AwaitingApproval", Group = group!.Id }, group, token);
			Journal.Append(w.Request);
			_pending.Add(entry.Id, w);
		}
		if (created) Notify(w.Request, w.Request.State);
		try { return await w.Completion.Task.WaitAsync(token); }
		finally
		{
			lock (_lock)
			{
				_pending.Remove(entry.Id);
				if (!_pending.Values.Any(other => other.Group == w.Group))
				{
					if (_groups.GetValueOrDefault(key) == w.Group) _groups.Remove(key);
					w.Group.Interaction?.Cancel();
				}
			}
		}
	}

	/// <summary>Both identifiers are required: a stale sign-in or approval button must never answer a subsequent challenge.</summary>
	public async Task<bool> DecideAsync(string id, string groupId, string decision, CancellationToken token, string reviewer = "local-operator")
	{
		using var operation = BeginOperation();
		ActionGroup group; CancellationTokenSource interaction;
		lock (_lock)
		{
			if (!_pending.TryGetValue(id, out var w) || w.Group.Id != groupId || w.Token.IsCancellationRequested || w.Completion.Task.IsCompleted) return false;
			group = w.Group;
			if (group.Interaction is not null) return false;
			if (decision == "deny")
			{
				Journal.Append(w.Request with { State = "Denied", Decision = "OperatorDenied", ReviewedBy = reviewer });
				w.Completion.TrySetException(new AuthFailure("Denied")); return true;
			}
			if (!group.SignIn)
			{
				if (decision is not ("allow-once" or "remember") || (decision == "remember" && w.Request.Requester.DefinitionHash is null)) return false;
				var outcome = decision == "remember" ? "OperatorRemembered" : "OperatorAllowedOnce";
				Journal.Append(w.Request with { State = "Discovering", Decision = outcome, ReviewedBy = reviewer }, decision == "remember" ? group.Key : null);
				w.Completion.TrySetResult(new(outcome, decision == "remember" ? id : null, reviewer));
				if (decision == "remember") foreach (var other in _pending.Values.Where(o => o.Group == group && !o.Token.IsCancellationRequested)) other.Completion.TrySetResult(new("SavedRule", id));
				return true;
			}
			if (decision != "sign-in") return false;
			interaction = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
			interaction.CancelAfter(TimeSpan.FromMinutes(3)); group.Interaction = interaction;
			foreach (var waiter in _pending.Values.Where(o => o.Group == group && !o.Token.IsCancellationRequested && !o.Completion.Task.IsCompleted))
				Journal.Append(waiter.Request = waiter.Request with { State = "SigningIn", Decision = "OperatorStartedSignIn", ReviewedBy = reviewer });
		}
		AuthFailure? error = null;
		try { await _identity.ConnectAsync(group.Server, interaction.Token); }
		catch (Exception ex) { error = ex is OperationCanceledException ? new("SignInCancelled") : AuthFailure.From(ex); }
		finally
		{
			lock (_lock)
			{
				if (_groups.GetValueOrDefault(group.Key) == group) _groups.Remove(group.Key);
				if (error is null) _signIns[group.Key] = _signIns.GetValueOrDefault(group.Key) + 1;
				foreach (var w in _pending.Values.Where(o => o.Group == group))
				{
					if (error is null) w.Completion.TrySetResult(new("OperatorSignedIn"));
					else w.Completion.TrySetException(error);
				}
				group.Interaction = null; interaction.Dispose();
			}
		}
		return true;
	}
	private void NotifyFailure(string connection, InboxRequest entry, string state)
	{
		lock (_lock)
		{
			var now = DateTimeOffset.UtcNow;
			foreach (var pair in _recentFailures.Where(p => p.Value <= now).ToArray()) _recentFailures.Remove(pair.Key);
			if (!_recentFailures.TryAdd(connection + ":" + state, now.AddMinutes(2))) return;
		}
		Notify(entry, state);
	}
	private void Notify(InboxRequest entry, string state)
	{
		lock (_lock)
		{
			_notice = new(_notice.Sequence + 1, state);
			_notices.Enqueue(_notice);
			if (_notices.Count > 128) _notices.Dequeue();
		}
		LogAttention(_logger, state, entry.Id, entry.Server, entry.Requester.Workflow, entry.Requester.RunId, entry.Requester.Step);
		Notification?.Invoke(new(entry.Id, state, entry.Server, entry.Requester.Workflow, entry.Requester.RunId, entry.Requester.Step));
	}
	[LoggerMessage(6900, LogLevel.Warning, "Authentication inbox: {State} for {RequestId}, MCP {Server}, workflow {Workflow}, run {RunId}, step {Step}")]
	private static partial void LogAttention(ILogger logger, string state, string requestId, string server, string workflow, string runId, string step);
	private IDisposable BeginOperation()
	{
		lock (_lock) { ObjectDisposedException.ThrowIf(_disposed, this); _users++; }
		return new Scope(() => { lock (_lock) { if (--_users == 0 && _disposed) CloseJournal(); } });
	}
	private void CloseJournal() { _journal?.Dispose(); }
	public void Dispose()
	{
		lock (_lock)
		{
			if (_disposed) return;
			_disposed = true; _stop.Cancel();
			if (_users == 0) CloseJournal();
		}
	}
}
