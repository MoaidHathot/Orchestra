using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Playwright;
using Orchestra.Engine;
using Orchestra.Host.Persistence;
using Xunit;

namespace Orchestra.Portal.E2E;

[Trait("Category", "E2E")]
public sealed class RetryExecutionUiTests(PortalServerFixture server) : PlaywrightTestBase(server)
{
	[Fact]
	public async Task ReusedStep_RemainsDistinct_OnStart_Reattach_Completion_AndHistory()
	{
		// An approval holds the retry open deterministically. No agent, mailbox or external service.
		using var client = new HttpClient { BaseAddress = new Uri(Server.BaseUrl) };
		const string name = "retry-view", source = "source-run";
		var definition = """
			{"name":"retry-view","description":"Retry viewer test","version":"1.1.1","steps":[
			 {"name":"prepare","type":"Transform","template":"fresh value"},
			 {"name":"review","type":"Approval","dependsOn":["prepare"],"prompt":"Continue?","choices":["approve","reject"]},
			 {"name":"finish","type":"Transform","dependsOn":["review"],"template":"finished"}]}
			""";
		using var register = await client.PostAsJsonAsync("/api/orchestrations/json", new { json = definition });
		register.EnsureSuccessStatusCode();
		var start = DateTimeOffset.UtcNow.AddMinutes(-5);
		var records = new Dictionary<string, StepRunRecord>
		{
			["prepare"] = new() { StepName = "prepare", Status = ExecutionStatus.Succeeded, Content = "saved source value", StartedAt = start, CompletedAt = start.AddSeconds(1),
				Trace = new() { AuditLog = [new() { Sequence = 0, Timestamp = start, EventType = AuditEventType.SystemNotification,
					NotificationKind = "session.mcp_server_tools_loaded", NotificationMessage = "MCP server 'mail' listed 8 tools." }] } },
			["review"] = new() { StepName = "review", Status = ExecutionStatus.Failed, Content = "", ErrorMessage = "Discovery failed", StartedAt = start.AddSeconds(1), CompletedAt = start.AddSeconds(2) },
		};
		using (var store = new FileSystemRunStore(Server.TestDataPath))
			await store.SaveRunAsync(new OrchestrationRunRecord { RunId = source, OrchestrationName = name, OrchestrationVersion = "1.1.1",
				StartedAt = start, CompletedAt = start.AddSeconds(2), Status = ExecutionStatus.Failed, StepRecords = records, AllStepRecords = records, FinalContent = "Failed" }, default(CancellationToken));

		await NavigateToPortalAsync();
		var recent = Page.GetByRole(AriaRole.Button, new() { Name = "Recent runs", Exact = true });
		if (await recent.GetAttributeAsync("aria-expanded") == "false") await recent.ClickAsync();
		await Page.Locator(".history-item").Filter(new() { HasText = name }).ClickAsync();
		var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Execution details" });
		ILocator Button(string label) => dialog.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
		await Assertions.Expect(Button("review: Failed")).ToBeVisibleAsync();
		await Button("Retry Failed").ClickAsync();
		await Assertions.Expect(Button("review: Running")).ToBeVisibleAsync();
		await Assertions.Expect(Button("finish: Pending")).ToBeVisibleAsync();
		await Button("prepare: Reused").PressAsync("Enter");
		await Assertions.Expect(dialog.Locator(".streaming-content")).ToHaveTextAsync("saved source value");
		var id = await dialog.Locator("[title='Execution id'] code").InnerTextAsync();

		// A second connection has no local state from the Retry Failed click.
		await dialog.GetByLabel("Close", new() { Exact = true }).ClickAsync();
		await Page.Locator(".orch-card").Filter(new() { HasText = id }).ClickAsync();
		await Assertions.Expect(Button("prepare: Reused")).ToBeVisibleAsync();
		await dialog.GetByTitle($"View source run {source}").ClickAsync();
		await Assertions.Expect(Button("review: Failed")).ToBeVisibleAsync();
		await Button("prepare: Completed").ClickAsync();
		await Button("Events").ClickAsync();
		await Assertions.Expect(dialog.Locator(".step-event-item.system-notification")).ToContainTextAsync("MCP server 'mail' listed 8 tools.");
		await dialog.GetByLabel("Close", new() { Exact = true }).ClickAsync();
		await Page.Locator(".orch-card").Filter(new() { HasText = id }).ClickAsync();
		await Button("Timeline").ClickAsync();
		await Assertions.Expect(Button("prepare: Reused").Locator(".timeline-bar")).ToHaveCountAsync(0);
		await Assertions.Expect(Button("review: Running").Locator(".timeline-bar")).ToHaveCountAsync(1);

		using var respond = await client.PostAsJsonAsync($"/api/orchestrations/{name}/runs/{id}/respond?step=review", new { choice = "approve", respondedBy = "browser-test" });
		respond.EnsureSuccessStatusCode();
		await Assertions.Expect(Button("finish: Completed")).ToBeVisibleAsync();
		await Assertions.Expect(Button("prepare: Reused")).ToBeVisibleAsync();
		await dialog.GetByLabel("Close", new() { Exact = true }).ClickAsync();
		await Page.Locator(".history-item[aria-label*='Succeeded']").Filter(new() { HasText = name }).ClickAsync();
		await Button("prepare: Reused").ClickAsync();
		await Assertions.Expect(dialog.Locator(".streaming-content")).ToHaveTextAsync("saved source value");
		await Assertions.Expect(Button("review: Completed")).ToBeVisibleAsync();
		await Assertions.Expect(dialog.GetByTitle($"View source run {source}")).ToBeVisibleAsync();
		var history = await client.GetFromJsonAsync<JsonElement>($"/api/history/{name}/{id}");
		Assert.Equal("1.1.1", history.GetProperty("version").GetString());
		var folder = history.GetProperty("context").GetProperty("dataDirectory").GetString()!;
		Assert.True(File.Exists(Path.Combine(folder, "run.json")));
		Assert.Single(Directory.GetDirectories(Path.Combine(Server.TestDataPath, "executions", name), "*_" + id));
		AssertNoReactErrors();
	}
}
