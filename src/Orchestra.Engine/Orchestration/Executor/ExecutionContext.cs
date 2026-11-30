using System.Collections.Concurrent;

namespace Orchestra.Engine;

public class OrchestrationExecutionContext
{
	/// <summary>The run-wide token, separate from individual step deadlines.</summary>
	public CancellationToken RunCancellationToken { get; init; }
	public ResolveCancellationCauseDelegate? ResolveExternalCancellationCause { get; init; }
	public bool DefaultCapturePlans { get; init; } = true;
	public PlanRunIdentity? PlanRun { get; internal set; }
	internal ConcurrentDictionary<string, int> PlanLoopIterations { get; } = new();
	internal ConcurrentDictionary<string, AgentPlanTracker> PlanTrackers { get; } = new();
	public Dictionary<string, string> Parameters { get; init; } = [];

	/// <summary>
	/// Runtime metadata for the orchestration execution, providing built-in variables
	/// accessible via <c>{{orchestration.name}}</c>, <c>{{orchestration.runId}}</c>, etc.
	/// </summary>
	public required OrchestrationInfo OrchestrationInfo { get; init; }
	public string? DefinitionHash { get; init; }

	/// <summary>
	/// Root execution id of the nesting chain this orchestration is part of. Equals
	/// <see cref="OrchestrationInfo.RunId"/> when the orchestration is top-level, or the
	/// id of the outermost ancestor when nested. Threaded through to outbound MCP
	/// connections via <see cref="ParentExecutionAnnotation.RootExecutionId"/> so that
	/// data-plane tools like <c>list_child_runs</c> can auto-scope queries to the caller's
	/// execution tree.
	/// </summary>
	public string? RootExecutionId { get; init; }

	/// <summary>
	/// User-defined variables declared in the orchestration JSON.
	/// Accessible via <c>{{vars.name}}</c> template expressions.
	/// Values may contain template expressions that are resolved lazily.
	/// </summary>
	public Dictionary<string, string> Variables { get; init; } = [];

	/// <summary>
	/// Default system prompt mode from the orchestration.
	/// Steps can override this with their own SystemPromptMode.
	/// When null, the SDK's default behavior is used.
	/// </summary>
	public SystemPromptMode? DefaultSystemPromptMode { get; init; }

	/// <summary>Orchestration-level defaults for provider configuration and nested instruction discovery.</summary>
	public bool? DefaultEnableConfigDiscovery { get; init; }
	public bool? DefaultEnableOnDemandInstructionDiscovery { get; init; }

	/// <summary>
	/// Default retry policy from the orchestration.
	/// Applied to steps that don't define their own retry policy.
	/// When null, no retries are performed.
	/// </summary>
	public RetryPolicy? DefaultRetryPolicy { get; init; }

	/// <summary>
	/// Effective default model for this run: the orchestration's <c>defaultModel</c>, or the
	/// host's configured default model when the orchestration sets none.
	/// Applied to Prompt steps that don't define their own Model.
	/// When null, each Prompt step must specify its own model.
	/// </summary>
	public string? DefaultModel { get; init; }

	/// <summary>
	/// Effective default reasoning effort for this run: the orchestration's
	/// <c>defaultReasoningLevel</c>, or the host's configured default when the orchestration
	/// sets none. Applied to Prompt steps that don't define their own
	/// <see cref="PromptOrchestrationStep.ReasoningLevel"/>. When null, the provider/model
	/// default applies.
	/// </summary>
	public ReasoningLevel? DefaultReasoningLevel { get; init; }

	/// <summary>
	/// Default agent provider from the orchestration. Applied to Prompt steps that don't
	/// define their own provider. When null, the host's configured default provider is used.
	/// Wired from <see cref="Orchestration.DefaultProvider"/>.
	/// </summary>
	public string? DefaultProvider { get; init; }

	/// <summary>
	/// Default per-step timeout from the orchestration.
	/// Applied to steps that don't define their own TimeoutSeconds.
	/// When null, no default per-step timeout is applied.
	/// </summary>
	public int? DefaultStepTimeoutSeconds { get; init; }

