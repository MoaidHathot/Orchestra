using System.Text;
using System.Text.Json;
using System.Net;
using Azure.Core;
using Azure.Identity;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Engine;
using Orchestra.Host.Mcp;
using Orchestra.Watchers.Runtime;
using Orchestra.Watchers.Models;
using Microsoft.AspNetCore.Builder;
using ModelContextProtocol.Client;
using Xunit;

namespace Orchestra.Host.Tests;

public class EntraMcpConnectionTests : IDisposable
{
	private readonly string _directory = Directory.CreateTempSubdirectory("orchestra-entra-test-").FullName;
	private const string Entry = """
		{"name":"work","type":"remote","endpoint":"https://example.test/mcp","allowedTools":["ask","retrieve"],
		 "auth":{"type":"entra","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555","scopes":["resource/read"]}}
		""";
	private static RemoteMcp Parse(string entry = Entry) => (RemoteMcp)OrchestrationParser.ParseMcps("{\"mcps\":[" + entry + "]}").Single();

	[Fact]
	public async Task DetachedAgentCannotIgnoreAuth_AndHostCanStartBeforeFirstSignIn()
	{
		var server = Parse();
		var require = () => server.EnsureAgentReady();
		require.Should().Throw<InvalidOperationException>();
		await using var manager = new McpManager(NullLogger<McpManager>.Instance);
		await manager.InitializeAsync([server]); // example.test is deliberately unreachable
		var route = (RemoteMcp)manager.Resolve([server]).Single();
		route.RequiresHost.Should().BeFalse();
		new Uri(route.Endpoint).IsLoopback.Should().BeTrue();
		route.Headers.Should().BeEmpty();
	}

	[Fact]
	public void InlineAuthIsRejectedRatherThanIgnored()
	{
		var read = () => OrchestrationParser.ParseOrchestration("{\"name\":\"test\",\"description\":\"fixture\",\"mcps\":[" + Entry + "],\"steps\":[]}", []);
		read.Should().Throw<JsonException>().WithMessage("*orchestra.mcp.json*");
	}

	[Theory]
	[InlineData("https://example.test/mcp", "http://example.test/mcp")]
	[InlineData("https://example.test/mcp", "https://example.test/mcp?token=anything")]
	[InlineData("https://example.test/mcp", "https://{{param.host}}/mcp")]
	[InlineData("\"type\":\"entra\"", "\"type\":\"unknown\"")]
	[InlineData("\"type\":\"entra\"", "\"type\":\"entra\",\"clientSecret\":\"unused\"")]
	[InlineData("\"type\":\"entra\"", "\"type\":\"entra\",\"redirectUri\":\"https://example.test/\"")]
	[InlineData("\"type\":\"remote\"", "\"type\":\"local\"")]
	[InlineData("\"type\":\"remote\"", "\"type\":\"remote\",\"headers\":{\"Authorization\":\"conflict\"}")]
	[InlineData("[\"ask\",\"retrieve\"]", "[\"*\"]")]
	[InlineData("[\"ask\",\"retrieve\"]", "[]")]
	public void InvalidManagedDefinitionsFailClosed(string before, string after)
	{
		var parse = () => Parse(Entry.Replace(before, after));
		parse.Should().Throw<JsonException>();
	}

	[Fact]
	public async Task FreshCredentialRestoresAccount_SilentRequestsGetFreshTokens_AndTargetChangeRequiresConnect()
	{
		var server = Parse();
		var requested = new TokenRequestContext(server.Auth!.Scopes);
		var mock = new RecordingCredential();
		var creations = new List<InteractiveBrowserCredentialOptions>();
		EntraMcpCredentials NewStore() => new(_directory, o => { creations.Add(o); return mock; });
		var notConnected = NewStore().OpenSilent(server);
		Func<Task> missing = async () => await notConnected.GetTokenAsync(requested, default);
		await missing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*orchestra mcp connect work*");
		creations.Should().BeEmpty();
		await NewStore().ConnectAsync(server, default);
		var first = await notConnected.GetTokenAsync(requested, default);
		var restarted = NewStore().OpenSilent(server);
		var next = await restarted.GetTokenAsync(requested, default);
		next.Token.Should().NotBe(first.Token, "each request must delegate refresh to the SDK");
		mock.InteractiveStarts.Should().Be(1);
		creations.Should().OnlyContain(o => o.DisableAutomaticAuthentication && !o.TokenCachePersistenceOptions.UnsafeAllowUnencryptedStorage);
		creations.Last().AuthenticationRecord.Username.Should().Be("fixture@example.test");
		creations.Select(o => o.TokenCachePersistenceOptions.Name).Distinct().Should().ContainSingle();
		var record = await File.ReadAllTextAsync(Directory.GetFiles(_directory).Single());
		record.Should().NotContain(first.Token).And.NotContain(next.Token);
		foreach (var changed in new[] { Entry.Replace("example.test", "other.test"), Entry.Replace("/read", "/write"), Entry.Replace("555555555555", "666666666666"), Entry.Replace("10000000", "20000000") })
		{
			var separate = NewStore().OpenSilent(Parse(changed));
			Func<Task> use = async () => await separate.GetTokenAsync(requested, default);
			await use.Should().ThrowAsync<InvalidOperationException>().WithMessage("*orchestra mcp connect work*");
		}
		mock.InteractiveStarts.Should().Be(1);
	}

