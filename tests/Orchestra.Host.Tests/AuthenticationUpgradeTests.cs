using Azure.Core;
using Azure.Identity;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Engine;
using Orchestra.Host.Mcp;
using Xunit;

namespace Orchestra.Host.Tests;

public sealed class AuthenticationUpgradeTests : IDisposable
{
	// Independent 0.19.8 fixtures. The endpoint's spelling, redirect without a trailing slash,
	// duplicated/reordered scopes and reordered tools exercise both legacy canonicalization rules.
	private const string Cache = "Orchestra-MCP-0a5b40c00829e7011044555b748d4b767cdb926a584d49435d63c9b61989b562";
	private const string Scope = "e0997dddbab9b29c03fd3f8348d87928370fae53bebf3c153be390692fe7d615";
	private const string Original = "0fedcba9876543210011223344556677";
	private const string Abandoned = "12345678123412341234123456789012";
	private const string Tenant = "11111111-2222-3333-4444-555555555555";
	private const string Client = "10000000-0000-0000-0000-000000000001";
	private const string Endpoint = "https://Work.Example.Test:443/mcp";
	private const string Record = """
		{"version":"1.0","username":"fixture@example.test","authority":"https://login.microsoftonline.com/","homeAccountId":"fixture.tenant","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555"}
		""";
	private readonly string _root = Directory.CreateTempSubdirectory("orchestra-upgrade-").FullName;
	private readonly DateTimeOffset _expires = DateTimeOffset.UtcNow.AddDays(3);
	private static readonly McpStepRequester Request = new("review", "1", "new-run", "context", "manual",
		"Read review context", "reviews/review.yaml", "document-v1");
	private static RemoteMcp Server(string name = "workiq", string endpoint = Endpoint, string redirect = "http://localhost:8412",
		string tenant = Tenant, string client = Client, string[]? scopes = null, string[]? tools = null) => new()
		{
			Name = name,
			Endpoint = endpoint,
			Type = McpType.Remote,
			Headers = [],
			AllowedTools = tools ?? ["retrieve", "ask"],
			Auth = new()
			{
				Type = "entra",
				ClientId = Guid.Parse(client),
				TenantId = Guid.Parse(tenant),
				RedirectUri = redirect,
				ApprovalInbox = true,
				Scopes = scopes ?? ["api://contoso/retrieve", "api://contoso/read", "api://contoso/read"]
			}
		};