	/// <summary>
	/// Bounds how many steps execute at once within this run (the orchestration's
	/// <c>maxConcurrency</c>, else the host default). Null = unbounded. A slot is taken right
	/// before a step's executor starts and released when it returns, so skips never consume
	/// one and retry back-off does not hold one. Approval steps and async Orchestration steps
	/// bypass the limiter because they are waits, not work.
	/// </summary>
	public SemaphoreSlim? StepConcurrencyLimiter { get; init; }

	/// <summary>
	/// Default set of opt-in engine tool names enabled for every Prompt step that does
	/// not specify its own <see cref="PromptOrchestrationStep.EnableTools"/>. Wired from
	/// <see cref="Orchestration.DefaultEnableTools"/>.
	/// </summary>
	public string[] DefaultEnableTools { get; init; } = [];

	/// <summary>
	/// Default Copilot permission policy for Prompt steps that do not specify their own.
	/// Wired from <see cref="Orchestration.DefaultPermissionPolicy"/>. Null = auto-approve.
	/// </summary>
	public PermissionPolicy? DefaultPermissionPolicy { get; init; }

	/// <summary>
	/// Default opt-in sandbox policy for Prompt steps that do not specify their own.
	/// Wired from <see cref="Orchestration.DefaultSandboxPolicy"/>. Null = no sandbox.
	/// </summary>
	public SandboxPolicy? DefaultSandboxPolicy { get; init; }

	/// <summary>
	/// Default value for <see cref="OrchestrationStep.FailOnToolError"/> applied to every
	/// step that does not specify its own value. Wired from
	/// <see cref="Orchestration.DefaultFailOnToolError"/>. When <c>true</c>, any tool-call
	/// failure inside an agent loop marks the step as
	/// <see cref="ExecutionStatus.Failed"/> with
	/// <see cref="StepErrorCategory.ToolError"/> unless the step explicitly overrides
	/// with <c>FailOnToolError = false</c>.
	/// </summary>
	public bool DefaultFailOnToolError { get; init; }

	/// <summary>
	/// When true, the orchestration timeout clock should pause while a step is awaiting
	/// human input. Wired from <see cref="Orchestration.PauseTimeoutDuringWait"/>.
	/// </summary>
	public bool PauseTimeoutDuringWait { get; init; } = true;

	/// <summary>
	/// The temp file store for this orchestration run, providing file I/O operations
	/// scoped to a run-specific temp directory. Available via <c>{{orchestration.tempDir}}</c>
	/// template expressions.
	/// May be null when no data path is configured.
	/// </summary>
	public OrchestrationTempFileStore? TempFileStore { get; init; }

	/// <summary>
	/// Tracks which template expressions (env vars, variables) were resolved during execution.
	/// Thread-safe for concurrent step execution.
	/// </summary>
	public TemplateResolutionTracker ResolutionTracker { get; } = new();

	/// <summary>
	/// The base URL of the Orchestra server, accessible via <c>{{server.url}}</c>.
	/// Set by the host layer. When null, <c>{{server.url}}</c> falls back to
	/// the <c>ORCHESTRA_SERVER_URL</c> environment variable.
	/// </summary>
	public string? ServerUrl { get; init; }

	/// <summary>
	/// Callback invoked when a step (Approval or engine-tool) begins waiting for human
	/// input. Wired up by <see cref="OrchestrationExecutor"/> to fire the
	/// <c>step.awaitingInput</c> hook event with the supplied <see cref="PendingInputRecord"/>
	/// and to start the clock-pause timer when configured. Null when neither is needed.
	/// </summary>
	public Action<PendingInputRecord>? OnAwaitingInput { get; init; }

	/// <summary>
	/// Callback invoked when a step's wait completes (response received, timeout, cancellation).
	/// Wired up by <see cref="OrchestrationExecutor"/> to stop the clock-pause timer.
	/// Null when no clock-pause is in effect.
	/// </summary>
	public Action<string, string>? OnInputResolved { get; init; }

	private readonly ConcurrentDictionary<string, ExecutionResult> _results = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, string> _loopFeedback = new();

	public void AddResult(string stepName, ExecutionResult result)
	{
		_results[stepName] = result;
	}

