using FluentAssertions;
using Microsoft.Playwright;
using Xunit;

namespace Orchestra.Portal.E2E;

/// <summary>
/// End-to-end coverage of the sidebar's history filter UI.
///
/// The data-driven behaviour (server-side filtering, projection of lineage fields,
/// query parameter parsing) is covered by RunsApiHistoryProjectionTests in
/// Orchestra.Host.Tests. The Vitest component tests cover state transitions and
/// callback contracts. This test closes the loop by asserting the new
/// HistoryFilterSelector mounts and behaves correctly inside a real browser.
/// </summary>
[Trait("Category", "E2E")]
public class HistoryFilterUiTests : PlaywrightTestBase
{
	public HistoryFilterUiTests(PortalServerFixture server) : base(server)
	{
	}

	[Fact]
	public async Task HistoryFilterTrigger_IsPresentInTheSidebar()
	{
		// Arrange + Act
		await NavigateToPortalAsync();

		var sidebar = Page.GetByRole(AriaRole.Navigation, new() { Name = "Workspace navigation" });
		var section = sidebar.GetByRole(AriaRole.Button, new() { Name = "Recent runs" });
		var filter = sidebar.GetByRole(AriaRole.Button, new() { Name = "History filters" });
		await section.PressAsync("Enter");
		(await filter.GetAttributeAsync("aria-expanded")).Should().Be("false", "expanding the list must not open the adjacent filter");
		(await filter.IsVisibleAsync()).Should().BeTrue();
	}

	[Fact]
	public async Task HistoryFilterTrigger_OpensAndClosesDropdownOnClick()
	{
		// Arrange
		await NavigateToPortalAsync();

		var filterTrigger = Page.GetByRole(AriaRole.Button, new() { Name = "History filters", Exact = true });
		await filterTrigger.WaitForAsync(new() { Timeout = 5000 });

		// Act: open
		await filterTrigger.ClickAsync();

		// Assert: dropdown shows expected sections
		var dropdown = Page.Locator(".history-filter-dropdown").First;
		await dropdown.WaitForAsync(new() { Timeout = 3000 });
		(await dropdown.IsVisibleAsync()).Should().BeTrue();

		// innerText includes CSS text-transform (the headings are displayed uppercase).
		// Assert the DOM labels so presentation casing does not change this contract.
		var sectionHeaders = await dropdown.Locator(".history-filter-section-header").AllTextContentsAsync();
		var headerText = string.Join(", ", sectionHeaders);
		headerText.Should().Contain("Scope", "the Scope radio section is required");
		headerText.Should().Contain("Origins", "the Origins multi-select section is required");
		headerText.Should().Contain("Statuses", "the Statuses multi-select section is required");

		// Act: close via Escape
		await Page.Keyboard.PressAsync("Escape");
		await Task.Delay(200);

		// Assert: dropdown is gone
		(await Page.Locator(".history-filter-dropdown").CountAsync()).Should().Be(0,
			"the dropdown should close on Escape");
	}

	[Fact]
	public async Task HistoryFilterTrigger_TogglingScopeUpdatesPersistedState()
	{
		// Arrange
		await NavigateToPortalAsync();

		var filterTrigger = Page.GetByRole(AriaRole.Button, new() { Name = "History filters", Exact = true });
		await filterTrigger.WaitForAsync(new() { Timeout = 5000 });
		await filterTrigger.ClickAsync();

		// Act: select "Top-level only" radio
		var topLevelRadio = Page.Locator("input[type='radio'][name='history-scope']").Nth(1);
		await topLevelRadio.WaitForAsync(new() { Timeout = 3000 });
		await topLevelRadio.CheckAsync();

		// Allow react state + persistence to flush
		await Task.Delay(200);

		// Assert: localStorage now reflects scope='roots'
		var stored = await Page.EvaluateAsync<string?>(
			"() => localStorage.getItem('orchestra-history-filters.v1')");
		stored.Should().NotBeNullOrEmpty();
		stored!.Should().Contain("\"scope\":\"roots\"",
			"selecting Top-level only must persist scope='roots' to localStorage");
	}
}