	[Fact]
	public async Task CancelledReconnectKeepsThePreviousAccountAndCorruptRecordFailsWithoutPrompting()
	{
		var mock = new RecordingCredential();
		var store = new EntraMcpCredentials(_directory, _ => mock);
		var server = Parse();
		await store.ConnectAsync(server, default);
		var path = Directory.GetFiles(_directory).Single();
		var saved = await File.ReadAllTextAsync(path);
		Func<Task> cancelled = () => store.ConnectAsync(server, new CancellationToken(canceled: true));
		await cancelled.Should().ThrowAsync<OperationCanceledException>();
		(await File.ReadAllTextAsync(path)).Should().Be(saved);
		await File.WriteAllTextAsync(path, "not valid JSON");
		Func<Task> silent = async () => await store.OpenSilent(server).GetTokenAsync(new(server.Auth!.Scopes), default);
		await silent.Should().ThrowAsync<InvalidOperationException>().WithMessage("*orchestra mcp connect work*");
		mock.InteractiveStarts.Should().Be(1);
	}

	[Fact]
	public async Task WatcherFetch_UsesExplicitSignInThenOneAutoApprovalForBothTools()
	{
		var server = Parse(Entry.Replace("\"type\":\"entra\"", "\"type\":\"entra\",\"approvalInbox\":true"));
		var identity = new RecordingCredential(); var credentials = new EntraMcpCredentials(_directory, _ => identity);
		using var inbox = new AuthenticationInbox(_directory, credentials, NullLogger<AuthenticationInbox>.Instance, new string('a', 64), TimeSpan.FromSeconds(25));
		inbox.SetAutoApprove(true, "fixture");
		await using var upstream = McpProxyToolIsolationTests.BuildTestMcpServer(0, ["ask", "retrieve", "other"]);
		var calls = 0;
		upstream.Use(async (http, next) =>
		{
			if (http.Request.Headers.ContainsKey("X-Orchestra-Watcher-Key") || !http.Request.Headers.Authorization.ToString().StartsWith("Bearer fake-access-token-", StringComparison.Ordinal))
			{ http.Response.StatusCode = 403; return; }
			Interlocked.Increment(ref calls); await next();
		});
		await upstream.StartAsync();
		await using var manager = new LoopbackManager(inbox, credentials, upstream.Urls.Single() + "/mcp");
		await manager.InitializeAsync([server]);
		var watcher = new PollScriptWatcher
		{
			Name = "assigned-prs", BaseDirectory = _directory, Schedule = new() { IntervalSeconds = 900 },
			Fetch = new() { ManagedMcp = server.Name, Shell = "pwsh", Script = """
				$ErrorActionPreference='Stop'; $binding=([Console]::In.ReadToEnd() | ConvertFrom-Json).managedMcp
				$items=foreach ($tool in 'ask','retrieve') {
				  $result=Invoke-RestMethod -Uri $binding.url -Method Post -NoProxy -MaximumRedirection 0 -ContentType 'application/json' -Headers @{'X-Orchestra-Watcher-Key'=$binding.key} -Body (@{name=$tool;arguments=@{}} | ConvertTo-Json -Compress)
				  @{id=$result.content[0].text}
				}
				@{protocolVersion='1';items=@($items);cursor='next'} | ConvertTo-Json -Depth 4 -Compress
				""" },
		};
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
		var challenge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		inbox.Notification += alert => { if (alert.State == "AwaitingSignIn") challenge.TrySetResult(); };
		var run = new WatcherFetcherFactory(manager).Create(watcher).RunAsync(watcher, WatcherFetchRequest.Create(watcher, null, []), deadline.Token);
		await challenge.Task.WaitAsync(deadline.Token);
		identity.InteractiveStarts.Should().Be(0); calls.Should().Be(0);
		var pending = inbox.Snapshot().Pending.Single(); pending.Requester.Workflow.Should().Be("Watcher: assigned-prs");
		(await inbox.DecideAsync(pending.Id, pending.Group!, "sign-in", deadline.Token)).Should().BeTrue();
		var result = await run;
		result.Succeeded.Should().BeTrue(result.FailureReason);
		result.Output!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).Should().Equal("Result from ask", "Result from retrieve");
		result.Output["cursor"]!.GetValue<string>().Should().Be("next");
		identity.InteractiveStarts.Should().Be(1);
		var history = inbox.Snapshot().History;
		history.Where(e => e.Request.State == "Ready").Should().ContainSingle().Which.Request.Decision.Should().Be("AutoApproved");
		history.Where(e => e.Request.Tool is not null && e.Request.State == "TokenAcquiredSilently").Select(e => e.Request.Tool).Distinct().Should().BeEquivalentTo(["ask", "retrieve"]);

