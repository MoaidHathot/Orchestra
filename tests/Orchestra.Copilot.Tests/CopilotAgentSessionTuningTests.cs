using FluentAssertions;
using Microsoft.Copilot;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Engine;
using Xunit;

namespace Orchestra.Copilot.Tests;

/// <summary>
/// Tests that per-step session-tuning options (reasoning summary, context tier,
/// working directory, GitHub token) flow onto the SDK <see cref="CreateSessionOptions"/> and
/// are mirrored onto the resume path so a CLI swap+resume preserves them.
/// </summary>
public class CopilotAgentSessionTuningTests
{
	private static CopilotAgent CreateAgent(
		Orchestra.Engine.ReasoningSummaryLevel? reasoningSummary = null,
		Orchestra.Engine.ContextTier? contextTier = null,
		string? workingDirectory = null,
		string? gitHubToken = null,
		ReasoningLevel? reasoningLevel = null,
		bool enableConfigDiscovery = false,
		bool enableOnDemandInstructionDiscovery = false,
		string[]? instructionDirectories = null,
		string[]? skillDirectories = null,
		string[]? availableTools = null)
	{
		return new CopilotAgent(
			clientPool: new FixedCopilotClientPool(new CopilotSdkClientAdapter(new CopilotClient(new() { Mode = CopilotClientMode.CodingAgent }), ownsClient: false)),
			model: "test-model",
			systemPrompt: null,
			mcps: [],
			subagents: [],
			reasoningLevel: reasoningLevel,
			systemPromptMode: null,
			systemPromptSections: null,
			reporter: NullOrchestrationReporter.Instance,
			engineTools: [],
			engineToolContext: null,
			skillDirectories: skillDirectories ?? [],
			infiniteSessionConfig: null,
			attachments: [],
			swapOptions: null,
			logger: NullLoggerFactory.Instance.CreateLogger<CopilotAgent>(),
			loggerFactory: null,
			excludedTools: null,
			reasoningSummary: reasoningSummary,
			contextTier: contextTier,
			workingDirectory: workingDirectory,
			gitHubToken: gitHubToken,
			instructionDirectories: instructionDirectories,
			enableConfigDiscovery: enableConfigDiscovery,
			enableOnDemandInstructionDiscovery: enableOnDemandInstructionDiscovery,
			availableTools: availableTools);
	}

	// Every ReasoningLevel member must map to the exact lower-case string the Copilot CLI
	// accepts for reasoning_effort ("low" | "medium" | "high" | "xhigh" | "max"). XHigh is the
	// one member whose ToString() differs from the wire form in more than case, so this
	// theory guards the ToLowerInvariant() mapping against a future rename.
	[Theory]
	[InlineData(ReasoningLevel.Low, "low")]
	[InlineData(ReasoningLevel.Medium, "medium")]
	[InlineData(ReasoningLevel.High, "high")]
	[InlineData(ReasoningLevel.XHigh, "xhigh")]
	[InlineData(ReasoningLevel.Max, "max")]
	public void BuildSessionConfig_MapsReasoningLevelToCliEffortString(ReasoningLevel level, string expected)
	{
		var config = CreateAgent(reasoningLevel: level).BuildSessionConfig();

		config.Inference.ReasoningEffort.Should().Be(expected);
	}

	[Fact]
	public void BuildSessionConfig_NoReasoningLevel_LeavesEffortUnsetForProviderDefault()
	{
		var config = CreateAgent().BuildSessionConfig();

		config.Inference.ReasoningEffort.Should().BeNull();
	}

	[Fact]
	public void ReasoningLevel_EnumExposesAllCliEffortTiers()
	{
		// The CLI advertises five effort tiers; Orchestra must be able to request each one.
		Enum.GetNames<ReasoningLevel>().Should().BeEquivalentTo("Low", "Medium", "High", "XHigh", "Max");
	}