	public ExecutionResult GetResult(string stepName)
	{
		return _results.TryGetValue(stepName, out var result)
			? result
			: throw new InvalidOperationException($"No result found for step '{stepName}'.");
	}

	/// <summary>
	/// Attempts to get the result for a step by name.
	/// Returns null if no result has been recorded for the step.
	/// </summary>
	public ExecutionResult? TryGetResult(string stepName)
	{
		return _results.TryGetValue(stepName, out var result) ? result : null;
	}

	public IReadOnlyDictionary<string, ExecutionResult> Results => _results;

	/// <summary>Atomically snapshots results before operations such as LINQ sorting materialize them.</summary>
	internal KeyValuePair<string, ExecutionResult>[] SnapshotResults() => _results.ToArray();

	/// <summary>
	/// Whether any dependency ended in a state that blocks this step. A dependency skipped by
	/// its own <c>when:</c> condition does <em>not</em> block (see
	/// <see cref="ExecutionResult.BlocksDependents"/>), which is what lets if/else branches join.
	/// </summary>
	public bool HasAnyDependencyFailed(string[] dependsOn)
	{
		return dependsOn.Any(dep =>
			_results.TryGetValue(dep, out var result) && result.BlocksDependents);
	}

	/// <summary>
	/// Gets the processed content from succeeded dependencies as a dictionary. A dependency that
	/// was skipped by its own <c>when:</c> condition contributes an empty string — the same
	/// contract as an <c>enabled: false</c> step — so it still appears in a Prompt step's
	/// dependency section and <c>{{branch.output}}</c> resolves. Failed, cancelled and
	/// cascade-skipped dependencies are excluded; a step can only run past those through an
	/// outcome-aware condition, and <see cref="TemplateResolver"/> resolves their
	/// <c>{{dep.output}}</c> to the (empty) recorded content while <c>{{dep.status}}</c> and
	/// <c>{{dep.errorMessage}}</c> carry the diagnosis.
	/// </summary>
	public IReadOnlyDictionary<string, string> GetDependencyOutputs(string[] dependsOn)
	{
		var outputs = new Dictionary<string, string>();
		foreach (var dep in dependsOn)
		{
			if (!_results.TryGetValue(dep, out var result))
				continue;

			if (result.Status == ExecutionStatus.Succeeded)
				outputs[dep] = result.Content;
			else if (result.SkipKind == SkipKind.Condition)
				outputs[dep] = string.Empty;
		}
		return outputs;
	}

	/// <summary>
	/// Gets raw dependency outputs as a dictionary (step name -> raw content before any handlers).
	/// Same contract as <see cref="GetDependencyOutputs"/>.
	/// </summary>
	public Dictionary<string, string> GetRawDependencyOutputs(string[] dependsOn)
	{
		var outputs = new Dictionary<string, string>();
		foreach (var dep in dependsOn)
		{
			if (!_results.TryGetValue(dep, out var result))
				continue;

			if (result.Status == ExecutionStatus.Succeeded)
			{
				// Use RawContent if available (content before output handler), otherwise use Content
				outputs[dep] = result.RawContent ?? result.Content;
			}
			else if (result.SkipKind == SkipKind.Condition)
			{
				outputs[dep] = string.Empty;
			}
		}
		return outputs;
	}

	/// <summary>
	/// Removes a step's result so it can be re-executed during a loop iteration.
	/// </summary>
	public void ClearResult(string stepName)
	{
		_results.TryRemove(stepName, out _);
	}

	/// <summary>
	/// Stores feedback from a checker step to be injected into the target step's prompt
	/// during a loop re-execution.
	/// </summary>
	public void SetLoopFeedback(string stepName, string feedback)
	{
		_loopFeedback[stepName] = feedback;
	}

	/// <summary>
	/// Retrieves and clears loop feedback for a step, if any.
	/// Returns null if no feedback is pending.
	/// </summary>
	public string? ConsumeLoopFeedback(string stepName)
	{
		if (_loopFeedback.TryRemove(stepName, out var feedback))
			return feedback;
		return null;
	}
}
