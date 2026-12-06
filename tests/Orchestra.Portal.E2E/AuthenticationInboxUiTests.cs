using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Orchestra.Engine;
using Orchestra.Host.Hosting;
using Orchestra.Host.Registry;
using Orchestra.Host.Mcp;
using Xunit;

namespace Orchestra.Portal.E2E;

[Trait("Category", "E2E")]
[Collection("inbox-isolated-environment")]
public class AuthenticationInboxUiTests
{
	[Fact]
	public async Task ConnectionTestUsesInboxSignIn_AndOperatorCanAutoApprovePendingAndFutureRequests()
	{
		var dir = Directory.CreateTempSubdirectory("orchestra-inbox-mode-").FullName;
		try
		{
			var configPath = Path.Combine(dir, "orchestra.json");
			File.WriteAllText(configPath, "{}");
			File.WriteAllText(Path.Combine(dir, "portal-onboarding.json"), "{\"showWelcome\":false}");
			await using var factory = new Factory(dir, managedRuns: true);
			factory.UseKestrel(0); using var http = factory.CreateClient();
			var inbox = factory.Services.GetRequiredService<AuthenticationInbox>();
			var profile = new PortalProfile(configPath, Path.Combine(dir, "local"));
			await using var instance = new PortalInstance();
			instance.Claim(profile, false, factory.Services.GetRequiredService<IHostApplicationLifetime>(), () => 0, inbox);
			instance.Ready([http.BaseAddress!.ToString()]);
			var launch = (await profile.LaunchPageAsync((await profile.ContactAsync(false, default))!, default))!;
			var sidecar = Path.Combine(dir, "orchestra.mcp.json");
			const string definitions = """
				{"mcps":[{"name":"workiq","type":"remote","endpoint":"https://work.example.test/mcp","allowedTools":["ask"],"auth":{"approvalInbox":true,"type":"entra","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555","scopes":["resource/read"]}},
				{"name":"external-helper","type":"local","command":"unused-fixture","arguments":[]}]}
				""";
			File.WriteAllText(sidecar, definitions);
			await factory.Services.GetRequiredService<McpManager>().InitializeAsync(OrchestrationParser.ParseMcps(definitions));
			factory.Identity.NoAccount = true;
			using var pw = await Playwright.CreateAsync();
			await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
			var page = await browser.NewPageAsync();
			await page.GotoAsync(new Uri(launch).AbsoluteUri, new() { WaitUntil = WaitUntilState.Commit });
			await page.WaitForURLAsync(http.BaseAddress.ToString());
			const string mode = "/api/auth-inbox/auto-approve";
			(await http.PutAsJsonAsync(mode, new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
			using (var foreign = new HttpRequestMessage(HttpMethod.Put, mode) { Content = JsonContent.Create(new { enabled = true }) })
			{
				foreign.Headers.Add("Origin", "https://unrelated.example.test");
				foreign.Headers.Add("X-Orchestra-Inbox-Session", await page.EvaluateAsync<string>("() => sessionStorage.getItem('orchestra.inbox.session')"));
				(await http.SendAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
			}
			inbox.Snapshot().AutoApprove.Should().BeFalse();

			await page.GetByRole(AriaRole.Button, new() { Name = "Settings", Exact = true }).ClickAsync();
			var settings = page.GetByRole(AriaRole.Dialog, new() { Name = "Orchestra workspace" });
			await settings.GetByRole(AriaRole.Tab, new() { Name = "Connections" }).ClickAsync();
			var test = settings.GetByRole(AriaRole.Button, new() { Name = "Test workiq" });
			await test.ClickAsync();
			await settings.GetByRole(AriaRole.Button, new() { Name = "Open authentication inbox" }).ClickAsync();
			var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Authentication inbox" });
			var signIn = dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in to workiq" });
			await signIn.WaitForAsync(); factory.Identity.Interactions.Should().Be(0);
			await signIn.ClickAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Allow once" }).WaitForAsync();
			await dialog.GetByText("Connections outside this inbox (1)").ClickAsync();
			await dialog.GetByText("external-helper.", new() { Exact = true }).WaitForAsync();
			await dialog.GetByText("Approval mode", new() { Exact = true }).ClickAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Enable auto-approve" }).ClickAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Turn off auto-approve" }).WaitForAsync();
			await dialog.GetByText("No pending requests.").WaitForAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Close authentication inbox" }).ClickAsync();
			await settings.GetByText("Connected: 1 tool available.").WaitForAsync();
			await test.ClickAsync(); // Host approves this one even with the inbox closed.
			await settings.GetByText("Connected: 1 tool available.").WaitForAsync();
			inbox.Snapshot().History.Where(e => e.Request.State == "Ready").Should().HaveCount(2).And.OnlyContain(e =>
				e.Request.Decision == "AutoApproved" && e.Request.ReviewedBy!.StartsWith("local-session:") && e.Request.Requester.Trigger == "Portal settings");
			factory.Identity.Interactions.Should().Be(1);
			await settings.GetByRole(AriaRole.Button, new() { Name = "Close workspace" }).ClickAsync();
			await page.GetByRole(AriaRole.Button, new() { Name = "Authentication inbox", Exact = true }).ClickAsync();
			await dialog.GetByText("Approval mode", new() { Exact = true }).ClickAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Turn off auto-approve" }).ClickAsync();
			await dialog.GetByText("Manual review", new() { Exact = true }).WaitForAsync();
			// A saved edit must not silently test the old route, or fall back to a detached credential.
			File.WriteAllText(sidecar, definitions.Replace("work.example.test", "changed.example.test"));
			(await http.PostAsync("/api/workspace/integrations/workiq/test", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
		}
		finally { await OnboardingUiTests.DeleteDirectoryAsync(dir); }
	}

	[Fact]
	public async Task CardAndExecution_ReviewOnlyThisRunsAccess_AndReturnToItsLiveStream()
	{
		var dir = Directory.CreateTempSubdirectory("orchestra-run-inbox-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "orchestra.json"), "{}");
			File.WriteAllText(Path.Combine(dir, "portal-onboarding.json"), "{\"showWelcome\":false}");
			await using var factory = new Factory(dir, managedRuns: true);
			factory.UseKestrel(0); using var http = factory.CreateClient();
			var inbox = factory.Services.GetRequiredService<AuthenticationInbox>();
			var profile = new PortalProfile(Path.Combine(dir, "orchestra.json"), Path.Combine(dir, "local"));
			await using var instance = new PortalInstance();
			var terminal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
			instance.Claim(profile, false, factory.Services.GetRequiredService<IHostApplicationLifetime>(), () => 0, inbox,
				(origin, code) => { origin.Should().Be(http.BaseAddress!.GetLeftPart(UriPartial.Authority)); terminal.SetResult(code); });
			instance.Ready([http.BaseAddress!.ToString()]);
			var servers = OrchestrationParser.ParseMcps("""{"mcps":[{"name":"workiq","type":"remote","endpoint":"https://work.example.test/mcp","allowedTools":["ask"],"auth":{"approvalInbox":true,"type":"entra","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555","scopes":["resource/read"]}}]}""");
			await factory.Services.GetRequiredService<McpManager>().InitializeAsync(servers);
			var registry = factory.Services.GetRequiredService<OrchestrationRegistry>();
			registry.GlobalMcps = servers;
			var wf = registry.RegisterFromJson("""{"name":"access-fixture","description":"fixture","steps":[{"name":"search","type":"Prompt","model":"fixture","systemPrompt":"","userPrompt":"Find context","mcps":["workiq"]}]}""");
			factory.Identity.NoAccount = true;
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
			var launcher = factory.Services.GetRequiredService<IChildOrchestrationLauncher>();
			var first = await launcher.LaunchAsync(new() { OrchestrationId = wf.Id, Mode = ChildLaunchMode.Async }, cts.Token);
			var second = await launcher.LaunchAsync(new() { OrchestrationId = wf.Id, Mode = ChildLaunchMode.Async }, cts.Token);
			try
			{
				(await http.GetAsync($"/api/auth-inbox/runs/{first.ExecutionId}/pending")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
				using var pw = await Playwright.CreateAsync();
				await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
				var page = await browser.NewPageAsync();
				await page.GotoAsync(http.BaseAddress.ToString());
				var plainCard = page.Locator(".orch-card").Filter(new() { HasText = first.ExecutionId });
				await plainCard.GetByText("Checking MCP access").WaitForAsync();
				await plainCard.GetByRole(AriaRole.Button, new() { Name = "Open authentication inbox" }).ClickAsync();
				using var foreignRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth-inbox/pairing");
				foreignRequest.Headers.Add("Origin", "http://localhost:5180");
				(await http.SendAsync(foreignRequest)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
				terminal.Task.IsCompleted.Should().BeFalse();
				var pairing = await page.RunAndWaitForResponseAsync(
					() => page.GetByRole(AriaRole.Button, new() { Name = "Show code in terminal" }).ClickAsync(),
					r => r.Url.EndsWith("/api/auth-inbox/pairing", StringComparison.Ordinal));
				using var response = System.Text.Json.JsonDocument.Parse(await pairing.BodyAsync());
				response.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("requestId");
				(await http.GetAsync("/api/auth-inbox")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
				var code = await terminal.Task.WaitAsync(cts.Token);
				var input = page.GetByLabel("Connection code");
				await input.FillAsync((code[0] == '0' ? '1' : '0') + code[1..]);
				await page.GetByRole(AriaRole.Button, new() { Name = "Connect tab" }).ClickAsync();
				await page.GetByRole(AriaRole.Alert).Filter(new() { HasText = "incorrect or expired" }).WaitForAsync();
				await input.FillAsync(code);
				await page.GetByRole(AriaRole.Button, new() { Name = "Connect tab" }).ClickAsync();
				await page.GetByRole(AriaRole.Button, new() { Name = "Sign in to workiq" }).WaitForAsync();
				await page.ReloadAsync(); // same tab keeps its reviewer session
				var card = page.Locator(".orch-card").Filter(new() { HasText = first.ExecutionId });
				await card.GetByText("Sign-in needed", new() { Exact = true }).WaitForAsync();
				await card.GetByRole(AriaRole.Button, new() { Name = "Open access-fixture" }).ClickAsync();
				var execution = page.GetByRole(AriaRole.Dialog, new() { Name = "Execution details" });
				await execution.GetByRole(AriaRole.Button, new() { Name = "search: Waiting for access" }).ClickAsync();
				await execution.GetByRole(AriaRole.Button, new() { Name = "Review access (1)" }).ClickAsync();
				var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Authentication inbox" });
				await dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in to workiq" }).ClickAsync();
				await dialog.GetByRole(AriaRole.Button, new() { Name = "Allow once" }).WaitForAsync();
				await Assertions.Expect(dialog).Not.ToContainTextAsync(second.ExecutionId);
				await dialog.GetByRole(AriaRole.Button, new() { Name = "Allow once" }).ClickAsync();
				(await first.Completion.WaitAsync(cts.Token)).Status.Should().Be(ExecutionStatus.Succeeded);
				await dialog.GetByText("No pending access requests for this run.").WaitForAsync();
				await dialog.GetByRole(AriaRole.Button, new() { Name = "Back to execution" }).ClickAsync();
				await execution.GetByRole(AriaRole.Button, new() { Name = "search: Completed" }).WaitForAsync();
				await Assertions.Expect(execution.Locator(".selected-step-header")).ToContainTextAsync("search");
				await Assertions.Expect(execution.Locator(".run-access-notice")).ToHaveCountAsync(0);
				await execution.GetByLabel("Close", new() { Exact = true }).ClickAsync();
				var otherCard = page.Locator(".orch-card").Filter(new() { HasText = second.ExecutionId });
				await otherCard.GetByText("Approval needed", new() { Exact = true }).WaitForAsync();
				await otherCard.GetByRole(AriaRole.Button, new() { Name = "Review access (1)" }).ClickAsync();
				await dialog.GetByRole(AriaRole.Button, new() { Name = "Deny" }).ClickAsync();
				(await second.Completion.WaitAsync(cts.Token)).Status.Should().Be(ExecutionStatus.Failed);
				factory.Agent.Starts.Should().Be(1);
			}
			finally { await cts.CancelAsync(); }
		}
		finally { await OnboardingUiTests.DeleteDirectoryAsync(dir); }
	}

	[Fact]
	public async Task FourRuns_WaitForOperator_ThenUseOnlyApprovedTools_AndAuditEachRun()
	{
		var dir = Directory.CreateTempSubdirectory("orchestra-inbox-browser-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "orchestra.json"), "{}");
			File.WriteAllText(Path.Combine(dir, "portal-onboarding.json"), "{\"showWelcome\":false}");
			await using var factory = new Factory(dir);
			factory.UseKestrel(0); using var http = factory.CreateClient();
			var inbox = factory.Services.GetRequiredService<AuthenticationInbox>();
			// The Testing host skips a production profile lock. Exercise the real OS-user pipe and
			// private launch document in an isolated profile, as both desktop and --browser do.
			var profile = new PortalProfile(Path.Combine(dir, "orchestra.json"), Path.Combine(dir, "local"));
			await using var instance = new PortalInstance();
			instance.Claim(profile, false, factory.Services.GetRequiredService<IHostApplicationLifetime>(), () => 0, inbox);
			instance.Ready([http.BaseAddress!.ToString()]);
			var host = (await profile.ContactAsync(false, default))!;
			// A host without a terminal still supports launch handoffs, never anonymous pairing.
			using var unavailable = new HttpRequestMessage(HttpMethod.Post, "/api/auth-inbox/pairing");
			unavailable.Headers.Add("Origin", http.BaseAddress.GetLeftPart(UriPartial.Authority));
			(await http.SendAsync(unavailable)).StatusCode.Should().Be(HttpStatusCode.NotFound);
			var launch = (await profile.LaunchPageAsync(host, default))!;
			using var pw = await Playwright.CreateAsync();
			await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
			var page = await browser.NewPageAsync();
			await page.GotoAsync(new Uri(launch).AbsoluteUri, new() { WaitUntil = WaitUntilState.Commit });
			await page.WaitForURLAsync(http.BaseAddress!.ToString());
			var welcome = page.GetByRole(AriaRole.Dialog, new() { Name = "Orchestra workspace" });
			if (await welcome.IsVisibleAsync()) await welcome.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).First.ClickAsync();
			var server = (RemoteMcp)OrchestrationParser.ParseMcps("""{"mcps":[{"name":"workiq","type":"remote","endpoint":"https://work.example.test/mcp","allowedTools":["ask"],"auth":{"approvalInbox":true,"type":"entra","clientId":"10000000-0000-0000-0000-000000000001","tenantId":"11111111-2222-3333-4444-555555555555","scopes":["resource/read"]}}]}""")[0];
			await using var manager = new FixtureManager(inbox); await manager.InitializeAsync([server]);
			var review = OrchestrationParser.ParseOrchestration("""{"name":"pr-review","description":"fixture","steps":[{"name":"workiq-context","type":"Prompt","model":"fixture","systemPrompt":"","userPrompt":"Find PR context","mcps":["workiq"],"mcpPurpose":"Find related review discussions"}]}""", [server]);
			var agent = new FixtureAgent();
			var executor = new PromptExecutor(agent, NullOrchestrationReporter.Instance, DefaultPromptFormatter.Instance, NullLogger<PromptExecutor>.Instance, mcpResolver: manager);
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
			var jobs = Enumerable.Range(1, 4).Select(n => executor.ExecuteAsync((PromptOrchestrationStep)review.Steps[0],
				new() { OrchestrationInfo = new("pr-review", "1", $"run-{n}", DateTimeOffset.UtcNow), DefinitionHash = review.DefinitionHash }, cts.Token)).ToArray();
			inbox.Snapshot().Pending.Should().HaveCount(4); inbox.LatestNotice.Sequence.Should().Be(1); agent.Starts.Should().Be(0);
			(await http.GetAsync("/api/auth-inbox")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
			(await http.GetAsync("/api/auth-inbox/attention")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
			(await http.PostAsync("/api/auth-inbox/notifications/test", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
			using (var crossOrigin = new HttpRequestMessage(HttpMethod.Post, $"/api/auth-inbox/{inbox.Snapshot().Pending[0].Id}/decision"))
			{
				crossOrigin.Headers.Add("Origin", "https://unrelated.example.test");
				crossOrigin.Headers.Add("X-Orchestra-Inbox-Session", await page.EvaluateAsync<string>("() => sessionStorage.getItem('orchestra.inbox.session')"));
				crossOrigin.Content = JsonContent.Create(new { group = inbox.Snapshot().Pending[0].Group, decision = "remember" });
				(await http.SendAsync(crossOrigin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
			}
			await page.GetByRole(AriaRole.Button, new() { Name = "Authentication inbox", Exact = false }).ClickAsync();
			var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Authentication inbox" });
			(await dialog.Locator("input[type=password]").CountAsync()).Should().Be(0);
			await dialog.GetByRole(AriaRole.Tab, new() { Name = "Pending 4" }).WaitForAsync();
			await dialog.GetByText("Find related review discussions", new() { Exact = true }).First.WaitForAsync();
			(await dialog.GetByRole(AriaRole.Button, new() { Name = "Allow once" }).CountAsync()).Should().Be(4);
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Remember for this step", Exact = false }).First.ClickAsync();
			(await Task.WhenAll(jobs)).Should().OnlyContain(r => r.Status == ExecutionStatus.Succeeded);
			agent.Starts.Should().Be(4); factory.Identity.Interactions.Should().Be(0);
			await dialog.GetByText("No pending requests.").WaitForAsync();
			inbox.Snapshot().History.Where(e => e.Request.State == "Ready").Select(e => e.Request.Requester.RunId).Distinct().Should().HaveCount(4);

			// Simulate expiry of delegated credentials. Only the operator's click may start one sign-in.
			factory.Identity.Expired = true;
			var more = Enumerable.Range(5, 4).Select(n => executor.ExecuteAsync((PromptOrchestrationStep)review.Steps[0],
				new() { OrchestrationInfo = new("pr-review", "1", $"run-{n}", DateTimeOffset.UtcNow), DefinitionHash = review.DefinitionHash }, cts.Token)).ToArray();
			var signIn = dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in to workiq" }); await signIn.WaitForAsync();
			(await signIn.CountAsync()).Should().Be(1); factory.Identity.Interactions.Should().Be(0);
			await signIn.ClickAsync(); (await Task.WhenAll(more)).Should().OnlyContain(r => r.Status == ExecutionStatus.Succeeded);
			factory.Identity.Interactions.Should().Be(1);
			factory.Identity.Blocked = true;
			var refused = await executor.ExecuteAsync((PromptOrchestrationStep)review.Steps[0],
				new() { OrchestrationInfo = new("pr-review", "1", "run-refused", DateTimeOffset.UtcNow), DefinitionHash = review.DefinitionHash }, cts.Token);
			refused.ErrorCategory.Should().Be(StepErrorCategory.McpAdmission); agent.Starts.Should().Be(8); factory.Identity.Interactions.Should().Be(1);
			await dialog.GetByText("Blocked by policy", new() { Exact = true }).WaitForAsync();
			await dialog.GetByRole(AriaRole.Tab, new() { Name = "Activity" }).ClickAsync();
			await dialog.Locator("summary").Filter(new() { HasText = "Blocked by policy" }).First.ClickAsync();
			await dialog.Locator(".inbox-audit[open] p code").Filter(new() { HasText = "AADSTS53003" }).WaitForAsync();
			await page.SetViewportSizeAsync(360,780);
			await dialog.GetByRole(AriaRole.Tab, new() { Name = "Saved rules 1" }).ClickAsync();
			(await dialog.GetByText("resource/read", new() { Exact=true }).IsVisibleAsync()).Should().BeFalse();
			await dialog.GetByText("Request details", new() { Exact=true }).ClickAsync();
			await dialog.GetByText("resource/read", new() { Exact=true }).WaitForAsync();
			(await dialog.EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth + 1")).Should().BeTrue();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Revoke rule for pr-review, workiq-context" }).ClickAsync();
			await dialog.GetByText("No saved rules.").WaitForAsync();
		}
		finally { await OnboardingUiTests.DeleteDirectoryAsync(dir); }
	}
	private sealed class FixtureIdentity : IInboxIdentity
	{
		public bool Expired; public bool Blocked; public bool NoAccount; public int Interactions;
		public InboxAccount? SelectedAccount(RemoteMcp server) => NoAccount ? null : new("fixture", "Test identity");
		public Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token)
		{
			if (Blocked) throw new Azure.Identity.AuthenticationFailedException("Fixture denial", new Microsoft.Identity.Client.MsalServiceException("access_denied", "fixture")
			{ ResponseBody = """{"error_codes":[53003]}""", CorrelationId = Guid.NewGuid().ToString() });
			if (Expired) throw new Azure.Identity.AuthenticationRequiredException("Fixture needs interaction", new Azure.Core.TokenRequestContext(["resource/read"]));
			return Task.FromResult(SelectedAccount(server)!);
		}
		public Task ConnectAsync(RemoteMcp server, CancellationToken token) { Interlocked.Increment(ref Interactions); Expired = NoAccount = false; return Task.CompletedTask; }
	}
	private sealed class Factory(string directory, bool managedRuns = false) : WebApplicationFactory<Program>
	{
		public readonly FixtureIdentity Identity = new();
		public readonly FixtureAgent Agent = new();
		protected override void ConfigureWebHost(IWebHostBuilder builder)
		{
			builder.UseEnvironment("Testing");
			builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["data-path"] = directory, ["Urls"] = "http://127.0.0.1:0" }));
			builder.ConfigureServices(services =>
			{
				services.Replace(ServiceDescriptor.Singleton<IInboxIdentity>(Identity));
				if (!managedRuns) return;
				services.Replace(ServiceDescriptor.Singleton(new OrchestrationHostOptions { DataPath = directory, StartExternalServices = false }));
				services.Replace(ServiceDescriptor.Singleton<McpManager>(sp => new FixtureManager(sp.GetRequiredService<AuthenticationInbox>())));
				services.AddSingleton<IAgentProviderRegistry>(new AgentProviderRegistry(new Dictionary<string, AgentBuilder> { ["copilot"] = Agent }, "copilot"));
			});
		}
		protected override IHost CreateHost(IHostBuilder builder)
		{
			var oldPath = Environment.GetEnvironmentVariable("ORCHESTRA_CONFIG_PATH"); var oldKey = Environment.GetEnvironmentVariable(AuthenticationInbox.VerifierVariable);
			try
			{
				Environment.SetEnvironmentVariable("ORCHESTRA_CONFIG_PATH", Path.Combine(directory, "orchestra.json"));
				Environment.SetEnvironmentVariable(AuthenticationInbox.VerifierVariable, null);
				return base.CreateHost(builder);
			}
			finally { Environment.SetEnvironmentVariable("ORCHESTRA_CONFIG_PATH", oldPath); Environment.SetEnvironmentVariable(AuthenticationInbox.VerifierVariable, oldKey); }
		}
	}
	private sealed class FixtureManager(AuthenticationInbox inbox) : McpManager(NullLogger<McpManager>.Instance, inbox: inbox)
	{
		protected override Task<string[]> ListAdmissionToolsAsync(string name, CancellationToken token) => Task.FromResult(new[] { "ask" });
	}
	private sealed class FixtureAgent : AgentBuilder, IAgent
	{
		public int Starts;
		public override AgentProviderCapabilities GetCapabilities() => AgentProviderCapabilities.All("copilot");
		public override Task<IAgent> BuildAgentAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public override Task<IAgent> BuildAgentAsync(AgentBuildConfig config, CancellationToken cancellationToken = default)
		{
			config.AvailableTools.Should().Contain("mcp:workiq-ask").And.OnlyContain(s => s == "mcp:workiq-ask" || s.StartsWith("custom:orchestra_"));
			Interlocked.Increment(ref Starts); return Task.FromResult<IAgent>(this);
		}
		public AgentTask SendAsync(string prompt, CancellationToken cancellationToken = default)
		{
			var events = Channel.CreateUnbounded<AgentEvent>(); events.Writer.Complete(); return new(events.Reader, Task.FromResult(new AgentResult { Content = "Ready" }));
		}
	}
}

[CollectionDefinition("inbox-isolated-environment", DisableParallelization = true)]
public sealed class InboxIsolatedEnvironment;
