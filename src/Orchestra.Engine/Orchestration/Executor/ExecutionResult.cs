namespace Orchestra.Engine;

/// <summary>
/// Why a step ended as <see cref="ExecutionStatus.Skipped"/>. Determines whether the skip
/// propagates to dependents.
/// </summary>
public enum SkipKind
{
	/// <summary>
	/// A dependency failed, was cancelled, was skipped for the same reason, or reported
	/// <see cref="ExecutionStatus.NoAction"/>. Cascades: dependents of this step are skipped too.
	/// </summary>
	DependencyFailure,

	/// <summary>
	/// The step's own <c>when:</c> condition evaluated to false. Does <em>not</em> cascade:
	/// dependents run and see an empty string as this step's output.
	/// </summary>
	Condition,

	/// <summary>
	/// The step's <c>when:</c> condition could not be evaluated (a syntax error or a failing
	/// function such as an invalid regex). Reported as <see cref="ExecutionStatus.Failed"/> with
	/// <see cref="StepErrorCategory.ConditionError"/>, so this value only appears in diagnostics.
	/// </summary>
	ConditionError,
}

/// <summary>
/// The outcome of one step execution.
/// </summary>
/// <remarks>
/// This is a <c>record</c> so derived results are produced with <c>with</c> expressions
/// (<c>result with { Trace = enriched }</c>), which copy <em>every</em> property. Never
/// rebuild a result by hand-copying fields from another instance: earlier hand-copies in the
/// executor silently dropped <see cref="ErrorDetails"/> and <see cref="ChildOrchestrationInfo"/>,
/// so child-run drill-down templates and persisted SDK error details never survived a run.
/// </remarks>
public record ExecutionResult
{
	public required string Content { get; init; }
	public required ExecutionStatus Status { get; init; }
	/// <summary>When a retry reused this result, identifies the source run without changing execution status.</summary>
	public string? RestoredFromRunId { get; init; }
	public string? ErrorMessage { get; init; }

	/// <summary>
	/// Set when <see cref="Status"/> is <see cref="ExecutionStatus.Skipped"/>; distinguishes a
	/// skip that must cascade to dependents from a <c>when:</c> condition skip that must not.
	/// Null for non-skipped results and for skips recorded before this field existed (treated
	/// as <see cref="SkipKind.DependencyFailure"/>).
	/// </summary>
	public SkipKind? SkipKind { get; init; }

	/// <summary>
	/// Whether this result prevents dependent steps from running. Every non-success blocks
	/// except a skip caused by the step's own <c>when:</c> condition.
	/// </summary>
	public bool BlocksDependents => Status switch
	{
		ExecutionStatus.Succeeded => false,
		ExecutionStatus.Skipped => SkipKind != Engine.SkipKind.Condition,
		ExecutionStatus.Failed or ExecutionStatus.Cancelled or ExecutionStatus.NoAction => true,
		_ => false,
	};

	/// <summary>
	/// The raw content before output handler was applied.
	/// Null when no output handler exists or for non-succeeded results.
	/// </summary>
	public string? RawContent { get; init; }

