using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using Xunit;

namespace Orchestra.Portal.E2E;

[Trait("Category", "E2E")]
public class CompanionWindowTests(PortalServerFixture server) : PlaywrightTestBase(server)
{
	[Fact]
	public async Task ConfiguredTabs_RetainState_RestoreSelection_AndRecoverAfterServiceReturns()
	{
		var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0");
		await using var companion = builder.Build();
		companion.MapGet("/board", () => Results.Content("<title>Fixture board</title><label>Draft<input></label>", "text/html"));
		await companion.StartAsync();
		try
		{
			var state = "ready"; var url = companion.Urls.Single() + "/board";
			await Page.RouteAsync("**/api/portal/companions", r => r.FulfillAsync(new() { Json = new[] {
				new { id = "board", title = "Task Board", url, state, openIn = "workspace" },
				new { id = "docs", title = "Documentation", url = "https://example.test/", state = "running", openIn = "external" } } }));
			await NavigateToPortalAsync();
			var board = Page.GetByRole(AriaRole.Tab, new() { Name = "Task Board" }); await board.WaitForAsync();
			(await Page.Locator("iframe[title='Task Board']").CountAsync()).Should().Be(0, "companions should not start browsing until selected");
			await board.ClickAsync(); var draft = Page.FrameLocator("iframe[title='Task Board']").GetByLabel("Draft");
			await draft.FillAsync("unsaved text");
			await Page.GetByRole(AriaRole.Tab, new() { Name = "Dashboard" }).ClickAsync();
			await Page.Keyboard.PressAsync("ArrowRight"); (await draft.InputValueAsync()).Should().Be("unsaved text");
			(await Page.GetByRole(AriaRole.Link, new() { Name = "Open Documentation in browser" }).GetAttributeAsync("rel")).Should().Contain("noopener");
			await Page.ReloadAsync(); await draft.WaitForAsync();
			(await board.GetAttributeAsync("aria-selected")).Should().Be("true");
			state = "unavailable"; await Page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).ClickAsync();
			await Page.GetByText("Task Board is unavailable", new() { Exact = true }).WaitForAsync();
			(await Page.Locator("iframe[title='Task Board']").CountAsync()).Should().Be(0);
			state = "ready"; await Page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).ClickAsync(); await draft.WaitForAsync();
			await Page.RouteAsync(url, r => r.AbortAsync());
			await Page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).ClickAsync();
			await Page.GetByText("Cannot reach dashboard from this browser", new() { Exact = true }).WaitForAsync();
			await Page.UnrouteAsync(url); await Page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true }).ClickAsync(); await draft.WaitForAsync();
		}
		finally { await companion.StopAsync(); }
	}

	[Fact]
	public async Task BrowserReadsStandaloneManifestAndIcons_AndOffersRecoveryWhenOffline()
	{
		await NavigateToPortalAsync();
		var cdp = await Page.Context.NewCDPSessionAsync(Page);
		var response = (await cdp.SendAsync("Page.getAppManifest"))!.Value;
		response.GetProperty("errors").GetArrayLength().Should().Be(0);
		using var manifest = JsonDocument.Parse(response.GetProperty("data").GetString()!);
		manifest.RootElement.GetProperty("display").GetString().Should().Be("standalone");
		var icons = await Page.EvaluateAsync<string[]>("""
			async () => { const m = await (await fetch('/manifest.webmanifest')).json(); return Promise.all(m.icons.map(async icon => {
			  const im = new Image(); im.src = icon.src; await im.decode(); return `${icon.purpose}:${im.naturalWidth}x${im.naturalHeight}`;
			})); }
			""");
		icons.Should().BeEquivalentTo(["any:192x192", "any:512x512", "maskable:512x512"]);
		var maskFits = await Page.EvaluateAsync<bool>("""
			async () => {
			  const m = await (await fetch('/manifest.webmanifest')).json();
			  const im = new Image(); im.src = m.icons.find(i => i.purpose === 'maskable').src; await im.decode();
			  const n = im.naturalWidth, c = document.createElement('canvas'); c.width = c.height = n;
			  const ctx = c.getContext('2d'); ctx.drawImage(im, 0, 0); const { data } = ctx.getImageData(0, 0, n, n);
			  let ink = 0;
			  for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) {
			    const p = 4 * (y*n+x); if (data[p+3] !== 255) return false;
			    if ([0,1,2].some(k => Math.abs(data[p+k]-data[k]) > 12)) {
			      ink++; if (Math.hypot(x+.5-n/2, y+.5-n/2) > .4*n) return false;
			    }
			  }
			  return ink > .05*n*n;
			}
			""");
		maskFits.Should().BeTrue("the mark must survive a platform cropping the full-bleed icon to the guaranteed safe circle");
		// Chromium's page-level offline emulation need not disconnect an already-running worker.
		// Exercise the actual shipped worker with a broken HTTP connection, then restore the endpoint.
		using var http = new HttpClient(); var worker = await http.GetStringAsync(Server.BaseUrl + "/sw.js");
		var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0");
		await using var origin = builder.Build(); int offline = 0;
		origin.MapGet("/sw.js", () => Results.Text(worker, "text/javascript"));
		origin.MapGet("/", async (HttpContext ctx) => {
			if (Volatile.Read(ref offline) != 0) { ctx.Abort(); return; }
			ctx.Response.ContentType = "text/html"; await ctx.Response.WriteAsync("<h1>Online</h1><script>navigator.serviceWorker.register('/sw.js')</script>");
		});
		await origin.StartAsync();
		try
		{
			await Page.GotoAsync(origin.Urls.Single()); await Page.EvaluateAsync("() => navigator.serviceWorker.ready.then(() => true)");
			await Page.ReloadAsync(); await Page.WaitForFunctionAsync("() => !!navigator.serviceWorker.controller");
			Volatile.Write(ref offline, 1);
			await Page.ReloadAsync(); await Page.GetByRole(AriaRole.Heading, new() { Name = "Orchestra is offline" }).WaitForAsync();
			Volatile.Write(ref offline, 0); await Page.GetByRole(AriaRole.Link, new() { Name = "retry" }).ClickAsync();
			await Page.GetByRole(AriaRole.Heading, new() { Name = "Online", Exact = true }).WaitForAsync();
		}
		finally { await origin.StopAsync(); }
	}
}
