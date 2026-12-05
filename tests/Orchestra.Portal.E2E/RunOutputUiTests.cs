using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace Orchestra.Portal.E2E;

[Trait("Category", "E2E")]
public sealed class RunOutputUiTests(PortalServerFixture server) : PlaywrightTestBase(server)
{
	[Fact]
	public async Task CombinedOutput_FormatsLiveRecordsBySource_AndDownloadsTheOriginalStream()
	{
		const string name = "output-view-fixture";
		const string record = """{"id":9007199254740993,"message":"example <b>text</b>","ok":true}""";
		var release = Path.Combine(Server.TestDataPath, "finish-json");
		var windows = OperatingSystem.IsWindows();
		var shell = windows ? "pwsh" : "bash";
		// Hold a document open until the browser has actually displayed its incomplete tail.
		var script = windows
			? $"Write-Output '{record}'\nWrite-Output '{{\"phase\":'\nwhile (!(Test-Path -LiteralPath $args[0])) {{ Start-Sleep -Milliseconds 50 }}\nWrite-Output '\"done\"}}'"
			: $"printf '%s\\n' '{record}' '{{\"phase\":'\nwhile [ ! -f \"$1\" ]; do sleep 0.05; done\nprintf '%s\\n' '\"done\"}}'";
		var definition = JsonSerializer.Serialize(new { name, description = "Synthetic live output", steps = new object[] {
			new { name = "lookup", type = "Script", shell, script, arguments = new[] { release }, timeoutSeconds = 90 },
			new { name = "report", type = "Script", shell, script = windows ? "Write-Output '## Report'" : "printf '## Report\\n'" },
			new { name = "hold", type = "Approval", dependsOn = new[] { "lookup", "report" }, prompt = "Finish?", choices = new[] { "yes" } },
		} });
		using var http = new HttpClient { BaseAddress = new Uri(Server.BaseUrl) };
		using var register = await http.PostAsJsonAsync("/api/orchestrations/json", new { json = definition });
		register.EnsureSuccessStatusCode();
		var id = (await register.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
		using var run = await http.GetAsync($"/api/orchestrations/{id}/run", HttpCompletionOption.ResponseHeadersRead);
		run.EnsureSuccessStatusCode();
		try
		{
			await NavigateToPortalAsync();
			await Page.Locator(".running-grid").GetByRole(AriaRole.Button, new() { Name = "Open " + name }).ClickAsync();
			var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Execution details" });
			var lookup = dialog.GetByRole(AriaRole.Region, new() { Name = "Output from lookup", Exact = true });
			await Assertions.Expect(lookup.Locator(".json-number")).ToHaveTextAsync("9007199254740993");
			await Assertions.Expect(lookup.Locator("pre").Last).ToHaveTextAsync("{\"phase\":");
			await Assertions.Expect(dialog.GetByRole(AriaRole.Heading, new() { Name = "Report" })).ToBeVisibleAsync();
			Assert.NotEqual(await lookup.Locator(".json-key").First.EvaluateAsync<string>("e => getComputedStyle(e).color"),
				await lookup.Locator(".json-number").EvaluateAsync<string>("e => getComputedStyle(e).color"));
			await File.WriteAllTextAsync(release, "go");
			await Assertions.Expect(lookup.Locator("code.language-json")).ToHaveCountAsync(2);
			Assert.Contains("\n  \"phase\": \"done\"", await lookup.Locator("code.language-json").Last.TextContentAsync());
			if (Environment.GetEnvironmentVariable("ORCHESTRA_OUTPUT_BROWSER_EVIDENCE") is { Length: > 0 } evidence)
			{
				Directory.CreateDirectory(evidence);
				var pane = dialog.Locator(".execution-streaming");
				await pane.EvaluateAsync("el => { el.scrollTop = 0 }");
				await pane.ScreenshotAsync(new() { Path = Path.Combine(evidence, "combined-output.png") });
			}
			// Capture the clipboard call without changing the workstation's clipboard.
			await Page.EvaluateAsync("() => Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: async text => { window.fixtureCopy = text } } }) && true");
			await dialog.GetByTitle("Copy original output to clipboard").ClickAsync();
			var download = await Page.RunAndWaitForDownloadAsync(() => dialog.GetByTitle("Download original output as a text file").ClickAsync());
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Raw", Exact = true }).ClickAsync();
			var raw = await dialog.Locator(".run-output-raw").TextContentAsync();
			Assert.Contains(record, raw);
			Assert.Contains("## Report", raw);
			Assert.Equal(raw, await Page.EvaluateAsync<string>("() => window.fixtureCopy"));
			Assert.Equal(raw, await File.ReadAllTextAsync((await download.PathAsync())!));
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Formatted", Exact = true }).ClickAsync();
			await Assertions.Expect(lookup.Locator(".json-boolean")).ToBeVisibleAsync();
			await dialog.GetByRole(AriaRole.Button, new() { Name = "Respond to workflow" }).WaitForAsync();
			var runId = await dialog.Locator("[title='Execution id'] code").InnerTextAsync();
			using var answer = await http.PostAsJsonAsync($"/api/orchestrations/{name}/runs/{runId}/respond?step=hold", new { choice = "yes", respondedBy = "browser-test" });
			answer.EnsureSuccessStatusCode();
			AssertNoReactErrors();
		}
		finally { await File.WriteAllTextAsync(release, "go"); }
	}
}