	/// <summary>
	/// The raw dependency outputs before any prompt construction.
	/// Key is dependency step name, value is the raw output from that step.
	/// </summary>
	public IReadOnlyDictionary<string, string> RawDependencyOutputs { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// The actual prompt that was sent to the LLM (after all substitutions and handlers).
	/// </summary>
	public string? PromptSent { get; init; }

	/// <summary>
	/// The actual model identifier used for this step execution.
	/// </summary>
	public string? ActualModel { get; init; }

	/// <summary>
	/// The model selected by the server at session start.
	/// May differ from the configured model if the server substituted.
	/// </summary>
	public string? SelectedModel { get; init; }

	/// <summary>
	/// SDK-reported metadata for the configured/requested model.
	/// </summary>
	public AvailableModelInfo? RequestedModelInfo { get; init; }

	/// <summary>
	/// SDK-reported metadata for the server-selected model.
	/// </summary>
	public AvailableModelInfo? SelectedModelInfo { get; init; }

	/// <summary>
	/// SDK-reported metadata for the actual model that produced the response.
	/// </summary>
	public AvailableModelInfo? ActualModelInfo { get; init; }

	/// <summary>
	/// Token usage statistics for this step.
	/// </summary>
	public TokenUsage? Usage { get; init; }

	/// <summary>
	/// Detailed execution trace for debugging and inspection.
	/// </summary>
	public StepExecutionTrace? Trace { get; init; }

	/// <summary>
	/// Full paths of files saved by this step via orchestra_save_file.
	/// </summary>
	public string[] SavedFiles { get; init; } = [];

	/// <summary>
	/// History of retry attempts for this step, if retries occurred.
	/// </summary>
	public List<RetryAttemptRecord>? RetryHistory { get; init; }

	/// <summary>
	/// Structured error category for failures.
	/// </summary>
	public StepErrorCategory? ErrorCategory { get; init; }

	/// <summary>
	/// Structured details from the underlying agent session error, when the failure
	/// came from a Copilot SDK <c>session.error</c> event (HTTP status, request id,
	/// upstream URL, stack). Null when the failure had no corresponding SDK payload
	/// (e.g. cancellation, validation, command exit code, no-action override).
	/// Persisted into <c>run.json</c> via <see cref="StepRunRecord.ErrorDetails"/>.
	/// </summary>
	public AgentSessionErrorDetails? ErrorDetails { get; init; }

	/// <summary>
	/// The terminal status the step's LLM observed via <c>orchestra_set_status</c>
	/// before the result was finalised, or <c>null</c> if no such call was made.
	/// Captured even when an outer failure (e.g. agent transport error) ultimately
	/// produced a <see cref="ExecutionStatus.Failed"/> result so the executor-level
	/// swap-retry loop can detect "the LLM already decided" and skip the retry —
	/// otherwise the retry would re-run the prompt, discard the captured override,
	/// and potentially flip an LLM-declared success into a swap-induced failure.
	/// Not persisted into <c>run.json</c>; lives only inside the engine's executor
	/// pipeline.
	/// </summary>
	public ExecutionStatus? CapturedStatusOverride { get; init; }

	/// <summary>
	/// Set only for steps of type <see cref="OrchestrationStepType.Orchestration"/>.
	/// Carries the child run's execution id, per-step results, error message, and
	/// cancellation details, enabling parent templates to drill into the child's data
	/// via <c>{{stepName.executionId}}</c>, <c>{{stepName.steps.&lt;childStep&gt;.output}}</c>,
	/// etc. Null for all other step types.
	/// </summary>
	public ChildOrchestrationInfo? ChildOrchestrationInfo { get; init; }

	/// <summary>
	/// When true, signals that the entire orchestration should complete immediately.
	/// Set by the orchestra_complete engine tool.
	/// </summary>
	public bool OrchestrationCompleteRequested { get; init; }

	/// <summary>
	/// The status to use for orchestration completion when <see cref="OrchestrationCompleteRequested"/> is true.
	/// </summary>
	public ExecutionStatus? OrchestrationCompleteStatus { get; init; }

	/// <summary>
	/// The name of the step that triggered orchestration completion when <see cref="OrchestrationCompleteRequested"/> is true.
	/// </summary>
	public string? OrchestrationCompleteStepName { get; init; }

	/// <summary>
	/// The reason for orchestration completion when <see cref="OrchestrationCompleteRequested"/> is true.
	/// </summary>
	public string? OrchestrationCompleteReason { get; init; }

	public static ExecutionResult Succeeded(
		string content,
		string? rawContent = null,
		Dictionary<string, string>? rawDependencyOutputs = null,
		string? promptSent = null,
		string? actualModel = null,
		TokenUsage? usage = null,
		StepExecutionTrace? trace = null,
		List<RetryAttemptRecord>? retryHistory = null,
		string? selectedModel = null,
		AvailableModelInfo? requestedModelInfo = null,
		AvailableModelInfo? selectedModelInfo = null,
		AvailableModelInfo? actualModelInfo = null,
		string[]? savedFiles = null,
		ChildOrchestrationInfo? childOrchestrationInfo = null) => new()
	{
		Content = content,
		Status = ExecutionStatus.Succeeded,
		RawContent = rawContent,
		RawDependencyOutputs = rawDependencyOutputs ?? [],
		PromptSent = promptSent,
		ActualModel = actualModel,
		SelectedModel = selectedModel,
		RequestedModelInfo = requestedModelInfo,
		SelectedModelInfo = selectedModelInfo,
		ActualModelInfo = actualModelInfo,
		Usage = usage,
		Trace = trace,
		RetryHistory = retryHistory,
		SavedFiles = savedFiles ?? [],
		ChildOrchestrationInfo = childOrchestrationInfo,
	};

	public static ExecutionResult Failed(
		string errorMessage,
		Dictionary<string, string>? rawDependencyOutputs = null,
		string? promptSent = null,
		string? actualModel = null,
		StepExecutionTrace? trace = null,
		StepErrorCategory errorCategory = StepErrorCategory.Unknown,
		List<RetryAttemptRecord>? retryHistory = null,
		string? selectedModel = null,
		AvailableModelInfo? requestedModelInfo = null,
		AvailableModelInfo? selectedModelInfo = null,
		AvailableModelInfo? actualModelInfo = null,
		string[]? savedFiles = null,
		ChildOrchestrationInfo? childOrchestrationInfo = null,
		AgentSessionErrorDetails? errorDetails = null) => new()
	{
		Content = string.Empty,
		Status = ExecutionStatus.Failed,
		ErrorMessage = errorMessage,
		RawDependencyOutputs = rawDependencyOutputs ?? [],
		PromptSent = promptSent,
		ActualModel = actualModel,
		SelectedModel = selectedModel,
		RequestedModelInfo = requestedModelInfo,
		SelectedModelInfo = selectedModelInfo,
		ActualModelInfo = actualModelInfo,
		Trace = trace,
		ErrorCategory = errorCategory,
		ErrorDetails = errorDetails,
		RetryHistory = retryHistory,
		SavedFiles = savedFiles ?? [],
		ChildOrchestrationInfo = childOrchestrationInfo,
	};

	public static ExecutionResult Skipped(string reason, SkipKind skipKind = Engine.SkipKind.DependencyFailure) => new()
	{
		Content = string.Empty,
		Status = ExecutionStatus.Skipped,
		ErrorMessage = reason,
		SkipKind = skipKind,
	};

	/// <summary>
	/// A step whose <c>when:</c> condition evaluated to false. Dependents are not blocked and
	/// see an empty string as this step's output.
	/// </summary>
	public static ExecutionResult SkippedByCondition(string expression) => new()
	{
		Content = string.Empty,
		Status = ExecutionStatus.Skipped,
		ErrorMessage = $"Condition evaluated to false: {expression}",
		SkipKind = Engine.SkipKind.Condition,
	};

	public static ExecutionResult Cancelled(string? errorMessage = null, string[]? savedFiles = null) => new()
	{
		Content = string.Empty,
		Status = ExecutionStatus.Cancelled,
		ErrorMessage = errorMessage ?? "Cancelled",
		SavedFiles = savedFiles ?? [],
	};

	/// <summary>
	/// Creates a NoAction result indicating the step completed but there is nothing to do.
	/// Downstream steps that depend on this step will be skipped.
	/// </summary>
	public static ExecutionResult NoAction(
		string reason,
		Dictionary<string, string>? rawDependencyOutputs = null,
		string? promptSent = null,
		string? actualModel = null,
		TokenUsage? usage = null,
		StepExecutionTrace? trace = null,
		string? selectedModel = null,
		AvailableModelInfo? requestedModelInfo = null,
		AvailableModelInfo? selectedModelInfo = null,
		AvailableModelInfo? actualModelInfo = null,
		string[]? savedFiles = null) => new()
	{
		Content = reason,
		Status = ExecutionStatus.NoAction,
		RawDependencyOutputs = rawDependencyOutputs ?? [],
		PromptSent = promptSent,
		ActualModel = actualModel,
		SelectedModel = selectedModel,
		RequestedModelInfo = requestedModelInfo,
		SelectedModelInfo = selectedModelInfo,
		ActualModelInfo = actualModelInfo,
		Usage = usage,
		Trace = trace,
		SavedFiles = savedFiles ?? [],
	};

	/// <summary>
	/// Creates a result that BOTH sets this step's terminal status AND requests early
	/// completion of the entire orchestration — the non-LLM equivalent of the
	/// <c>orchestra_complete</c> engine tool. Used by executors (e.g. Script steps) that
	/// discover a completion request outside the LLM engine-tool channel. The
	/// <see cref="OrchestrationCompleteRequested"/> flag is consumed generically by the
	/// orchestration executor, so the source step type is irrelevant.
	/// </summary>
	/// <param name="completionStatus">Must be <see cref="ExecutionStatus.Succeeded"/> or
	/// <see cref="ExecutionStatus.Failed"/>.</param>
	public static ExecutionResult Complete(
		ExecutionStatus completionStatus,
		string content,
		string reason,
		string stepName,
		Dictionary<string, string>? rawDependencyOutputs = null,
		StepExecutionTrace? trace = null,
		string[]? savedFiles = null) => new()
	{
		Content = completionStatus == ExecutionStatus.Failed ? string.Empty : content,
		Status = completionStatus,
		ErrorMessage = completionStatus == ExecutionStatus.Failed ? reason : null,
		RawDependencyOutputs = rawDependencyOutputs ?? [],
		Trace = trace,
		SavedFiles = savedFiles ?? [],
		OrchestrationCompleteRequested = true,
		OrchestrationCompleteStatus = completionStatus,
		OrchestrationCompleteReason = reason,
		OrchestrationCompleteStepName = stepName,
	};
}
