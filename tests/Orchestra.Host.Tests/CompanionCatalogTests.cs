using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Host.Hosting;
using Orchestra.ProcessHost;
using Xunit;

namespace Orchestra.Host.Tests;

public class CompanionCatalogTests
{
	[Fact]
	public async Task OptionalDashboardSurvivesStartupFailureAndExposesOnlyDisplayMetadata()
	{
		var dir = Directory.CreateTempSubdirectory("orchestra-companions-");
		try
		{
			var path = Path.Combine(dir.FullName, "orchestra.services.json");
			File.WriteAllText(path, """
				{"services":[
				  {"name":"db","type":"process","command":"orchestra-fixture-not-installed"},
				  {"name":"tasks","type":"process","command":"orchestra-fixture-not-installed","arguments":["private-argument"],"env":{"KEY":"private-value"},
				   "ui":{"title":"Task Board","url":"http://localhost:5180"}},
				  {"name":"docs","type":"process","command":"orchestra-fixture-not-installed","ui":{"url":"https://example.test/docs","openIn":"external"}}]}
				""");
			await using var manager = new ServiceManager(NullLogger<ServiceManager>.Instance);
			await manager.InitializeAsync(OrchestraConfigLoader.LoadServiceConfig(path)!);
			var apps = manager.GetCompanionApps();
			apps.Should().Equal(new CompanionApp("tasks", "Task Board", "http://localhost:5180/", "workspace", "unavailable"),
				new CompanionApp("docs", "docs", "https://example.test/docs", "external", "unavailable"));
			JsonSerializer.Serialize(apps).Should().NotContain("private-").And.NotContain("fixture-not-installed");
		}
		finally { dir.Delete(true); }
	}

	[Theory]
	[InlineData("file:///somewhere/index.html", "workspace")]
	[InlineData("javascript:alert(1)", "external")]
	[InlineData("https://user:password@example.test", "workspace")]
	[InlineData("https://example.test/?token=private", "external")]
	[InlineData("http://0.0.0.0:5180", "workspace")]
	[InlineData("http://localhost:5180", "typo")]
	public async Task BadDashboardConfigurationIsRejectedBeforeStartingServices(string url, string mode)
	{
		await using var manager = new ServiceManager(NullLogger<ServiceManager>.Instance);
		Func<Task> start = () => manager.InitializeAsync([new ProcessService { Name = "test", Command = "unused", Ui = new() { Url = url, OpenIn = mode } }]);
		(await start.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().NotContain("password").And.NotContain("token=private");
		manager.IsInitialized.Should().BeFalse();
	}
}