	[Fact]
	public void BuildResumeSessionConfig_PreservesReasoningLevel()
	{
		var agent = CreateAgent(reasoningLevel: ReasoningLevel.Max);
		var baseConfig = agent.BuildSessionConfig();

		var resume = agent.BuildResumeSessionConfig(baseConfig);

		resume.Inference.ReasoningEffort.Should().Be("max");
	}

	[Theory]
	[InlineData(Orchestra.Engine.ReasoningSummaryLevel.None)]
	[InlineData(Orchestra.Engine.ReasoningSummaryLevel.Concise)]
	[InlineData(Orchestra.Engine.ReasoningSummaryLevel.Detailed)]
	public void BuildSessionConfig_MapsReasoningSummary(Orchestra.Engine.ReasoningSummaryLevel level)
	{
		var expected = level switch
		{
			Orchestra.Engine.ReasoningSummaryLevel.None => Microsoft.Copilot.ReasoningSummary.None,
			Orchestra.Engine.ReasoningSummaryLevel.Concise => Microsoft.Copilot.ReasoningSummary.Concise,
			_ => Microsoft.Copilot.ReasoningSummary.Detailed,
		};

		var config = CreateAgent(reasoningSummary: level).BuildSessionConfig();

		config.Inference.ReasoningSummary.Should().Be(expected);
	}

	[Theory]
	[InlineData(Orchestra.Engine.ContextTier.Default)]
	[InlineData(Orchestra.Engine.ContextTier.LongContext)]
	public void BuildSessionConfig_MapsContextTier(Orchestra.Engine.ContextTier tier)
	{
		var expected = tier == Orchestra.Engine.ContextTier.LongContext
			? Microsoft.Copilot.ContextTier.LongContext
			: Microsoft.Copilot.ContextTier.Default;

		var config = CreateAgent(contextTier: tier).BuildSessionConfig();

		config.Inference.ContextTier.Should().Be(expected);
	}

	[Fact]
	public void BuildSessionConfig_SetsWorkingDirectoryAndGitHubToken()
	{
		var dir = Path.GetTempPath();

		var config = CreateAgent(workingDirectory: dir, gitHubToken: "tok-123").BuildSessionConfig();

		config.WorkingDirectory.Should().Be(dir);
		config.GitHub.Token.Should().Be("tok-123");
	}

	[Fact]
	public void BuildSessionConfig_Defaults_LeaveTuningUnset()
	{
		var config = CreateAgent().BuildSessionConfig();

		config.Inference.ReasoningSummary.Should().BeNull();
		config.Inference.ContextTier.Should().BeNull();
		config.WorkingDirectory.Should().BeNull();
		config.GitHub.Token.Should().BeNull();
	}

