using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Engine;
using Orchestra.Host.Persistence;
using Xunit;

namespace Orchestra.Server.Tests;

public sealed class LegacyRetryHistoryTests(ServerWebApplicationFactory factory) : IClassFixture<ServerWebApplicationFactory>
{
	[Theory]
	[InlineData("failed", true)]
	[InlineData("from-step:fast", true)]
	[InlineData("all", false)]
	[InlineData("all-edited", false)]
	[InlineData(null, false)]
	public async Task OldRunDetails_RecognizeTheExactRetryCheckpointSignatureOnly(string? mode, bool restored)
	{
		var id = Guid.NewGuid().ToString("N");
		var start = DateTimeOffset.UtcNow;
		StepRunRecord Step(string name, ExecutionStatus status, long ticks) => new() {
			StepName = name, Status = status, StartedAt = start, CompletedAt = start.AddTicks(ticks), Content = "value",
		};
		var steps = new Dictionary<string, StepRunRecord> {
			["old"] = Step("old", ExecutionStatus.Succeeded, 0), ["fast"] = Step("fast", ExecutionStatus.Succeeded, 1),
			["blocked"] = Step("blocked", ExecutionStatus.Skipped, 0),
		};
		await factory.Services.GetRequiredService<FileSystemRunStore>().SaveRunAsync(new OrchestrationRunRecord {
			RunId = id, OrchestrationName = "legacy", StartedAt = start, CompletedAt = start.AddSeconds(1), Status = ExecutionStatus.Succeeded,
			StepRecords = steps, AllStepRecords = steps, FinalContent = "value", RetryMode = mode, RetriedFromRunId = mode is null ? null : "source",
		}, default(CancellationToken));
		using var client = factory.CreateClient();
		var detail = await client.GetFromJsonAsync<JsonElement>($"/api/history/legacy/{id}");
		var reused = detail.GetProperty("steps").EnumerateArray().Where(step => step.TryGetProperty("restoredFromRunId", out var source) && source.GetString() == "source")
			.Select(step => step.GetProperty("name").GetString()).ToArray();
		Assert.Equal(restored ? ["old"] : Array.Empty<string>(), reused);
	}
}
