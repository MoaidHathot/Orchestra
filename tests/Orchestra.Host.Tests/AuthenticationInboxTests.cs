using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Engine;
using Orchestra.Host.Mcp;
using Xunit;

namespace Orchestra.Host.Tests;

public class AuthenticationInboxTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("orchestra-inbox-tests-").FullName;
	private readonly Identity _identity = new();
	private AuthenticationInbox Open() => new(_root, _identity, NullLogger<AuthenticationInbox>.Instance,
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new string('k', 40)))), TimeSpan.FromSeconds(15));
	private static readonly McpStepRequester Request = new("review", "1", "run", "context", "scheduler", "Find review context", "review.yaml", "hash");
	private static RemoteMcp Server(params string[] tools) => new() { Name = "workiq", Type = McpType.Remote, Headers = [], Endpoint = "https://example.test/mcp",
		AllowedTools = tools.Length == 0 ? ["ask"] : tools, Auth = new() { Type = "entra", ApprovalInbox = true,
		ClientId = Guid.Parse("ac431ae8-c9cc-43d2-8fc3-fcdf21115515"), TenantId = Guid.Parse("0a0246b7-2cb1-4860-b503-2677c752db14"), Scopes = ["resource/read"] } };
	private static Task<string[]> Discover(CancellationToken _) => Task.FromResult(new[] { "ask", "retrieve" });

	[Fact]
	public async Task AutoApproveSettlesPendingAndFutureRequestsOnce_PersistsUntilDisabled()
	{
		const string actor = "local-session:fixture";
		using (var inbox = Open())
		{
			inbox.Snapshot().AutoApprove.Should().BeFalse();
			var runs = Enumerable.Range(1, 3).Select(n => inbox.AuthorizeAsync(Request with { RunId = $"run-{n}", Step = $"step-{n}" }, Server(), Discover, default)).ToArray();
			var before = inbox.Snapshot().Pending;
			before.Should().HaveCount(3);
			inbox.SetAutoApprove(true, actor);
			(await Task.WhenAll(runs)).Should().OnlyContain(a => a.GrantId == null && a.Request.Decision == "AutoApproved" && a.Request.ReviewedBy == actor);
			(await inbox.DecideAsync(before[0].Id, before[0].Group!, "deny", default)).Should().BeFalse();
			var notice = inbox.LatestNotice;
			await inbox.AuthorizeAsync(Request with { DefinitionHash = null }, Server(), Discover, default);
			inbox.LatestNotice.Should().Be(notice);
			var snapshot = inbox.Snapshot();
			snapshot.Pending.Should().BeEmpty(); snapshot.Rules.Should().BeEmpty();
			snapshot.History.Where(e => e.Request.State == "Ready").Should().HaveCount(4)
				.And.OnlyContain(e => e.Request.Decision == "AutoApproved" && e.Request.ReviewedBy == actor);
		}
		using (var restored = Open())
		{
			restored.Snapshot().AutoApprove.Should().BeTrue();
			(await restored.AuthorizeAsync(Request, Server(), Discover, default)).Request.ReviewedBy.Should().Be(actor);
			restored.SetAutoApprove(false, "another-session");
		}
		using var manual = Open();
		manual.Snapshot().AutoApprove.Should().BeFalse();
		var waiting = manual.AuthorizeAsync(Request, Server(), Discover, default);
		var row = manual.Snapshot().Pending.Single();
		await manual.DecideAsync(row.Id, row.Group!, "deny", default);
		await waiting.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>().WithMessage("*Denied*");
	}

	[Fact]
	public async Task AutoApproveDoesNotAnswerSignInOrBypassAccountPolicyAndToolChecks()
	{
		using var inbox = Open();
		_identity.NeedsLogin = true;
		var run = inbox.AuthorizeAsync(Request, Server(), Discover, default);
		inbox.SetAutoApprove(true, "local-session:fixture");
		var row = inbox.Snapshot().Pending.Single(); row.State.Should().Be("AwaitingSignIn");
		_identity.Interactions.Should().Be(0);
		(await inbox.DecideAsync(row.Id, row.Group!, "allow-once", default)).Should().BeFalse();
		_identity.Finish.TrySetResult();
		await inbox.DecideAsync(row.Id, row.Group!, "sign-in", default);
		var access = await run; access.Request.Decision.Should().Be("AutoApproved");
		_identity.Account = "different"; inbox.IsValid(access, Server()).Should().BeFalse();
		Func<Task> missingTool = () => inbox.AuthorizeAsync(Request, Server("unknown-tool"), Discover, default);
		await missingTool.Should().ThrowAsync<McpAdmissionException>().WithMessage("*DiscoveryFailed*");
		_identity.Blocked = true;
		Func<Task> blocked = () => inbox.AuthorizeAsync(Request, Server(), Discover, default);
		await blocked.Should().ThrowAsync<McpAdmissionException>().WithMessage("*PolicyBlocked*");
		_identity.Interactions.Should().Be(1);
	}

	[Fact]
	public async Task MixedStep_DoesNotProbeExternalHelpersBeforeInboxAdmission()
	{
		using var inbox = Open();
		var local = new LocalMcp { Type = McpType.Local, Name = "external", Command = "fixture", Arguments = [] };
		Engine.Mcp[] servers = [local, Server()];
		await using var manager = new DiscoveryRecorder(inbox);
		await manager.InitializeAsync(servers);
		var denied = manager.AdmitAsync(Request, servers, default);
		var row = inbox.Snapshot().Pending.Single();
		manager.Probed.Should().BeEmpty();
		await inbox.DecideAsync(row.Id, row.Group!, "deny", default);
		await denied.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>();
		manager.Probed.Should().BeEmpty();
		var approved = manager.AdmitAsync(Request, servers, default);
		row = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(row.Id, row.Group!, "allow-once", default);
		using var lease = await approved;
		manager.Probed.Should().Equal("workiq", "external");
	}
	private sealed class DiscoveryRecorder(AuthenticationInbox inbox) : McpManager(NullLogger<McpManager>.Instance, inbox: inbox)
	{
		public List<string> Probed { get; } = [];
		protected override Task StartProxyAsync(Engine.Mcp[] servers, CancellationToken token) => Task.CompletedTask;
		protected override Task<string[]> ListAdmissionToolsAsync(string name, CancellationToken token) { Probed.Add(name); return Discover(token); }
	}

	[Fact]
	public async Task FourRequests_OneChallenge_SeparateAudits_ThenSilentReuseAfterRestart()
	{
		using (var inbox = Open())
		{
			var tasks = Enumerable.Range(1, 4).Select(n => inbox.AuthorizeAsync(Request with { RunId = $"run-{n}" }, Server(), Discover, default)).ToArray();
			var pending = inbox.Snapshot().Pending;
			pending.Should().HaveCount(4); pending.Select(p => p.Group).Distinct().Should().ContainSingle();
			inbox.LatestNotice.Sequence.Should().Be(1); _identity.Interactions.Should().Be(0);
			(await inbox.DecideAsync(pending[0].Id, pending[0].Group!, "remember", default)).Should().BeTrue();
			(await Task.WhenAll(tasks)).Should().OnlyContain(a => a.Tools.SequenceEqual(new[] { "ask" }));
			inbox.Snapshot().History.Where(e => e.Request.State == "Ready").Select(e => e.Request.Requester.RunId).Distinct().Should().HaveCount(4);
		}
		using var restored = Open();
		await restored.AuthorizeAsync(Request, Server(), Discover, default);
		restored.Snapshot().History[0].Request.Decision.Should().Be("SavedRule");
		_identity.NeedsLogin = true;
		var requests = Enumerable.Range(0, 4).Select(_ => restored.AuthorizeAsync(Request, Server(), Discover, default)).ToArray();
		var signIn = restored.Snapshot().Pending.First();
		restored.LatestNotice.Sequence.Should().Be(1); _identity.Interactions.Should().Be(0);
		var connect = restored.DecideAsync(signIn.Id, signIn.Group!, "sign-in", default);
		(await restored.DecideAsync(signIn.Id, signIn.Group!, "sign-in", default)).Should().BeFalse();
		_identity.Finish.TrySetResult(); await connect; await Task.WhenAll(requests);
		_identity.Interactions.Should().Be(1);
	}

	[Fact]
	public async Task RunWaits_FollowEachRunAcrossSharedSignIn_IndependentApprovalAndCancellation()
	{
		using var inbox = Open();
		InboxRunWait[] Waits() => inbox.Attention(null, 0).Waits;
		using var cancel = new CancellationTokenSource();
		_identity.NeedsLogin = true;
		var first = inbox.AuthorizeAsync(Request, Server(), Discover, default);
		var second = inbox.AuthorizeAsync(Request with { RunId = "other" }, Server(), Discover, cancel.Token);
		var row = inbox.PendingForRun(Request.RunId).Single();
		inbox.PendingForRun("not-this-run").Should().BeEmpty();
		inbox.LatestNotice.Sequence.Should().Be(1); // The attention snapshot must NOT coalesce away a waiting run.
		Waits().Select(w => w.RunId).Should().BeEquivalentTo([Request.RunId, "other"]);
		var signIn = inbox.DecideAsync(row.Id, row.Group!, "sign-in", default);
		Waits().Should().OnlyContain(w => w.State == "SigningIn");
		_identity.Finish.TrySetResult();
		await signIn;
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		while (Waits().Count(w => w.State == "AwaitingApproval") != 2) await Task.Delay(10, timeout.Token);
		row = inbox.PendingForRun(Request.RunId).Single();
		Waits().Should().Contain(new InboxRunWait(Request.RunId, Request.Step, "workiq", "AwaitingApproval"));
		(await inbox.DecideAsync(row.Id, row.Group!, "allow-once", default)).Should().BeTrue();
		await first;
		inbox.PendingForRun(Request.RunId).Should().BeEmpty();
		Waits().Should().ContainSingle().Which.RunId.Should().Be("other");
		await cancel.CancelAsync();
		await second.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
		Waits().Should().BeEmpty();
	}

	[Fact]
	public async Task AccountToolsAndWorkflowChangesRequireReview_DenyCancelAndRevokeAreFinal()
	{
		using var inbox = Open();
		var accepted = inbox.AuthorizeAsync(Request, Server(), Discover, default);
		var row = inbox.Snapshot().Pending.Single(); await inbox.DecideAsync(row.Id, row.Group!, "remember", default); await accepted;
		foreach (var (req, server, account) in new[] { (Request, Server("ask", "retrieve"), "account-1"),
			(Request with { DefinitionHash = "edited" }, Server(), "account-1"), (Request, Server(), "account-2") })
		{
			_identity.Account = account;
			var task = inbox.AuthorizeAsync(req, server, Discover, default);
			row = inbox.Snapshot().Pending.Single();
			(await inbox.DecideAsync(row.Id, "stale", "allow-once", default)).Should().BeFalse();
			await inbox.DecideAsync(row.Id, row.Group!, "deny", default);
			await task.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>().WithMessage("*Denied*");
		}
		inbox.Revoke(inbox.Snapshot().Rules.Single().Id).Should().BeTrue(); _identity.Account = "account-1";
		using var cts = new CancellationTokenSource(); var cancelled = inbox.AuthorizeAsync(Request, Server(), Discover, cts.Token);
		row = inbox.Snapshot().Pending.Single(); await cts.CancelAsync();
		await cancelled.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
		(await inbox.DecideAsync(row.Id, row.Group!, "remember", default)).Should().BeFalse();
		inbox.Snapshot().History[0].Request.State.Should().Be("Cancelled");
	}

	[Fact]
	public async Task PolicyFailureDoesNotOpenBrowserOrRepeatNotification_AndKeepsCorrelation()
	{
		using var inbox = Open();
		var first = inbox.AuthorizeAsync(Request, Server(), Discover, default); var row = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(row.Id, row.Group!, "remember", default); await first;
		var sequence = inbox.LatestNotice.Sequence; _identity.Blocked = true;
		for (var i = 0; i < 4; i++)
		{
			Func<Task> run = () => inbox.AuthorizeAsync(Request, Server(), Discover, default);
			await run.Should().ThrowAsync<McpAdmissionException>().WithMessage("*PolicyBlocked*");
		}
		inbox.Snapshot().History.Where(e => e.Request.State == "PolicyBlocked").Should().HaveCount(4)
			.And.OnlyContain(e => e.Request.Code == "AADSTS53003" && e.Request.CorrelationId == "test-correlation");
		inbox.LatestNotice.Sequence.Should().Be(sequence + 1); _identity.Interactions.Should().Be(0);
	}

	[Fact]
	public void RestartMarksAbandonedWaitsInterrupted_AndCompetingHostCannotConsumeThem()
	{
		using var inbox = Open();
		using (var journal = new AuthenticationJournal(_root))
		{
			journal.Append(new("fixture", DateTimeOffset.UtcNow, Request, "workiq", "https://example.test/mcp", Guid.NewGuid(), Guid.NewGuid(), ["read"], ["ask"], "AwaitingSignIn"));
			inbox.Invoking(i => i.Snapshot()).Should().Throw<McpAdmissionException>().WithMessage("*journal lock*");
		}
		var snapshot = inbox.Snapshot(); snapshot.Pending.Should().BeEmpty(); snapshot.History[0].Request.State.Should().Be("Interrupted");
	}

	[Fact]
	public void StructuredEntraPolicyErrorRecordsOnlySafeCodeAndCorrelation()
	{
		var id = Guid.NewGuid().ToString();
		var error = new Microsoft.Identity.Client.MsalServiceException("access_denied", "sensitive error description")
		{ ResponseBody = """{"error_codes":[53003],"extra":"sensitive data"}""", CorrelationId = id };
		var failure = AuthFailure.From(new Azure.Identity.AuthenticationFailedException("outer", error));
		failure.State.Should().Be("PolicyBlocked"); failure.Code.Should().Be("AADSTS53003"); failure.Correlation.Should().Be(id);
		failure.ToString().Should().NotContain("sensitive");
	}

	[Fact]
	public async Task AllowOnceDoesNotPersist_AndIndependentWebhookReportsFailureWithoutSensitiveContent()
	{
		using var inbox = Open(); var receiver = new Receiver();
		using var notifications = new InboxNotifications(inbox, NullLogger<InboxNotifications>.Instance, "https://notify.example.test/inbox", () => receiver);
		await notifications.StartAsync(default);
		try
		{
			var task = inbox.AuthorizeAsync(Request, Server(), _ => throw new IOException("sensitive-fixture-text"), default);
			var pending = inbox.Snapshot().Pending.Single(); await inbox.DecideAsync(pending.Id, pending.Group!, "allow-once", default);
			await task.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>();
			var sent = await receiver.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			sent.Should().Contain("ConnectionFailed").And.Contain(pending.Id).And.NotContain("sensitive-fixture-text").And.NotContain(Request.Purpose);
			inbox.Snapshot().Rules.Should().BeEmpty();
			System.Text.Json.JsonSerializer.Serialize(inbox.Snapshot()).Should().NotContain("sensitive-fixture-text");
		}
		finally { await notifications.StopAsync(default); }
	}
	private sealed class Receiver : HttpMessageHandler
	{
		public readonly TaskCompletionSource<string> Failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
		{
			var json = await req.Content!.ReadAsStringAsync(token); if (json.Contains("ConnectionFailed")) Failed.TrySetResult(json);
			return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
		}
	}
	[Fact]
	public async Task DesktopOptInSurvivesRestart_AndDeliversOnlyRedactedCoalescedAlertsWithoutAnyWindow()
	{
		var sender = new DesktopSender();
		var opts = new Orchestra.Host.Hosting.OrchestrationHostOptions { DataPath = _root };
		using (var inbox = Open())
		using (var alerts = new DesktopInboxAlerts(inbox, opts, sender, NullLogger<DesktopInboxAlerts>.Instance))
		{
			await alerts.StartAsync(default);
			alerts.Status.Enabled.Should().BeFalse(); (await alerts.TestAsync(default)).Enabled.Should().BeFalse();
			sender.Sent.Reader.TryRead(out _).Should().BeFalse();
			alerts.Configure(true).Enabled.Should().BeTrue();
			await alerts.StopAsync(default);
		}
		using var restored = Open();
		using var delivery = new DesktopInboxAlerts(restored, opts, sender, NullLogger<DesktopInboxAlerts>.Instance);
		await delivery.StartAsync(default);
		try
		{
			delivery.Status.Enabled.Should().BeTrue();
			var jobs = Enumerable.Range(1,4).Select(n => restored.AuthorizeAsync(Request with { RunId = $"private-{n}" }, Server(), Discover, default)).ToArray();
			var first = restored.Snapshot().Pending.First();
			(await sender.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("approval");
			restored.PendingCount.Should().Be(4); await restored.DecideAsync(first.Id, first.Group!, "remember", default); await Task.WhenAll(jobs);
			_identity.NeedsLogin = true;
			var pending = restored.AuthorizeAsync(Request, Server(), Discover, default);
			(await sender.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("sign-in");
			_identity.Finish.TrySetResult(); first = restored.Snapshot().Pending.Single(); await restored.DecideAsync(first.Id, first.Group!, "sign-in", default); await pending;
			sender.Result = "blocked"; (await delivery.TestAsync(default)).Problem.Should().Be("blocked");
			(await sender.Sent.Reader.ReadAsync()).Should().Be("test");
			delivery.Configure(false).Enabled.Should().BeFalse(); (await delivery.TestAsync(default)).Enabled.Should().BeFalse();
			sender.Sent.Reader.TryRead(out _).Should().BeFalse();
		}
		finally { await delivery.StopAsync(default); }
	}
	private sealed class DesktopSender : IInboxDesktopSender
	{
		public bool Available => true;
		public string? Result;
		public readonly System.Threading.Channels.Channel<string> Sent = System.Threading.Channels.Channel.CreateUnbounded<string>();
		public Task<string?> SendAsync(string kind, CancellationToken token) { Sent.Writer.TryWrite(kind); return Task.FromResult(Result); }
	}

	[Fact]
	public async Task MidCallExpiryWaitsForOneExplicitSignIn_GrantRevocationCannotBeUndoneByRegrant()
	{
		using var inbox = Open(); var server = Server();
		var task = inbox.AuthorizeAsync(Request, server, Discover, default); var row = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(row.Id, row.Group!, "remember", default); var access = await task;
		using var context = inbox.Enter(access);
		Task<Azure.Core.AccessToken> GetToken(string _, CancellationToken ct) => _identity.Interactions == 0 ?
			throw new Azure.Identity.AuthenticationRequiredException("Interactive sign-in required", new Azure.Core.TokenRequestContext(["resource/read"])) :
			Task.FromResult(new Azure.Core.AccessToken("never-journal-this-token", DateTimeOffset.UtcNow.AddMinutes(10)));
		var gets = Enumerable.Range(0, 4).Select(_ => inbox.BackendTokenAsync(server, GetToken, default)).ToArray();
		var waiting = inbox.Snapshot().Pending; waiting.Should().HaveCount(4); waiting.Select(r => r.Group).Distinct().Should().ContainSingle();
		_identity.Finish.TrySetResult(); await inbox.DecideAsync(waiting[0].Id, waiting[0].Group!, "sign-in", default); await Task.WhenAll(gets);
		_identity.Interactions.Should().Be(1); System.Text.Json.JsonSerializer.Serialize(inbox.Snapshot()).Should().NotContain("never-journal-this-token");
		inbox.Revoke(inbox.Snapshot().Rules.Single().Id);
		var another = inbox.AuthorizeAsync(Request, server, Discover, default); row = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(row.Id, row.Group!, "remember", default); _ = await another;
		inbox.IsValid(access, server).Should().BeFalse();
	}

	[Fact]
	public async Task UnknownDiscoveryIsRetriedOnceAndNeverStartsAnAgent()
	{
		var server = Server(); server = new RemoteMcp { Type = server.Type, Name = server.Name, Endpoint = server.Endpoint, Headers = [], Auth = new() {
			Type = "entra", TenantId = server.Auth!.TenantId, ClientId = server.Auth.ClientId, Scopes = server.Auth.Scopes } };
		await using var manager = new SlowManager(); await manager.InitializeAsync([server]);
		var builder = new NeverBuild(); var executor = new PromptExecutor(builder, NullOrchestrationReporter.Instance, DefaultPromptFormatter.Instance,
			NullLogger<PromptExecutor>.Instance, mcpResolver: manager);
		var definition = OrchestrationParser.ParseOrchestration("""{"name":"review","description":"test","steps":[{"name":"context","type":"Prompt","model":"test","mcps":["workiq"],"systemPrompt":"","userPrompt":"Find context"}]}""", [server]);
		var result = await executor.ExecuteAsync((PromptOrchestrationStep)definition.Steps.Single(), new() { OrchestrationInfo = new("review", "1", "run", DateTimeOffset.UtcNow) });
		result.ErrorCategory.Should().Be(StepErrorCategory.McpAdmission); manager.Attempts.Should().Be(2); builder.Starts.Should().Be(0);
		using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
		Func<Task> abort = () => manager.AdmitAsync(Request, [server], cancelled.Token);
		await abort.Should().ThrowAsync<OperationCanceledException>();
	}
	private sealed class SlowManager() : McpManager(NullLogger<McpManager>.Instance, new() { ToolDiscoveryProbeTimeoutSeconds = 1 })
	{
		public int Attempts;
		protected override Task StartProxyAsync(Engine.Mcp[] servers, CancellationToken token) => Task.CompletedTask;
		protected override async Task<string[]> ListAdmissionToolsAsync(string name, CancellationToken token)
		{ Attempts++; await Task.Delay(Timeout.Infinite, token); return []; }
	}
	private sealed class NeverBuild : AgentBuilder
	{
		public int Starts;
		public override AgentProviderCapabilities GetCapabilities() => AgentProviderCapabilities.All("copilot");
		public override Task<IAgent> BuildAgentAsync(CancellationToken cancellationToken = default) { Starts++; throw new NotSupportedException(); }
		public override Task<IAgent> BuildAgentAsync(AgentBuildConfig config, CancellationToken cancellationToken = default) => BuildAgentAsync(cancellationToken);
	}
	private sealed class Identity : IInboxIdentity
	{
		public int Interactions; public bool NeedsLogin; public bool Blocked; public string Account = "account-1";
		public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public InboxAccount? SelectedAccount(RemoteMcp server) => NeedsLogin ? null : new(Account, "Test identity");
		public Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token) => Blocked ? throw new AuthFailure("PolicyBlocked", "AADSTS53003", "test-correlation") :
			NeedsLogin ? throw new AuthFailure("SignInRequired") : Task.FromResult(new InboxAccount(Account, "Test identity"));
		public async Task ConnectAsync(RemoteMcp server, CancellationToken token) { Interlocked.Increment(ref Interactions); await Finish.Task.WaitAsync(token); NeedsLogin = false; }
	}
	public void Dispose() => Directory.Delete(_root, true);
}