	[Fact]
	public void BuildResumeSessionConfig_PreservesTuning()
	{
		var dir = Path.GetTempPath();
		var agent = CreateAgent(
			reasoningSummary: Orchestra.Engine.ReasoningSummaryLevel.Detailed,
			contextTier: Orchestra.Engine.ContextTier.LongContext,
			workingDirectory: dir,
			gitHubToken: "tok-xyz");
		var baseConfig = agent.BuildSessionConfig();

		var resume = agent.BuildResumeSessionConfig(baseConfig);

		resume.Inference.ReasoningSummary.Should().Be(Microsoft.Copilot.ReasoningSummary.Detailed);
		resume.Inference.ContextTier.Should().Be(Microsoft.Copilot.ContextTier.LongContext);
		resume.WorkingDirectory.Should().Be(dir);
		resume.GitHub.Token.Should().Be("tok-xyz");
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public void DiscoverySettingsAndDisabledRecall_ArePreservedAcrossResume(bool discovery, bool onDemand)
	{
		var agent = CreateAgent(enableConfigDiscovery: discovery, enableOnDemandInstructionDiscovery: onDemand,
			instructionDirectories: ["instructions"], skillDirectories: ["skills"]);
		var create = agent.BuildSessionConfig();
		var resume = agent.BuildResumeSessionConfig(create);
		foreach (var config in new SessionOptionsBase[] { create, resume })
		{
			config.EnableConfigDiscovery.Should().Be(discovery);
			config.Instructions.OnDemandDiscovery.Should().Be(onDemand);
			config.Skills.Enabled.Should().BeTrue("explicit and built-in skills remain usable when ambient discovery is off");
			config.State.EnableCrossSessionStore.Should().BeFalse();
			config.State.Memory!.Enabled.Should().BeFalse();
			config.Instructions.Directories.Should().Equal("instructions");
			config.Skills.Directories.Should().Equal("skills");
		}
	}

	[Fact]
	public async Task InboxAdmittedSessionsUseOnlyHostMcpAuthentication_OnCreateAndResume()
	{
#pragma warning disable MCPSDK001
		var agent = CreateAgent(enableConfigDiscovery: true, availableTools: ["mcp:work-ask"]);
		var create = agent.BuildSessionConfig();
		foreach (var config in new SessionOptionsBase[] { create, agent.BuildResumeSessionConfig(create) })
		{
			config.EnableConfigDiscovery.Should().BeFalse();
			var challenge = new McpAuthContext { SessionId = "session", RequestId = "req", ServerName = "other", ServerUrl = "https://example.test/mcp", Reason = McpOauthRequestReason.Initial };
			(await config.Mcp.OnAuthRequest!(challenge))!.Cancelled.Should().BeTrue();
		}
		CreateAgent(enableConfigDiscovery: true).BuildSessionConfig().Mcp.OnAuthRequest.Should().BeNull();
#pragma warning restore MCPSDK001
	}

	[Fact]
	public void ExplicitEmptyInstructionDirectories_OverrideLegacySkillDirectoryFallback()
	{
		CreateAgent(skillDirectories: ["skills"]).BuildSessionConfig().Instructions.Directories.Should().Equal("skills");
		CreateAgent(instructionDirectories: [], skillDirectories: ["skills"]).BuildSessionConfig().Instructions.Directories.Should().BeEmpty();
	}

	[Fact]
	public void NativeResponseFormat_PreservesSchemaAfterSourceDocumentIsDisposed()
	{
#pragma warning disable MCPSDK001
		Microsoft.Copilot.Rpc.ResponseFormatJsonSchema format;
		using (var document = System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"],"additionalProperties":false}"""))
			format = CopilotSdkSessionAdapter.BuildResponseFormat(document.RootElement);
		format.JsonSchema.Name.Should().Be("orchestra_response");
		format.JsonSchema.Strict.Should().BeTrue();
		format.JsonSchema.Schema.GetProperty("properties").GetProperty("count").GetProperty("type").GetString().Should().Be("integer");
#pragma warning restore MCPSDK001
	}

	[Theory]
	[InlineData("{\"type\":\"object\",\"properties\":{\"content\":{\"type\":\"string\"}},\"required\":[\"content\"],\"additionalProperties\":true}")]
	[InlineData("{\"type\":\"array\",\"items\":{\"type\":\"string\"}}")]
	[InlineData("{\"type\":\"object\",\"properties\":{\"value\":{}},\"required\":[\"value\"],\"additionalProperties\":false}")]
	[InlineData("{\"type\":\"object\",\"properties\":{\"optional\":{\"type\":\"string\"}},\"additionalProperties\":false}")]
	[InlineData("{\"type\":\"object\",\"properties\":{\"steps\":{\"type\":\"array\",\"items\":{\"type\":\"object\"}}},\"required\":[\"steps\"],\"additionalProperties\":false}")]
	public void OpenEndedContracts_DoNotRequestUnsupportedNativeStrictMode(string json)
	{
#pragma warning disable MCPSDK001
		using var schema = System.Text.Json.JsonDocument.Parse(json);
		var format = CopilotSdkSessionAdapter.BuildResponseFormat(schema.RootElement);
		format.JsonSchema.Strict.Should().BeFalse();
		format.JsonSchema.Schema.GetRawText().Should().Be(json, "the engine still validates the original contract");
#pragma warning restore MCPSDK001
	}
}