		var countBeforeDeny = calls;
		inbox.SetAutoApprove(false, "fixture");
		var approval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		inbox.Notification += alert => { if (alert.State == "AwaitingApproval") approval.TrySetResult(); };
		var denied = new ScriptWatcherFetcher(manager).RunAsync(watcher, WatcherFetchRequest.Create(watcher, null, []), deadline.Token);
		await approval.Task.WaitAsync(deadline.Token); pending = inbox.Snapshot().Pending.Single();
		await inbox.DecideAsync(pending.Id, pending.Group!, "deny", deadline.Token);
		(await denied).Succeeded.Should().BeFalse(); calls.Should().Be(countBeforeDeny);
	}

	[Fact]
	public async Task WatcherChannel_IsLimitedToOneEnrolledConnectionAndOnePoll()
	{
		var server = Parse(Entry.Replace("\"type\":\"entra\"", "\"type\":\"entra\",\"approvalInbox\":true"));
		var credentials = new EntraMcpCredentials(_directory, _ => throw new InvalidOperationException("must not acquire credentials"));
		using var inbox = new AuthenticationInbox(_directory, credentials, NullLogger<AuthenticationInbox>.Instance, new string('a', 64), TimeSpan.FromSeconds(20));
		await using var manager = new McpManager(NullLogger<McpManager>.Instance, inbox: inbox, credentials: credentials);
		await manager.InitializeAsync([server]);
		IWatcherMcpBroker broker = manager;
		PollCommandWatcher EntryFor(string name) => new() { Name = "poll", Schedule = new() { IntervalSeconds = 60 }, Fetch = new() { Command = "unused", ManagedMcp = name } };
		broker.Invoking(b => b.Open(EntryFor("unknown"), default)).Should().Throw<McpAdmissionException>();
		using var channel = broker.Open(EntryFor(server.Name), default);
		var binding = channel.Binding(); var key = binding["key"]!.GetValue<string>();
		using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
		async Task<HttpStatusCode> Call(string json, string? ticket, bool fromBrowser = false)
		{
			using var req = new HttpRequestMessage(HttpMethod.Post, binding["url"]!.GetValue<string>()) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
			if (ticket != null) req.Headers.Add("X-Orchestra-Watcher-Key", ticket);
			if (fromBrowser) req.Headers.Add("Origin", "https://example.test");
			using var response = await client.SendAsync(req); return response.StatusCode;
		}
		const string ask = """{"name":"ask","arguments":{}}""";
		(await Call(ask, null)).Should().Be(HttpStatusCode.Forbidden);
		(await Call(ask, key, fromBrowser: true)).Should().Be(HttpStatusCode.Forbidden);
		(await Call("""{"name":"ASK"}""", key)).Should().Be(HttpStatusCode.Forbidden);
		(await Call("""{"name":"ask","server":"sibling"}""", key)).Should().Be(HttpStatusCode.BadRequest);
		inbox.Snapshot().History.Should().BeEmpty("an invalid call must not start admission");
		var signIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		inbox.Notification += alert => { if (alert.State == "AwaitingSignIn") signIn.TrySetResult(); };
		var pending = Call(ask, key);
		await signIn.Task.WaitAsync(TimeSpan.FromSeconds(5));
		channel.Dispose();
		(await pending).Should().BeOneOf(HttpStatusCode.RequestTimeout, HttpStatusCode.Forbidden);
		(await Call(ask, key)).Should().Be(HttpStatusCode.Forbidden);
		inbox.Snapshot().Pending.Should().BeEmpty();
	}

	[Fact]
	public async Task ApprovedLease_CallsRealMcpTransport_AuditsRefreshAndStopsOnRevocation()
	{
		var server = Parse(Entry.Replace("\"type\":\"entra\"", "\"type\":\"entra\",\"approvalInbox\":true"));
		var fakeIdentity = new RecordingCredential(); var credentials = new EntraMcpCredentials(_directory, _ => fakeIdentity);
		await credentials.ConnectAsync(server, default); // Fake public client, no identity provider or real tokens.
		using var inbox = new AuthenticationInbox(_directory, credentials, NullLogger<AuthenticationInbox>.Instance, new string('a', 64), TimeSpan.FromSeconds(20));
		await using var upstream = McpProxyToolIsolationTests.BuildTestMcpServer(0, ["ask", "retrieve", "other"]);
		int authenticated = 0;
		upstream.Use(async (http, next) =>
		{
			if (!http.Request.Headers.Authorization.ToString().StartsWith("Bearer fake-access-token-", StringComparison.Ordinal) || http.Request.Headers.ContainsKey("X-Orchestra-Mcp-Lease"))
			{ http.Response.StatusCode = 401; return; }
			Interlocked.Increment(ref authenticated); await next();
		});
		await upstream.StartAsync();
		try
		{
			await using var manager = new LoopbackManager(inbox, credentials, upstream.Urls.Single() + "/mcp");
			await manager.InitializeAsync([server]); var route = manager.Resolve([server]).Single();
			var request = new McpStepRequester("review", "1", "run-1", "context", "scheduler", "Get review context", "review.yaml", "hash");
			var admission = manager.AdmitAsync(request, [server], default);
			var pending = inbox.Snapshot().Pending.Single(); await inbox.DecideAsync(pending.Id, pending.Group!, "remember", default);
			using var lease = (await admission)!; var bound = (RemoteMcp)lease.Bind(route);
			using var http = new HttpClient(); (await http.GetAsync(bound.Endpoint)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
			(await http.GetAsync(bound.Endpoint[..bound.Endpoint.LastIndexOf('/')])).StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
			await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(bound.Endpoint), AdditionalHeaders = bound.Headers, TransportMode = HttpTransportMode.StreamableHttp }));
			(await client.ListToolsAsync()).Select(t => t.Name).Should().BeEquivalentTo(["ask", "retrieve"]);
			(await client.CallToolAsync("ask")).IsError.Should().NotBe(true);
			authenticated.Should().BeGreaterThan(1);
			inbox.Snapshot().History.Should().Contain(e => e.Request.State == "TokenAcquiredSilently" && e.Request.Requester.RunId == "run-1");
			// The upstream MCP client is shared. Token requests during a tool call must carry
			// the CURRENT downstream step, not the execution context of the first initialize.
			using var second = (await manager.AdmitAsync(request with { RunId = "run-2" }, [server], default))!;
			var otherRoute = (RemoteMcp)second.Bind(route);
			await using var otherClient = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(bound.Endpoint), AdditionalHeaders = otherRoute.Headers, TransportMode = HttpTransportMode.StreamableHttp }));
			var lastSeq = inbox.Snapshot().History[0].Sequence;
			(await Task.WhenAll(client.CallToolAsync("ask").AsTask(), otherClient.CallToolAsync("retrieve").AsTask())).Should().OnlyContain(r => r.IsError != true);
			inbox.Snapshot().History.Where(e => e.Sequence > lastSeq && e.Request.State == "TokenAcquiredSilently" && e.Request.Tool is not null)
				.Select(e => e.Request.Requester.RunId + ":" + e.Request.Tool).Distinct().Should().BeEquivalentTo(["run-1:ask", "run-2:retrieve"]);
			inbox.Revoke(inbox.Snapshot().Rules.Single().Id);
			using var replay = new HttpRequestMessage(HttpMethod.Get, bound.Endpoint);
			foreach (var pair in bound.Headers) replay.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
			(await http.SendAsync(replay)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
			fakeIdentity.InteractiveStarts.Should().Be(1);
		}
		finally { await upstream.StopAsync(); }
	}
	private sealed class LoopbackManager(AuthenticationInbox inbox, EntraMcpCredentials credentials, string fixture)
		: McpManager(NullLogger<McpManager>.Instance, inbox: inbox, credentials: credentials)
	{
		internal override string TransportEndpoint(RemoteMcp definition) => fixture;
	}
	private sealed class RecordingCredential : InteractiveBrowserCredential
	{
		public int InteractiveStarts { get; private set; }
		private int _requests;
		public override Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext request, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			InteractiveStarts++;
			using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
				{"version":"1.0","username":"fixture@example.test","authority":"https://login.microsoftonline.com/","homeAccountId":"fixture.tenant","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555"}
				"""));
			return Task.FromResult(AuthenticationRecord.Deserialize(stream, token));
		}
		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken token) =>
			ValueTask.FromResult(new AccessToken($"fake-access-token-{Interlocked.Increment(ref _requests)}", DateTimeOffset.UtcNow.AddMinutes(5)));
	}
	public void Dispose() => Directory.Delete(_directory, recursive: true);
}