	private AuthenticationInbox Open(IInboxIdentity identity) => new(_root, identity, NullLogger<AuthenticationInbox>.Instance,
		new string('a', 64), TimeSpan.FromSeconds(5));
	private static Task<string[]> Discover(CancellationToken ct) => Task.FromResult(new[] { "ask", "retrieve" });
	private SqliteConnection Database()
	{
		var dir = Directory.CreateDirectory(Path.Combine(_root, "authentication-inbox"));
		var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "audit.db"), Pooling = false }.ToString());
		db.Open();
		return db;
	}

	private void Seed(bool auto = false, string? expires = null)
	{
		using var db = Database();
		using var cmd = db.CreateCommand();
		cmd.CommandText = """
			CREATE TABLE events(seq INTEGER PRIMARY KEY, id TEXT NOT NULL, at TEXT NOT NULL, data TEXT NOT NULL);
			CREATE INDEX events_by_request ON events(id,seq);
			CREATE TABLE rules(id TEXT PRIMARY KEY, request TEXT NOT NULL, expires TEXT NOT NULL);
			CREATE TABLE approval_mode(seq INTEGER PRIMARY KEY, at TEXT NOT NULL, enabled INTEGER NOT NULL, reviewer TEXT NOT NULL);
			INSERT INTO events VALUES (5,$id,$created,json_set($data,'$.state','AwaitingApproval'));
			INSERT INTO events VALUES (9,$id,$at,$data);
			INSERT INTO events VALUES (11,$abandoned,$at,json_set($data,'$.id',$abandoned,'$.state','AwaitingSignIn','$.group','stale'));
			INSERT INTO rules VALUES ($scope,$id,$expires);
			INSERT INTO approval_mode VALUES (1,$created,1,'older-operator'), (2,$at,$enabled,'original-operator');
			""";
		var at = _expires.AddDays(-30);
		var created = at.AddMinutes(-7).ToString("O");
		cmd.Parameters.AddWithValue("$id", Original);
		cmd.Parameters.AddWithValue("$abandoned", Abandoned);
		cmd.Parameters.AddWithValue("$scope", Scope);
		cmd.Parameters.AddWithValue("$expires", expires ?? _expires.ToString("O"));
		cmd.Parameters.AddWithValue("$at", at.ToString("O"));
		cmd.Parameters.AddWithValue("$created", created);
		cmd.Parameters.AddWithValue("$enabled", auto);
		cmd.Parameters.AddWithValue("$data", $$"""
			{"id":"{{Original}}","created":"{{created}}","requester":{"workflow":"review","version":"1","runId":"original-run","step":"context",
			"trigger":"scheduler","purpose":"Read review context","sourcePath":"reviews/review.yaml","definitionHash":"document-v1"},
			"server":"workiq","endpoint":"{{Endpoint}}","tenant":"{{Tenant}}","client":"{{Client}}","scopes":["api://contoso/read","api://contoso/retrieve"],
			"tools":["ask","retrieve"],"state":"Ready","account":"Old display","decision":"OperatorRemembered","reviewedBy":"original-operator",
			"grantRequestId":"{{Original}}","unknown":"discard-this-field"}
			""");
		cmd.ExecuteNonQuery();
	}

	[Fact]
	public async Task FirstOpenRestoresTheExistingSdkCacheModeHistoryAndExactGrantWithoutResettingItsExpiry()
	{
		Seed(auto: true);
		var record = Path.Combine(_root, Cache + ".account.json");
		await File.WriteAllTextAsync(record, Record);
		var sdk = new SilentCredential();
		var options = new List<InteractiveBrowserCredentialOptions>();
		EntraMcpCredentials Credentials() => new(_root, o => { options.Add(o); return sdk; });
		using (var inbox = Open(Credentials()))
		{
			var snapshot = inbox.Snapshot();
			snapshot.AutoApprove.Should().BeTrue();
			snapshot.Pending.Should().BeEmpty();
			snapshot.History.Select(r => r.Sequence).Should().Equal(12, 11, 9, 5);
			snapshot.History[0].Request.Should().Match<InboxRequest>(r => r.Id == Abandoned && r.State == "Interrupted" && r.Group == null);
			(await inbox.DecideAsync(Abandoned, "stale", "sign-in", default)).Should().BeFalse();
			var history = inbox.Snapshot(11).History;
			history[0].At.Should().Be(_expires.AddDays(-30));
			history[0].Request.ReviewedBy.Should().Be("original-operator");
			snapshot.Rules.Single().Expires.Should().Be(_expires);
			options.Should().BeEmpty();
			using var admitted = await inbox.AuthorizeAsync(Request, Server(), Discover, default);
			admitted.Request.Decision.Should().Be("SavedRule", "a matching grant takes precedence over bulk approval");
			admitted.GrantId.Should().Be(Original);
			admitted.Request.Requester.Should().Be(Request);
			admitted.Request.Account.Should().Be("fixture@example.test");
			var rule = inbox.Snapshot().Rules.Single();
			rule.Id.Should().Be(Original);
			rule.Expires.Should().Be(_expires);
			rule.Scope.Should().BeEquivalentTo(history[0].Request);
			using var automatic = await inbox.AuthorizeAsync(Request with { DefinitionHash = null }, Server(), Discover, default);
			automatic.Request.Decision.Should().Be("AutoApproved");
			automatic.Request.ReviewedBy.Should().Be("original-operator");
			inbox.SetAutoApprove(false, "operator");
		}
		using (var inbox = Open(Credentials()))
		{
			inbox.Snapshot().AutoApprove.Should().BeFalse();
			using var admitted = await inbox.AuthorizeAsync(Request, Server(), Discover, default);
			admitted.GrantId.Should().Be(Original);
			inbox.IsValid(admitted, Server()).Should().BeTrue();
			inbox.Revoke(Original, "new-operator").Should().BeTrue();
			inbox.Snapshot().History[0].Request.Should().Match<InboxRequest>(r => r.State == "RuleRevoked" && r.ReviewedBy == "new-operator" && r.Id == Original);
			inbox.IsValid(admitted, Server()).Should().BeFalse();
		}
		using var reopened = Open(Credentials());
		reopened.Snapshot().Rules.Should().BeEmpty();
		reopened.Snapshot().History.Count(e => e.Request.State == "Interrupted").Should().Be(1);
		await ExpectReview(reopened, Request, Server());
		sdk.Acquisitions.Should().Be(3);
		options.Should().HaveCount(2).And.OnlyContain(o => o.DisableAutomaticAuthentication &&
			o.TokenCachePersistenceOptions.Name == Cache && !o.TokenCachePersistenceOptions.UnsafeAllowUnencryptedStorage &&
			o.AuthenticationRecord.HomeAccountId == "fixture.tenant");
		(await File.ReadAllTextAsync(record)).Should().Be(Record);
		Directory.GetFiles(_root).Should().Equal(record);
		System.Text.Json.JsonSerializer.Serialize(reopened.Snapshot()).Should().NotContain("discard-this-field").And.NotContain("fixture-token");
	}

	[Fact]
	public async Task LegacyScopeMustMatchEveryBindingAndCanBeRevokedBeforeAnAccountIsMatched()
	{
		Seed();
		var identity = new Identity { Account = "same-display-different-id" };
		using (var inbox = Open(identity))
		{
			inbox.Snapshot().AutoApprove.Should().BeFalse();
			await ExpectReview(inbox, Request, Server());
			identity.Account = "fixture.tenant";
			foreach (var server in new[] { Server(name: "alias"), Server(endpoint: "https://work.example.test/mcp"),
				Server(redirect: "http://localhost:8412/"), Server(tenant: Guid.NewGuid().ToString()), Server(client: Guid.NewGuid().ToString()),
				Server(scopes: ["api://contoso/read"]), Server(tools: ["ask"]), Server(tools: ["ask", "Retrieve"]) })
				await ExpectReview(inbox, Request, server);
			foreach (var r in new[] { Request with { SourcePath = null }, Request with { Workflow = "changed" }, Request with { Version = "2" },
				Request with { Step = "another" }, Request with { DefinitionHash = "edited" }, Request with { DefinitionHash = null },
				Request with { Purpose = "A different reason" } })
				await ExpectReview(inbox, r, Server());
			inbox.Snapshot().Rules.Single().Id.Should().Be(Original);
			inbox.Revoke(Original).Should().BeTrue();
		}
		using var reopened = Open(identity);
		await ExpectReview(reopened, Request, Server());
		identity.Acquisitions.Should().Be(0);
	}

	[Fact]
	public async Task LiveLeaseRequiresTheOriginalConnectionExactToolSetAndActiveLifetime()
	{
		using var inbox = Open(new Identity());
		inbox.SetAutoApprove(true, "operator");
		using var stop = new CancellationTokenSource();
		using var access = await inbox.AuthorizeAsync(Request, Server(), Discover, stop.Token);
		using var ambient = inbox.Enter(access);
		var calls = 0;
		Task<AccessToken> Acquire(string id, CancellationToken ct)
		{
			id.Should().Be("fixture.tenant");
			calls++;
			return Task.FromResult(new AccessToken("fixture-token", DateTimeOffset.UtcNow.AddMinutes(5)));
		}
		foreach (var other in new[] { Server(endpoint: "https://other.example.test/mcp"), Server(tools: ["ask"]),
			Server(redirect: "http://localhost:8412/"), Server(scopes: ["api://contoso/write"]) })
		{
			Func<Task> rejected = () => inbox.BackendTokenAsync(other, Acquire, default);
			await rejected.Should().ThrowAsync<McpAdmissionException>();
		}
		inbox.Invoking(i => i.EnterTool("ASK")).Should().Throw<McpAdmissionException>();
		calls.Should().Be(0);
		using (inbox.EnterTool("ask"))
			await inbox.BackendTokenAsync(Server(tools: ["ask", "retrieve"]), Acquire, default);
		inbox.Snapshot().History[0].Request.Tool.Should().Be("ask");
		await stop.CancelAsync();
		Func<Task> late = () => inbox.BackendTokenAsync(Server(), Acquire, default);
		await late.Should().ThrowAsync<McpAdmissionException>();
		calls.Should().Be(1);
	}

	[Fact]
	public async Task RevokingWhileDiscoveryRunsPreventsReadyAndRetainsTheGrantReference()
	{
		using var inbox = Open(new Identity());
		var discovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var finish = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
		var admission = inbox.AuthorizeAsync(Request, Server(), ct => { discovery.SetResult(); return finish.Task.WaitAsync(ct); }, default);
		var row = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(row.Id, row.Group!, "remember", default, "first-operator");
		await discovery.Task.WaitAsync(TimeSpan.FromSeconds(5));
		inbox.Revoke(row.Id, "second-operator").Should().BeTrue();
		finish.SetResult(["ask", "retrieve"]);
		await admission.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>().WithMessage("*AdmissionChanged*");
		var history = inbox.Snapshot().History;
		history.Should().NotContain(e => e.Request.State == "Ready");
		history[0].Request.GrantRequestId.Should().Be(row.Id);
		history[0].Request.ReviewedBy.Should().Be("first-operator");
		history.Should().Contain(e => e.Request.State == "RuleRevoked" && e.Request.ReviewedBy == "second-operator");
	}

	[Fact]
	public async Task SwitchingAccountsCannotReuseAnExistingUpstreamSessionEvenWithAutomaticApproval()
	{
		var identity = new Identity();
		using var inbox = Open(identity);
		inbox.SetAutoApprove(true, "operator");
		await using var manager = new DiscoveryManager(inbox);
		var server = Server();
		await manager.InitializeAsync([server]);
		using var first = await manager.AdmitAsync(Request, [server], default);
		identity.Account = "other.tenant";
		Func<Task> attempt = () => manager.AdmitAsync(Request with { RunId = "later" }, [server], default);
		await attempt.Should().ThrowAsync<McpAdmissionException>().WithMessage("*Restart the host*");
		inbox.Snapshot().History[0].Request.State.Should().Be("AccountChanged");
		manager.Discoveries.Should().Be(1);
	}

	[Fact]
	public async Task LaterApprovalCannotPublishAStepWhoseFirstGrantWasRevoked()
	{
		using var inbox = Open(new Identity());
		await using var manager = new DiscoveryManager(inbox);
		Engine.Mcp[] servers = [Server(), Server(name: "other")];
		await manager.InitializeAsync(servers);
		var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		inbox.Notification += alert => { if (alert.Server == "other") next.TrySetResult(); };
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var work = manager.AdmitAsync(Request, servers, timeout.Token);
		var first = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(first.Id, first.Group!, "remember", timeout.Token);
		await next.Task.WaitAsync(timeout.Token);
		inbox.Revoke(first.Id).Should().BeTrue();
		var other = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(other.Id, other.Group!, "allow-once", timeout.Token);
		await work.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>().WithMessage("*AdmissionChanged*");
		var pending = manager.AdmitAsync(Request, servers, timeout.Token);
		var stale = inbox.Snapshot().Pending.Single();
		await manager.StopAsync();
		await pending.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
		(await inbox.DecideAsync(stale.Id, stale.Group!, "remember", default)).Should().BeFalse();
		inbox.Snapshot().Rules.Should().BeEmpty();
	}

	private sealed class DiscoveryManager(AuthenticationInbox inbox) : McpManager(NullLogger<McpManager>.Instance, inbox: inbox)
	{
		public int Discoveries;
		protected override Task StartProxyAsync(Engine.Mcp[] servers, CancellationToken token) => Task.CompletedTask;
		protected override Task<string[]> ListAdmissionToolsAsync(string name, CancellationToken token)
		{
			Discoveries++;
			return Discover(token);
		}
	}

	[Fact]
	public async Task FailedUpgradeRollsBackAndRetryHonorsAnExpiredGrant()
	{
		Seed(expires: "bad date");
		using var inbox = Open(new Identity());
		inbox.Invoking(i => i.Snapshot()).Should().Throw<FormatException>();
		using (var db = Database())
		using (var cmd = db.CreateCommand())
		{
			cmd.CommandText = "SELECT COUNT(*) FROM audit";
			cmd.ExecuteScalar().Should().Be(0L);
			cmd.CommandText = "UPDATE rules SET expires=$past";
			cmd.Parameters.AddWithValue("$past", DateTimeOffset.UtcNow.AddDays(-2).ToString("O"));
			cmd.ExecuteNonQuery().Should().Be(1);
		}
		inbox.Snapshot().Rules.Should().BeEmpty();
		inbox.Snapshot().History.Should().HaveCount(4);
		await ExpectReview(inbox, Request, Server());
	}

	private static async Task ExpectReview(AuthenticationInbox inbox, McpStepRequester request, RemoteMcp server)
	{
		var work = inbox.AuthorizeAsync(request, server, Discover, default);
		var pending = inbox.Snapshot().Pending.Single();
		pending.State.Should().Be("AwaitingApproval");
		if (request.DefinitionHash is null)
			(await inbox.DecideAsync(pending.Id, pending.Group!, "remember", default)).Should().BeFalse();
		(await inbox.DecideAsync(pending.Id, pending.Group!, "deny", default)).Should().BeTrue();
		await work.Invoking(t => t).Should().ThrowAsync<McpAdmissionException>().WithMessage("*Denied*");
	}

	private sealed class Identity : IInboxIdentity
	{
		public string Account = "fixture.tenant";
		public int Acquisitions;
		public InboxAccount SelectedAccount(RemoteMcp server) => new(Account, "Old display");
		public Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token) { Acquisitions++; return Task.FromResult(SelectedAccount(server)); }
		public Task ConnectAsync(RemoteMcp server, CancellationToken token) => throw new InvalidOperationException("Unexpected interactive sign-in");
	}

	private sealed class SilentCredential : InteractiveBrowserCredential
	{
		public int Acquisitions;
		public override Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext request, CancellationToken token) =>
			throw new InvalidOperationException("Unexpected interactive sign-in");
		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken token)
		{
			Acquisitions++;
			return ValueTask.FromResult(new AccessToken("fixture-token", DateTimeOffset.UtcNow.AddMinutes(5)));
		}
	}

	public void Dispose() => Directory.Delete(_root, true);
}
