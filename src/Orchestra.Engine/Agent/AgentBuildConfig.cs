namespace Orchestra.Engine;

/// <summary>
/// Immutable configuration for a single agent build request.
/// Thread-safe — construct one per call site to avoid shared mutable state.
/// </summary>
public sealed record AgentBuildConfig
{
	public required string Model { get; init; }
	/// <summary>Observe explicit plan state without selecting plan mode or requiring a plan.</summary>
	public bool CapturePlans { get; init; } = true;
	public AgentExecutionPolicy? ExecutionPolicy { get; init; }
	public string? SystemPrompt { get; init; }
	public Mcp[] Mcps { get; init; } = [];
	/// <summary>Host-imposed exact tool allowlist. Null retains the normal provider catalog.</summary>
	public string[]? AvailableTools { get; init; }
	public Subagent[] Subagents { get; init; } = [];
	public ReasoningLevel? ReasoningLevel { get; init; }

	/// <summary>Optional reasoning-summary verbosity (maps to the Copilot SDK's Inference.ReasoningSummary).</summary>
	public ReasoningSummaryLevel? ReasoningSummary { get; init; }

	/// <summary>Optional context-window tier (maps to the Copilot SDK's Inference.ContextTier).</summary>
	public ContextTier? ContextTier { get; init; }

	/// <summary>Optional working directory for the agent's tools/config discovery (resolved + validated by the executor).</summary>
	public string? WorkingDirectory { get; init; }

	/// <summary>Optional per-step GitHub token overriding the host default (maps to the Copilot SDK's GitHub.Token).</summary>
	public string? GitHubToken { get; init; }

	/// <summary>Use interactive guidance and route native questions/elicitation to human input. False selects non-interactive guidance.</summary>
	public bool HumanInput { get; init; }

	/// <summary>Optional policy controlling how Copilot permission requests are resolved (null = approve-all).</summary>
	public PermissionPolicy? PermissionPolicy { get; init; }

	/// <summary>Optional opt-in sandbox policy applied to the session (null = no sandbox).</summary>
	public SandboxPolicy? SandboxPolicy { get; init; }

	public SystemPromptMode? SystemPromptMode { get; init; }
	public IOrchestrationReporter Reporter { get; init; } = NullOrchestrationReporter.Instance;
	public IReadOnlyCollection<IEngineTool> EngineTools { get; init; } = [];
	public EngineToolContext? EngineToolCtx { get; init; }

	/// <summary>
	/// Directories containing Agent Skills (SKILL.md files) to load into the session.
	/// Skills provide specialized knowledge and workflows that the agent can discover
	/// and activate on demand.
	/// </summary>
	public string[] SkillDirectories { get; init; } = [];

	/// <summary>Additional instruction directories. Null preserves the provider's legacy defaults; an empty array supplies none.</summary>
	public string[]? InstructionDirectories { get; init; }

	/// <summary>Opt into the provider's ambient configuration discovery. Null inherits provider host settings.</summary>
	public bool? EnableConfigDiscovery { get; init; }

	/// <summary>Discover instructions covering files as the agent reads them. Null inherits provider host settings.</summary>
	public bool? EnableOnDemandInstructionDiscovery { get; init; }

	/// <summary>JSON Schema contract for final output. Native generation support is declared separately by the provider.</summary>
	public System.Text.Json.JsonElement? ResponseSchema { get; init; }

	/// <summary>
	/// Section-level overrides for the system prompt when using <see cref="Engine.SystemPromptMode.Customize"/>.
	/// Keys are section identifiers (see <see cref="SystemPromptSections"/>).
	/// </summary>
	public Dictionary<string, SystemPromptSectionOverride>? SystemPromptSections { get; init; }

	/// <summary>
	/// Configuration for infinite sessions (automatic context compaction).
	/// When null, the SDK default behavior is used (infinite sessions enabled).
	/// </summary>
	public InfiniteSessionConfig? InfiniteSessionConfig { get; init; }

	/// <summary>
	/// Image attachments to send with the prompt.
	/// </summary>
	public ImageAttachment[] Attachments { get; init; } = [];

	/// <summary>
	/// Optional list of tool names to exclude from the main agent's tool catalog. When
	/// set, the listed tools are unavailable to the main agent (sub-agents are unaffected
	/// unless they declare their own <see cref="Subagent.Tools"/> filter). Tool names use
	/// the SDK's wire vocabulary — typically built-in names such as <c>"shell"</c>,
	/// <c>"edit_file"</c>, <c>"write_file"</c>, <c>"view"</c>, etc.
	/// </summary>
	/// <remarks>
	/// Requires GitHub.Copilot.SDK 1.0.0+ which added <c>DefaultAgentConfig.ExcludedTools</c>
	/// (SDK PR #1098). Empty / null leaves the SDK's full built-in tool catalog enabled,
	/// preserving Orchestra's pre-1.0 behaviour for unchanged orchestrations.
	/// </remarks>
	public string[] ExcludedTools { get; init; } = [];
}
