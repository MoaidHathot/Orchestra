using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Orchestra.Engine.Diagnostics;

namespace Orchestra.Engine;

public partial class OrchestrationExecutor
{
	/// <summary>
	/// <c>infoType</c> of the <see cref="IOrchestrationReporter.ReportSessionInfo"/> event emitted
	/// when a pre-execution parameter transform (input handler) starts, before the first step.
	/// </summary>
	public const string InputHandlerStartedInfoType = "input-handler-started";

	/// <summary>
	/// <c>infoType</c> of the <see cref="IOrchestrationReporter.ReportSessionInfo"/> event emitted
	/// when the pre-execution parameter transform finishes (or is cancelled). The message
	/// carries the elapsed time so observers can account for the pre-step gap.
	/// </summary>
	public const string InputHandlerCompletedInfoType = "input-handler-completed";

	private readonly IScheduler _scheduler;
	private readonly IAgentProviderRegistry _providerRegistry;
	private readonly IOrchestrationReporter _reporter;
	private readonly IPromptFormatter _promptFormatter;
	private readonly ILoggerFactory _loggerFactory;
	private readonly ILogger<OrchestrationExecutor> _logger;
	private readonly IRunStore _runStore;
	private readonly ICheckpointStore _checkpointStore;
	private readonly IPendingInputStore _pendingInputStore;
	private readonly IHumanInputWaiter _humanInputWaiter;
	private readonly StepExecutorRegistry _stepExecutorRegistry;
	private readonly EngineToolRegistry _engineToolRegistry;
	private readonly string? _dataPath;
	private readonly string? _serverUrl;
	private readonly HookDefinition[] _globalHooks;
	private readonly HostAgentDefaults _hostDefaults;

	/// <summary>
	/// Single-provider convenience constructor. Wraps <paramref name="agentBuilder"/> in a
	/// <see cref="SingleAgentProviderRegistry"/> so every step resolves to the one builder —
	/// the historical behaviour. Prefer the <see cref="IAgentProviderRegistry"/> overload for
	/// multi-provider hosts that want per-step / per-orchestration provider selection.
	/// </summary>
	public OrchestrationExecutor(
		IScheduler scheduler,
		AgentBuilder agentBuilder,
		IOrchestrationReporter reporter,
		ILoggerFactory loggerFactory,
		IPromptFormatter? promptFormatter = null,
		IRunStore? runStore = null,
		ICheckpointStore? checkpointStore = null,
		StepExecutorRegistry? stepExecutorRegistry = null,
		EngineToolRegistry? engineToolRegistry = null,
		IMcpResolver? mcpResolver = null,
		IChildOrchestrationLauncher? childLauncher = null,
		HookDefinition[]? globalHooks = null,
		string? dataPath = null,
		string? serverUrl = null,
		IPendingInputStore? pendingInputStore = null,
		IHumanInputWaiter? humanInputWaiter = null,
		HostAgentDefaults? hostDefaults = null)
		: this(
			scheduler,
			new SingleAgentProviderRegistry(agentBuilder),
			reporter,
			loggerFactory,
			promptFormatter,
			runStore,
			checkpointStore,
			stepExecutorRegistry,
			engineToolRegistry,
			mcpResolver,
			childLauncher,
			globalHooks,
			dataPath,
			serverUrl,
			pendingInputStore,
			humanInputWaiter,
			hostDefaults)
	{
	}

	/// <param name="hostDefaults">
	/// Host-wide fallbacks (model, reasoning level) applied to Prompt steps when neither the
	/// step nor the orchestration specifies a value. Null means no host fallbacks.
	/// </param>
	public OrchestrationExecutor(
		IScheduler scheduler,
		IAgentProviderRegistry providerRegistry,
		IOrchestrationReporter reporter,
		ILoggerFactory loggerFactory,
		IPromptFormatter? promptFormatter = null,
		IRunStore? runStore = null,
		ICheckpointStore? checkpointStore = null,
		StepExecutorRegistry? stepExecutorRegistry = null,
		EngineToolRegistry? engineToolRegistry = null,
		IMcpResolver? mcpResolver = null,
		IChildOrchestrationLauncher? childLauncher = null,
		HookDefinition[]? globalHooks = null,
		string? dataPath = null,
		string? serverUrl = null,
		IPendingInputStore? pendingInputStore = null,
		IHumanInputWaiter? humanInputWaiter = null,
		HostAgentDefaults? hostDefaults = null)
	{
		_scheduler = scheduler;
		_providerRegistry = string.IsNullOrWhiteSpace(hostDefaults?.Provider) ? providerRegistry : new DefaultAgentProviderRegistry(providerRegistry, hostDefaults.Provider);
		_reporter = reporter;
		_promptFormatter = promptFormatter ?? DefaultPromptFormatter.Instance;
		_loggerFactory = loggerFactory;
		_logger = loggerFactory.CreateLogger<OrchestrationExecutor>();
		_runStore = runStore ?? NullRunStore.Instance;
		_checkpointStore = checkpointStore ?? NullCheckpointStore.Instance;
		_pendingInputStore = pendingInputStore ?? NullPendingInputStore.Instance;
		_humanInputWaiter = humanInputWaiter ?? NullHumanInputWaiter.Instance;
		_globalHooks = MarkHookSources(globalHooks ?? [], HookSource.Global);
		_dataPath = dataPath;
		_serverUrl = serverUrl;
		_hostDefaults = hostDefaults ?? HostAgentDefaults.None;
		_engineToolRegistry = engineToolRegistry ?? EngineToolRegistry.CreateDefault();

		// If no registry is provided, create a default one with all built-in step types
		if (stepExecutorRegistry is not null)
		{
			_stepExecutorRegistry = stepExecutorRegistry;
		}
		else
		{
			var promptExecutor = new PromptExecutor(_providerRegistry, reporter, _promptFormatter, loggerFactory.CreateLogger<PromptExecutor>(), _engineToolRegistry, mcpResolver,
				pendingInputStore: _pendingInputStore,
				humanInputWaiter: _humanInputWaiter,
				serverUrl: _serverUrl,
				planHistory: _runStore as IPlanHistoryStore);
			_stepExecutorRegistry = new StepExecutorRegistry()
				.Register(new PromptStepExecutor(promptExecutor))
				.Register(new DecisionStepExecutor(_providerRegistry, reporter, loggerFactory.CreateLogger<DecisionStepExecutor>()))
				.Register(new HttpStepExecutor(reporter, loggerFactory.CreateLogger<HttpStepExecutor>()))
				.Register(new TransformStepExecutor(loggerFactory.CreateLogger<TransformStepExecutor>(), reporter))
				.Register(new CommandStepExecutor(reporter, loggerFactory.CreateLogger<CommandStepExecutor>()))
				.Register(new ScriptStepExecutor(reporter, loggerFactory.CreateLogger<ScriptStepExecutor>()))
				.Register(new ApprovalStepExecutor(_pendingInputStore, _humanInputWaiter, reporter, loggerFactory.CreateLogger<ApprovalStepExecutor>()));

			// Only register the Orchestration step executor when a launcher is supplied;
			// without one there is no way to invoke child orchestrations.
			if (childLauncher is not null)
			{
				_stepExecutorRegistry.Register(new OrchestrationStepExecutor(
					childLauncher,
					_providerRegistry,
					reporter,
					loggerFactory.CreateLogger<OrchestrationStepExecutor>()));
			}
		}
	}

	/// <summary>
	/// Resolves the distinct set of agent builders whose run scopes must be opened for this
	/// run: one per provider referenced by a Prompt or Decision step, plus the host default provider when
	/// this executor will itself run a transform agent (a trigger input handler, or a
	/// parent-supplied child-orchestration input handler — both arrive as
	/// <c>preExecutionParameterTransform</c> and execute inside this run scope). Child
	/// orchestrations open their own scopes, so an invocation step in this orchestration does
	/// not require a scope here. Pure non-agent orchestrations open zero scopes.
	/// Reference-distinct so aliases collapse to one scope.
	/// </summary>
	private List<AgentBuilder> ResolveRunScopeBuilders(Orchestration orchestration, bool needsHostDefaultProvider, CheckpointData? checkpoint)
	{
		var seen = new HashSet<AgentBuilder>(ReferenceEqualityComparer.Instance);
		var builders = new List<AgentBuilder>();
		var prompts = orchestration.Steps.OfType<PromptOrchestrationStep>().ToDictionary(s => s.Name);

		void Add(string? providerName, bool forDecision = false)
		{
			var builder = _providerRegistry.Resolve(providerName);
			// A single-provider registry resolves every name to its sole builder. Don't launch
			// an unrelated worker; the Decision executor reports the unsupported step if it runs.
			if (forDecision && builder is not IDecisionProvider)
				return;
			if (seen.Add(builder))
				builders.Add(builder);
		}

		foreach (var prompt in prompts.Values)
		{
			if (!prompt.Enabled || checkpoint?.CompletedSteps.ContainsKey(prompt.Name) == true)
				continue;
			Add(prompt.Provider ?? orchestration.DefaultProvider);
			// A pending checker may revise an already checkpointed target. Its provider is
			// still needed, even though the target's initial DAG execution will be restored.
			if (prompt.Loop is { } loop && prompts.TryGetValue(loop.Target, out var target) && target.Enabled)
				Add(target.Provider ?? orchestration.DefaultProvider);
		}
		// Decisions lease the same Copilot worker pool as prompts, including in otherwise all-OpenCode runs.
		if (orchestration.Steps.OfType<DecisionOrchestrationStep>().Any(s => s.Enabled && checkpoint?.CompletedSteps.ContainsKey(s.Name) != true))
			Add(DecisionOrchestrationStep.ProviderName, forDecision: true);

		// Trigger / child-orchestration input-handler transforms run inside THIS scope on the
		// host default provider (a small JSON-shaping call). We do NOT open the default scope
		// unconditionally: an all-OpenCode orchestration on a Copilot-default host must not
		// spin up (or fail to spin up) an unused Copilot pool.
		if (needsHostDefaultProvider)
			Add(null);

		return builders;
	}

	/// <summary>
	/// Aggregates the run-scoped client diagnostic across every registered provider builder
	/// for the AsyncLocal-flow trace logs. Best-effort; null diagnostics render as "null".
	/// </summary>
	private string RunScopedClientDiagnostics()
		=> string.Join("; ", _providerRegistry.Builders.Select(b => b.GetRunScopedClientDiagnostic() ?? "null"));

	/// <summary>
	/// Disposes a set of run scopes (one per provider) as a single <see cref="IAsyncDisposable"/>.
	/// Disposal is best-effort across all scopes: a fault disposing one scope does not prevent
	/// the others from being disposed; the first fault is rethrown after all have been attempted.
	/// </summary>
	private sealed class CompositeAsyncDisposable : IAsyncDisposable
	{
		private readonly IReadOnlyList<IAsyncDisposable> _disposables;

		public CompositeAsyncDisposable(IReadOnlyList<IAsyncDisposable> disposables)
		{
			_disposables = disposables;
		}

		public async ValueTask DisposeAsync()
		{
			Exception? first = null;
			foreach (var disposable in _disposables)
			{
				try
				{
					await disposable.DisposeAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					first ??= ex;
				}
			}

			if (first is not null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
		}
	}

	public async Task<OrchestrationResult> ExecuteAsync(
		Orchestration orchestration,
		Dictionary<string, string>? parameters = null,
		string? triggerId = null,
		Func<CancellationToken, Task<Dictionary<string, string>?>>? preExecutionParameterTransform = null,
		RetryMetadata? retryMetadata = null,
		ParentExecutionContext? parentContext = null,
		string? executionIdOverride = null,
		ResolveCancellationCauseDelegate? resolveExternalCancellationCause = null,
		string? triggeredBy = null,
		CancellationToken cancellationToken = default)
	{
		LogStartingOrchestration(orchestration.Name);

		parameters = ValidateAndApplyDefaults(orchestration, parameters);

		// Scheduler validates the DAG (detects cycles, missing deps)
		_ = _scheduler.Schedule(orchestration);

		// Validate all template expressions before execution
		var parseValidation = TemplateExpressionValidator.ValidateOrchestration(orchestration);
		if (!parseValidation.IsValid)
			throw new InvalidOperationException(parseValidation.FormatErrors());

		// Apply orchestration-level timeout if configured
		CancellationTokenSource? orchestrationTimeoutCts = null;
		var effectiveCancellationToken = cancellationToken;

		if (orchestration.TimeoutSeconds is > 0)
		{
			orchestrationTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			orchestrationTimeoutCts.CancelAfter(TimeSpan.FromSeconds(orchestration.TimeoutSeconds.Value));
			effectiveCancellationToken = orchestrationTimeoutCts.Token;
			LogOrchestrationTimeout(orchestration.Name, orchestration.TimeoutSeconds.Value);
		}

		using var runScope = OrchestraDiagnostics.BeginRun(orchestration.Name, triggerId, isResume: false);
		try
		{
			var result = await ExecuteCoreAsync(orchestration, parameters, triggerId, effectiveCancellationToken, cancellationToken, preExecutionParameterTransform: preExecutionParameterTransform, retryMetadata: retryMetadata, parentContext: parentContext, executionIdOverride: executionIdOverride, orchestrationTimeoutCts: orchestrationTimeoutCts, resolveExternalCancellationCause: resolveExternalCancellationCause, triggeredBy: triggeredBy);
			runScope.Complete(result);
			return result;
		}
		catch (OperationCanceledException) when (orchestrationTimeoutCts is not null && orchestrationTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			LogOrchestrationTimedOut(orchestration.Name, orchestration.TimeoutSeconds!.Value);
			var timeout = new TimeoutException($"Orchestration '{orchestration.Name}' timed out after {orchestration.TimeoutSeconds} seconds.");
			runScope.Fault(timeout);
			throw timeout;
		}
		catch (Exception ex)
		{
			runScope.Fault(ex);
			throw;
		}
		finally
		{
			orchestrationTimeoutCts?.Dispose();
		}
	}

	private async Task<OrchestrationResult> ExecuteCoreAsync(
		Orchestration orchestration,
		Dictionary<string, string>? parameters,
		string? triggerId,
		CancellationToken cancellationToken,
		CancellationToken externalCancellationToken,
		CheckpointData? checkpoint = null,
		Func<CancellationToken, Task<Dictionary<string, string>?>>? preExecutionParameterTransform = null,
		RetryMetadata? retryMetadata = null,
		ParentExecutionContext? parentContext = null,
		string? executionIdOverride = null,
		CancellationTokenSource? orchestrationTimeoutCts = null,
		ResolveCancellationCauseDelegate? resolveExternalCancellationCause = null,
		string? triggeredBy = null)
	{
		var attemptStartedAt = DateTimeOffset.UtcNow;
		var runId = retryMetadata?.OverrideRunId ?? checkpoint?.RunId ?? executionIdOverride ?? Guid.NewGuid().ToString("N")[..12];
		var runStartedAt = checkpoint?.StartedAt ?? attemptStartedAt;
		OrchestraDiagnostics.TagCurrentRun(runId);
		var effectiveMaxConcurrency = orchestration.MaxConcurrency ?? _hostDefaults.MaxConcurrency;
		if (effectiveMaxConcurrency is <= 0)
			throw new InvalidOperationException($"Orchestration '{orchestration.Name}' has an invalid maxConcurrency of {effectiveMaxConcurrency}; it must be a positive integer.");

		// Create run-scoped agent pools for isolation: each orchestration run gets its own
		// per-provider worker pool(s). All steps within this run share the pool for their
		// provider (each step gets its own session). Pools are disposed when the run ends.
		//
		// Multi-provider: a single run may mix providers across steps, so we open one run
		// scope per distinct provider the run will actually use. The CreateRunScopeAsync calls
		// MUST be made synchronously here (before the first await) so each builder's AsyncLocal
		// run-scope holder propagates to the step-execution continuation; calling them inside a
		// nested async helper would lose the holder. We therefore start all scopes synchronously,
		// collect their hot tasks, and only then await them together.
		LogRunScopeAboutToCreate(runId, Environment.CurrentManagedThreadId);
		var runScopeBuilders = ResolveRunScopeBuilders(orchestration, needsHostDefaultProvider: preExecutionParameterTransform is not null, checkpoint);
		using var runScopeStartupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var runScopeStartTasks = new List<Task<IAsyncDisposable>>(runScopeBuilders.Count);
		IAsyncDisposable[] openedRunScopes;
		try
		{
			foreach (var scopeBuilder in runScopeBuilders)
			{
				// Keep this call in THIS execution context: moving it into an async helper
				// would lose the builder's AsyncLocal holder before step workers inherit it.
				var starting = scopeBuilder.CreateRunScopeAsync(orchestration.AgentPool, runScopeStartupCts.Token);
				runScopeStartTasks.Add(ObserveRunScopeStartupAsync(starting, runScopeStartupCts, runId));
			}
			openedRunScopes = await Task.WhenAll(runScopeStartTasks).ConfigureAwait(false);
		}
		catch
		{
			await CancelRunScopeStartupAsync(runScopeStartupCts, runId).ConfigureAwait(false);
			foreach (var starting in runScopeStartTasks)
			{
				IAsyncDisposable scope;
				try
				{ scope = await starting.ConfigureAwait(false); }
				catch { continue; } // Preserve the original startup failure.
				try
				{ await scope.DisposeAsync().ConfigureAwait(false); }
				catch (Exception ex) { LogRunScopeCleanupFailed(ex, runId); }
			}
			throw;
		}
		await using var runScope = new CompositeAsyncDisposable(openedRunScopes);
		LogRunScopeReady(runId, Environment.CurrentManagedThreadId);

		// Pre-execution parameter transform (e.g. trigger InputHandlerPrompt) runs INSIDE the
		// run scope so it shares the orchestration's CLI process — it gets its own session,
		// not its own CLI subprocess. The runtime validation of template expressions runs
		// AFTER the transform so transformed parameters are validated against the orchestration.
		//
		// This phase happens before any step starts and can take minutes for an LLM-backed
		// handler working on a large payload, so it is reported explicitly: without these
		// events an observer sees a "Running, 0/N steps" run with no output at all.
		if (preExecutionParameterTransform is not null)
		{
			LogInputHandlerStarted(runId, orchestration.Name);
			_reporter.ReportSessionInfo(InputHandlerStartedInfoType,
				"Transforming input parameters via the input handler before the first step starts.");
			var inputHandlerStopwatch = System.Diagnostics.Stopwatch.StartNew();
			Dictionary<string, string>? transformed;
			try
			{
				transformed = await preExecutionParameterTransform(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				inputHandlerStopwatch.Stop();
				LogInputHandlerCancelled(runId, orchestration.Name, inputHandlerStopwatch.Elapsed.TotalSeconds);
				_reporter.ReportSessionInfo(InputHandlerCompletedInfoType,
					$"Input handler cancelled after {inputHandlerStopwatch.Elapsed.TotalSeconds:F1}s.");
				throw;
			}
			inputHandlerStopwatch.Stop();
			var replaced = transformed is not null;
			LogInputHandlerCompleted(runId, orchestration.Name, inputHandlerStopwatch.Elapsed.TotalSeconds, replaced);
			_reporter.ReportSessionInfo(InputHandlerCompletedInfoType,
				replaced
					? $"Input handler produced {transformed!.Count} parameter(s) in {inputHandlerStopwatch.Elapsed.TotalSeconds:F1}s."
					: $"Input handler finished in {inputHandlerStopwatch.Elapsed.TotalSeconds:F1}s; keeping the untransformed parameters.");
			if (transformed is not null)
			{
				parameters = transformed;
			}
		}

		var effectiveParams = parameters ?? [];

		// Validate template expressions against final parameters (post-transform).
		var runtimeValidation = TemplateExpressionValidator.ValidateRuntime(orchestration, effectiveParams);
		if (!runtimeValidation.IsValid)
			throw new InvalidOperationException(runtimeValidation.FormatErrors());

		// Create temp file store if a data path is configured
		OrchestrationTempFileStore? tempFileStore = null;
		if (_dataPath is not null)
		{
			tempFileStore = new OrchestrationTempFileStore(_dataPath, orchestration.Name, runId);
		}

		var hookRuntime = new HookRuntime(_loggerFactory, _serverUrl, _reporter);
		var hooks = CombineHooks(_globalHooks, orchestration.Hooks);
		var hookExecutions = new ConcurrentQueue<HookExecutionRecord>();
		var stepResults = new ConcurrentDictionary<string, ExecutionResult>();
		var stepRecords = new ConcurrentDictionary<string, StepRunRecord>();
		var allStepRecords = new ConcurrentDictionary<string, StepRunRecord>();

		// Build the lookup once so the awaiting-input callback can find the step entry.
		var allSteps = orchestration.Steps.ToDictionary(s => s.Name, s => s);

		// Wire clock-pause: when a step begins waiting we record the start; when it ends
		// we re-arm the orchestration timeout CTS to compensate for the waited duration.
		var clockPause = orchestration.PauseTimeoutDuringWait
			&& orchestrationTimeoutCts is not null
			&& orchestration.TimeoutSeconds is > 0
			? new ClockPauseTracker(orchestrationTimeoutCts, orchestration.TimeoutSeconds.Value, attemptStartedAt)
			: null;

		// Per-run step concurrency cap: orchestration value, else host default, else unbounded.
		// Deliberately not disposed: early termination (orchestra_complete, onStepFailure=stop)
		// resolves pending step TCSs while steps are still in flight, so this method can return
		// before a running step's finally-block Release(); a SemaphoreSlim without a wait handle
		// owns no unmanaged resources, so leaving it to the GC is the correct choice.
		var stepConcurrencyLimiter = effectiveMaxConcurrency is { } cap ? new SemaphoreSlim(cap, cap) : null;
		if (stepConcurrencyLimiter is not null)
			LogStepConcurrencyLimit(orchestration.Name, effectiveMaxConcurrency!.Value);

		// Shared run cancellation also includes explicit completion / fail-fast signals.
		using var orchestrationCompleteCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var effectiveStepToken = orchestrationCompleteCts.Token;
		var context = new OrchestrationExecutionContext
		{
			RunCancellationToken = effectiveStepToken,
			DefinitionHash = orchestration.DefinitionHash,
			ResolveExternalCancellationCause = resolveExternalCancellationCause,
			Parameters = effectiveParams,
			OrchestrationInfo = new OrchestrationInfo(
				orchestration.Name,
				orchestration.Version,
				runId,
				runStartedAt,
				orchestration.SourcePath,
				orchestration.SourceDirectory),
			RootExecutionId = parentContext is null
				? runId
				: (parentContext.RootExecutionId ?? parentContext.ParentExecutionId),
			Variables = orchestration.Variables,
			DefaultSystemPromptMode = orchestration.DefaultSystemPromptMode,
			DefaultCapturePlans = orchestration.DefaultCapturePlans,
			DefaultEnableConfigDiscovery = orchestration.DefaultEnableConfigDiscovery,
			DefaultEnableOnDemandInstructionDiscovery = orchestration.DefaultEnableOnDemandInstructionDiscovery,
			DefaultRetryPolicy = orchestration.DefaultRetryPolicy,
			DefaultModel = orchestration.DefaultModel ?? _hostDefaults.Model,
			DefaultReasoningLevel = orchestration.DefaultReasoningLevel ?? _hostDefaults.ReasoningLevel,
			DefaultProvider = orchestration.DefaultProvider,
			DefaultStepTimeoutSeconds = orchestration.DefaultStepTimeoutSeconds,
			StepConcurrencyLimiter = stepConcurrencyLimiter,
			DefaultEnableTools = orchestration.DefaultEnableTools,
			DefaultPermissionPolicy = orchestration.DefaultPermissionPolicy,
			DefaultSandboxPolicy = orchestration.DefaultSandboxPolicy,
			DefaultFailOnToolError = orchestration.DefaultFailOnToolError,
			PauseTimeoutDuringWait = orchestration.PauseTimeoutDuringWait,
			TempFileStore = tempFileStore,
			ServerUrl = _serverUrl,
			OnAwaitingInput = hooks.Length == 0 && clockPause is null ? null : record =>
			{
				clockPause?.BeginWait();
				if (hooks.Length > 0)
				{
					_ = FireAwaitingInputHookSafeAsync(
						hookRuntime, hooks, orchestration, runId, runStartedAt, triggerId,
						stepRecords, allSteps, record, hookExecutions);
				}
			},
			OnInputResolved = clockPause is null ? null : (_, _) => clockPause.EndWait(),
		};

		// Track orchestration-complete signal details (set by the step that triggers it)
		ExecutionStatus? orchestrationCompleteStatus = null;
		string? orchestrationCompleteReason = null;
		string? orchestrationCompleteStepName = null;

		// Name of the step whose failure triggered onStepFailure=stop (null when it did not fire).
		string? stopTriggeredByStep = null;

		// Step lookup is already built above so the hook callback can find the step entry.

		if (checkpoint is null)
		{
			await SaveInitialCheckpointAsync(runId, orchestration, runStartedAt, effectiveParams, triggerId, CancellationToken.None);
		}

		// Resolution order for the persisted trigger source:
		//   1. retryMetadata.TriggeredBy - a retry preserves the original run's source.
		//   2. triggeredBy - the host's explicit launch context (e.g. "scheduler", "watcher:<name>",
		//      "orchestration:<parent>", "mcp").
		//   3. "manual" - final fallback for direct ExecuteAsync calls without context.
		// Without (2), runs invoked via the data-plane MCP or as child orchestrations were
		// previously persisted as "manual", losing the parent/lineage information that was
		// available on the in-memory ChildLaunchRequest.
		var resolvedTriggeredBy = retryMetadata?.TriggeredBy ?? triggeredBy ?? "manual";
		context.PlanRun = new PlanRunIdentity(runId, orchestration.Name, orchestration.Version, resolvedTriggeredBy, runStartedAt);

		// Where the run store will persist this run (the folder is created when the record is
		// saved). Resolved once so the early run-context, the final run-context and the persisted
		// record all agree.
		var runDirectory = _runStore.ResolveRunDirectory(orchestration.Name, orchestration.Version, resolvedTriggeredBy, runStartedAt, runId);

		// Tell live viewers about the run as soon as it exists - id, trigger source and the run
		// directory - instead of only at the end. Resolved variables and accessed environment
		// variables are not known yet; the complete context is reported again after the run.
		_reporter.ReportRunContext(new RunContext
		{
			RunId = runId,
			OrchestrationName = orchestration.Name,
			OrchestrationVersion = orchestration.Version,
			StartedAt = runStartedAt,
			TriggeredBy = resolvedTriggeredBy,
			TriggerId = triggerId,
			Parameters = effectiveParams,
			Variables = orchestration.Variables,
			DataDirectory = runDirectory,
		});
		// Restore completed steps from checkpoint if resuming
		if (checkpoint is not null)
		{
			LogResumingFromCheckpoint(orchestration.Name, runId, checkpoint.CompletedSteps.Count);

			foreach (var (stepName, stepCheckpoint) in checkpoint.CompletedSteps)
			{
				var result = stepCheckpoint.ToExecutionResult();
				if (retryMetadata is not null)
					result = result with { RestoredFromRunId = retryMetadata.RetriedFromRunId };
				foreach (var savedFile in result.SavedFiles)
				{
					tempFileStore?.RegisterFileForStep(stepName, savedFile, includeInAllFiles: true);
				}
				context.AddResult(stepName, result);
				stepResults[stepName] = result;

				// Build a step record for the restored step
				if (allSteps.TryGetValue(stepName, out var step))
				{
					var record = BuildStepRecord(step, result, effectiveParams, stepCheckpoint.SourceStartedAt ?? checkpoint.StartedAt,
						completedAt: stepCheckpoint.SourceCompletedAt ?? checkpoint.CheckpointedAt, restored: stepCheckpoint);
					stepRecords[stepName] = record;
					allStepRecords[stepName] = record;
					// Publish restored checkpoint records so resumed runs surface their
					// completed steps via mid-run drill-in too (not just freshly-executed ones).
					_reporter.PublishStepRecord(stepName, record);
					_reporter.ReportStepOutput(stepName, result.Content);
				}
			}

			// Rehydrate ChildOrchestrationInfo for any restored Orchestration step.
			//
			// The checkpoint persists ONLY the pointer triple (child executionId / name /
			// status) — not the child's full per-step content — to keep checkpoints small
			// even for deeply-nested orchestration trees. Here we load each child's own
			// run.json via IRunStore and reconstruct the ChildOrchestrationInfo so that
			// downstream steps in this retry can resolve template bindings like
			// {{stepName.steps.<childStep>.output}} and {{stepName.executionId}}, exactly
			// as they would in a fresh run.
			//
			// Failure modes degrade gracefully:
			//   - No IRunStore wired                  → skip; bindings stay unresolved (today's behavior).
			//   - Child's run.json deleted / missing  → skip that step; other steps unaffected.
			//   - Pointer triple null (legacy ckpt)   → skip that step.
			//
			// One disk read per Orchestration step in the parent's lineage — typically
			// a handful per parent, well below 100ms total even for deeply nested cases.
			if (_runStore is not NullRunStore)
			{
				foreach (var (stepName, stepCheckpoint) in checkpoint.CompletedSteps)
				{
					if (stepCheckpoint.ChildExecutionId is null
						|| stepCheckpoint.ChildOrchestrationName is null)
					{
						continue;
					}

					OrchestrationRunRecord? childRecord;
					try
					{
						childRecord = await _runStore.GetRunAsync(
							stepCheckpoint.ChildOrchestrationName,
							stepCheckpoint.ChildExecutionId,
							cancellationToken).ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						LogChildRehydrationFailed(stepName, stepCheckpoint.ChildExecutionId, ex);
						continue;
					}

					if (childRecord is null)
					{
						LogChildRehydrationMissing(stepName, stepCheckpoint.ChildExecutionId);
						continue;
					}

					var rehydrated = ProjectRehydratedChildInfo(stepCheckpoint, childRecord);

					// Overwrite the previously-restored result with one that carries the
					// rehydrated ChildOrchestrationInfo. The execution shape is otherwise
					// unchanged — only the child-info side-channel is populated.
					if (!stepResults.TryGetValue(stepName, out var restored))
					{
						continue;
					}
					var enriched = restored with { ChildOrchestrationInfo = rehydrated };
					context.AddResult(stepName, enriched);  // overwrites
					stepResults[stepName] = enriched;
				}
			}
		}

		await using var checkpointWriter = _checkpointStore is NullCheckpointStore ? null : new RunCheckpointWriter(
			checkpoint?.CompletedSteps,
			(completed, token) => _checkpointStore.SaveCheckpointAsync(new CheckpointData
			{
				RunId = runId,
				OrchestrationName = orchestration.Name,
				StartedAt = runStartedAt,
				CheckpointedAt = DateTimeOffset.UtcNow,
				Parameters = effectiveParams,
				TriggerId = triggerId,
				CompletedSteps = completed,
			}, token));

		// Track completion via TaskCompletionSource per step
		var completionSources = new Dictionary<string, TaskCompletionSource<ExecutionResult>>();
		foreach (var step in orchestration.Steps)
		{
			completionSources[step.Name] = new TaskCompletionSource<ExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

			// For resumed steps, immediately complete the TCS
			if (stepResults.ContainsKey(step.Name))
			{
				completionSources[step.Name].TrySetResult(stepResults[step.Name]);
			}
		}

		// Build reverse dependency map: step -> list of steps that depend on it
		var dependents = new Dictionary<string, List<string>>();
		foreach (var step in orchestration.Steps)
		{
			dependents[step.Name] = [];
		}
		foreach (var step in orchestration.Steps)
		{
			foreach (var dep in step.DependsOn)
			{
				dependents[dep].Add(step.Name);
			}
		}

		var totalSteps = orchestration.Steps.Length;
		// Readiness is separate from visible output: a step may publish intermediate loop
		// results while its hooks/checkpoint are still running. Count each settled edge once
		// instead of repeatedly scanning every dependency of a wide join.
		var remainingDependencies = orchestration.Steps.ToDictionary(
			s => s.Name, s => new RemainingDependencies(s.DependsOn.Count(dep => !completionSources[dep].Task.IsCompleted)));

		// Guards against launching the same step twice when multiple
		// dependencies complete simultaneously and both try to launch it.
		var launchedSteps = new ConcurrentDictionary<string, byte>();
		var stepWorkers = new ConcurrentBag<Task>();

		async Task RecordStepResultAsync(OrchestrationStep step, ExecutionResult result, DateTimeOffset startedAt, int? iteration)
		{
			context.AddResult(step.Name, result);
			stepResults[step.Name] = result;
			var record = BuildStepRecord(step, result, effectiveParams, startedAt, iteration);
			stepRecords[step.Name] = record;
			var key = iteration is { } number ? $"{step.Name}:iteration-{number}" : step.Name;
			allStepRecords[key] = record;
			_reporter.PublishStepRecord(step.Name, record);
			if (key != step.Name)
				_reporter.PublishStepRecord(key, record);
			await ExecuteStepHooksAsync(hookRuntime, hooks, orchestration, context, runId, runStartedAt, triggerId, stepRecords, allSteps, record, hookExecutions, finalContent: null, cancellationToken: CancellationToken.None).ConfigureAwait(false);
			ReportStepCompletion(step, result);
		}

		// Launch a step when all its dependencies are complete
		void TryLaunchStep(string stepName)
		{
			// Skip steps that were already completed from checkpoint
			if (stepResults.ContainsKey(stepName))
				return;

			// Atomically claim the launch — only the first caller proceeds
			if (!launchedSteps.TryAdd(stepName, 0))
				return;

			LogStepLaunchScheduled(stepName, Environment.CurrentManagedThreadId);
			if (_logger.IsEnabled(LogLevel.Debug))
				LogAsyncLocalDiagnostic("before-TaskRun", RunScopedClientDiagnostics(), Environment.CurrentManagedThreadId);

			StartStepWorker(async () =>
			{
				LogStepTaskStarted(stepName, Environment.CurrentManagedThreadId);
				if (_logger.IsEnabled(LogLevel.Debug))
					LogAsyncLocalDiagnostic("inside-TaskRun", RunScopedClientDiagnostics(), Environment.CurrentManagedThreadId);
				var step = allSteps[stepName];
				_stepExecutorRegistry.TryResolve(step.Type, out var stepExecutor);
				var stepStartedAt = DateTimeOffset.UtcNow;

				// True when a fail-fast (onStepFailure=stop), orchestra_complete or external-cancel
				// block already recorded this step as Cancelled - with its cause - while it was in
				// flight. The step's own late Cancelled result carries no cause and would race the
				// post-run cause enrichment (which may already have run once every TCS resolved),
				// so it must not replace the pre-recorded one.
				bool CancellationAlreadyRecorded()
					=> stepResults.TryGetValue(step.Name, out var pre) && pre.Status == ExecutionStatus.Cancelled;

				try
				{
					var stepActivity = OrchestraDiagnostics.BeginStep(orchestration.Name, step);
					var result = await ExecuteWithRetryAsync(step, stepExecutor, context, stepResults, effectiveStepToken);
					OrchestraDiagnostics.EndStep(stepActivity, orchestration.Name, step, result, stepStartedAt);

					if (result.Status == ExecutionStatus.Cancelled && CancellationAlreadyRecorded())
					{
						result = result with { ErrorMessage = stepResults[step.Name].ErrorMessage };
					}

					await RecordStepResultAsync(step, result, stepStartedAt, iteration: null);
					var resultStepName = step.Name;
					KeyValuePair<string, ExecutionResult>? revisedTarget = null;

					// Handle loop if configured (loop is a Prompt-only feature)
					if (step is PromptOrchestrationStep promptStep && promptStep.Loop is not null
						&& result.Status == ExecutionStatus.Succeeded && !result.OrchestrationCompleteRequested)
					{
						(resultStepName, result) = await HandleLoopAsync(promptStep, allSteps, context, stepResults, RecordStepResultAsync, effectiveStepToken);
						if (stepResults.TryGetValue(promptStep.Loop.Target, out var targetResult))
							revisedTarget = new(promptStep.Loop.Target, targetResult);
					}

					// Save checkpoint before signaling completion so the checkpoint
					// is durable before dependents or WhenAll observers proceed.
					if (checkpointWriter is not null)
					{
						await SaveCheckpointAfterStepAsync(checkpointWriter, runId, orchestration.Name,
							step.Name, stepResults[step.Name], revisedTarget, totalSteps, externalCancellationToken);
					}

					// Fail fast: with onStepFailure=stop, the first Failed step cancels everything
					// still pending. Mirrors the orchestra_complete path below, but the run keeps
					// its Failed status (OrchestrationResult.From ranks Failed above Cancelled) and
					// the cancelled steps carry a StepFailureStop cause.
					if (result.Status == ExecutionStatus.Failed
						&& orchestration.OnStepFailure == StepFailurePolicy.Stop
						&& !orchestrationCompleteCts.IsCancellationRequested
						&& Interlocked.CompareExchange(ref stopTriggeredByStep, resultStepName, null) is null)
					{
						LogStepFailureStop(resultStepName, result.ErrorMessage ?? "(no message)");
						try
						{ orchestrationCompleteCts.Cancel(); }
						catch (ObjectDisposedException) { }

						var stopReason = $"Cancelled: step '{resultStepName}' failed and onStepFailure is 'stop'";
						foreach (var (name, tcs) in completionSources)
						{
							if (!stepResults.ContainsKey(name))
							{
								var cancelledResult = ExecutionResult.Cancelled(stopReason);
								context.AddResult(name, cancelledResult);
								stepResults[name] = cancelledResult;

								var cancelRecord = BuildStepRecord(allSteps[name], cancelledResult, effectiveParams, DateTimeOffset.UtcNow);
								stepRecords[name] = cancelRecord;
								allStepRecords[name] = cancelRecord;
								_reporter.PublishStepRecord(name, cancelRecord);

								_reporter.ReportStepCancelled(name);
								tcs.TrySetResult(cancelledResult);
							}
						}
					}

					// Check if this step requested orchestration completion
					if (result.OrchestrationCompleteRequested
						&& Interlocked.CompareExchange(ref orchestrationCompleteStepName, resultStepName, null) is null)
					{
						// The first signal owns the terminal metadata. A late provider response
						// after cancellation must not replace its reason/status with another pair.
						orchestrationCompleteStatus = result.OrchestrationCompleteStatus;
						orchestrationCompleteReason = result.OrchestrationCompleteReason;
						LogOrchestrationCompleteRequested(resultStepName, orchestrationCompleteReason ?? "No reason provided");

						// Cancel all remaining steps by triggering the linked CTS.
						// Steps already running will observe the cancellation token;
						// steps not yet started will be cancelled when TryLaunchStep checks the token.
						try
						{ orchestrationCompleteCts.Cancel(); }
						catch (ObjectDisposedException) { }

						// Complete all pending step TCSs with Cancelled results
						foreach (var (name, tcs) in completionSources)
						{
							if (!stepResults.ContainsKey(name))
							{
								var cancelledResult = ExecutionResult.Cancelled($"Orchestration completed early: {orchestrationCompleteReason ?? "no reason"}");
								context.AddResult(name, cancelledResult);
								stepResults[name] = cancelledResult;

								var cancelRecord = BuildStepRecord(allSteps[name], cancelledResult, effectiveParams, DateTimeOffset.UtcNow);
								stepRecords[name] = cancelRecord;
								allStepRecords[name] = cancelRecord;
								_reporter.PublishStepRecord(name, cancelRecord);

								_reporter.ReportStepCancelled(name);
								tcs.TrySetResult(cancelledResult);
							}
						}
					}

					completionSources[step.Name].TrySetResult(stepResults[step.Name]);
				}
				catch (OperationCanceledException ex)
				{
					if (CancellationAlreadyRecorded())
					{
						if (ex is StepExecutionCanceledException partial)
						{
							var cancelled = EnrichResultTrace(step, context, partial.PartialResult) with { ErrorMessage = stepResults[step.Name].ErrorMessage };
							context.AddResult(step.Name, cancelled);
							stepResults[step.Name] = cancelled;
							var record = BuildStepRecord(step, cancelled, effectiveParams, stepStartedAt);
							stepRecords[step.Name] = record;
							allStepRecords[step.Name] = record;
							_reporter.PublishStepRecord(step.Name, record);
						}
						completionSources[step.Name].TrySetResult(stepResults[step.Name]);
					}
					else
					{
						var cancelled = ex is StepExecutionCanceledException partial ? EnrichResultTrace(step, context, partial.PartialResult) : ExecutionResult.Cancelled();
						context.AddResult(step.Name, cancelled);
						stepResults[step.Name] = cancelled;
						var record = BuildStepRecord(step, cancelled, effectiveParams, stepStartedAt);
						stepRecords[step.Name] = record;
						allStepRecords[step.Name] = record;
						_reporter.PublishStepRecord(step.Name, record);
						await ExecuteStepHooksAsync(hookRuntime, hooks, orchestration, context, runId, runStartedAt, triggerId, stepRecords, allSteps, record, hookExecutions, finalContent: null, cancellationToken: CancellationToken.None).ConfigureAwait(false);
						_reporter.ReportStepCancelled(step.Name);
						completionSources[step.Name].TrySetResult(cancelled);
					}
				}
				catch (Exception ex)
				{
					var failed = ExecutionResult.Failed(ex.Message);
					context.AddResult(step.Name, failed);
					stepResults[step.Name] = failed;
					var record = BuildStepRecord(step, failed, effectiveParams, stepStartedAt);
					stepRecords[step.Name] = record;
					allStepRecords[step.Name] = record;
					_reporter.PublishStepRecord(step.Name, record);
					await ExecuteStepHooksAsync(hookRuntime, hooks, orchestration, context, runId, runStartedAt, triggerId, stepRecords, allSteps, record, hookExecutions, finalContent: null, cancellationToken: CancellationToken.None).ConfigureAwait(false);
					_reporter.ReportStepError(step.Name, ex.Message);
					completionSources[step.Name].TrySetResult(failed);
				}

				// After this step completes, check all dependents — launch any that are now ready
				// (but only if orchestration hasn't been completed early or cancelled externally)
				if (!orchestrationCompleteCts.IsCancellationRequested)
				{
					foreach (var dependent in dependents[stepName])
					{
						if (Interlocked.Decrement(ref remainingDependencies[dependent].Count) == 0)
						{
							TryLaunchStep(dependent);
						}
					}
				}
				else
				{
					// Cancellation was requested (external cancel or orchestration-complete).
					// Resolve all pending step TCSs so that Task.WhenAll doesn't hang.
					// The orchestra_complete path already resolves TCSs inline (above),
					// but external cancellation does not — handle it here.
					foreach (var (name, tcs) in completionSources)
					{
						if (!stepResults.ContainsKey(name))
						{
							var cancelledResult = ExecutionResult.Cancelled();
							context.AddResult(name, cancelledResult);
							stepResults[name] = cancelledResult;

							var cancelRecord = BuildStepRecord(allSteps[name], cancelledResult, effectiveParams, DateTimeOffset.UtcNow);
							stepRecords[name] = cancelRecord;
							allStepRecords[name] = cancelRecord;
							_reporter.PublishStepRecord(name, cancelRecord);

							_reporter.ReportStepCancelled(name);
							tcs.TrySetResult(cancelledResult);
						}
					}
				}
			}, completionSources[stepName], stepWorkers);
		}

		// Start all steps that have zero dependencies (or whose deps are all already complete from checkpoint)
		foreach (var step in orchestration.Steps)
		{
			if (stepResults.ContainsKey(step.Name))
				continue; // Already restored from checkpoint

			var allDepsComplete = Volatile.Read(ref remainingDependencies[step.Name].Count) == 0;

			if (allDepsComplete)
			{
				LogLaunchingStep(step.Name);
				TryLaunchStep(step.Name);
			}
		}

		// Wait for all steps to complete
		await Task.WhenAll(completionSources.Values.Select(tcs => tcs.Task));
		// A cancellation placeholder is not worker termination. Every step type may still
		// be collecting partial output or stopping a process, regardless of plan capture.
		if (orchestrationCompleteCts.IsCancellationRequested)
		{
			try
			{ await Task.WhenAll(stepWorkers).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
			catch (Exception ex) { LogStepSettlementIncomplete(ex, runId); }
		}
		else
		{
			await Task.WhenAll(stepWorkers).ConfigureAwait(false);
		}
		if (checkpointWriter is not null)
			await checkpointWriter.CloseAsync().ConfigureAwait(false);
		// Early-cancellation placeholders can precede provider teardown. Always preserve the
		// last observed plan in the terminal record as well as the already-durable journal.
		if (orchestrationCompleteCts.IsCancellationRequested)
		{
			foreach (var (name, tracker) in context.PlanTrackers)
			{
				var latest = tracker.Latest;
				if (latest.Count == 0 || !stepRecords.TryGetValue(name, out var record))
					continue;
				if (record.Trace?.Plans.Count == latest.Count && latest.All(p => record.Trace.Plans.Any(saved =>
					p.StepExecutionId == saved.StepExecutionId && p.StreamId == saved.StreamId && p.Revision == saved.Revision)))
					continue;
				// A cancelled loop iteration must not overwrite a previous iteration's record.
				if (record.LoopIteration != tracker.LoopIteration)
				{
					if ((record.LoopIteration ?? 0) > (tracker.LoopIteration ?? 0))
						continue; // A later, skipped iteration must not inherit an earlier session's plan.
					record = BuildStepRecord(allSteps[name], ExecutionResult.Cancelled(), effectiveParams, tracker.StartedAt, tracker.LoopIteration);
				}
				var trace = (record.Trace ?? new StepExecutionTrace()).WithPlans(latest);
				stepRecords[name] = CloneRecordWithError(record, record.ErrorMessage, trace);
				var key = record.LoopIteration is { } iteration ? $"{name}:iteration-{iteration}" : name;
				allStepRecords[key] = stepRecords[name];
				_reporter.PublishStepRecord(name, stepRecords[name]);
				if (key != name)
					_reporter.PublishStepRecord(key, stepRecords[name]);
				_reporter.ReportStepTrace(name, trace);
				if (stepResults.TryGetValue(name, out var result))
				{
					result = result with { Status = record.Status, Content = record.Content, RawContent = record.RawContent, ErrorMessage = record.ErrorMessage, Trace = trace };
					stepResults[name] = result;
					context.AddResult(name, result);
				}
			}
		}

		// Log warnings for any unresolved template expressions
		foreach (var unresolved in context.ResolutionTracker.UnresolvedExpressions)
		{
			LogUnresolvedTemplateExpression(unresolved.StepName, unresolved.Expression);
			_reporter.ReportSessionWarning("unresolved-template",
				$"Step '{unresolved.StepName}' has unresolved template expression: {unresolved.Expression}");
		}

		// Determine the cancellation cause (if any) so it can be persisted on the run
		// record and used to enrich step error messages. Resolution order:
		//   1) The orchestration's own timeoutSeconds fired (we own that CTS).
		//   2) The orchestra_complete tool was invoked by a step.
		//   3) An external token cancelled. Ask the wrapper-supplied probe (e.g. the
		//      sync-invoke timeout owner) before falling back to a generic External cause.
		// If no cancellation occurred (e.g. the run completed normally) cancellationDetails stays null.
		CancellationDetails? cancellationDetails = null;
		var anyStepCancelled = stepResults.Values.Any(r => r.Status == ExecutionStatus.Cancelled);

		if (anyStepCancelled)
		{
			if (orchestrationTimeoutCts is not null
				&& orchestrationTimeoutCts.IsCancellationRequested
				&& !externalCancellationToken.IsCancellationRequested)
			{
				cancellationDetails = CancellationDetails.OrchestrationTimeout(orchestration.TimeoutSeconds!.Value);
			}
			else if (stopTriggeredByStep is not null
				&& !externalCancellationToken.IsCancellationRequested
				&& (orchestrationTimeoutCts is null || !orchestrationTimeoutCts.IsCancellationRequested))
			{
				cancellationDetails = CancellationDetails.StepFailureStop(stopTriggeredByStep);
			}
			else if (orchestrationCompleteStatus is not null
				&& !externalCancellationToken.IsCancellationRequested
				&& (orchestrationTimeoutCts is null || !orchestrationTimeoutCts.IsCancellationRequested))
			{
				cancellationDetails = CancellationDetails.OrchestrationComplete(
					orchestrationCompleteReason,
					orchestrationCompleteStepName);
			}
			else if (cancellationToken.IsCancellationRequested || externalCancellationToken.IsCancellationRequested)
			{
				cancellationDetails = resolveExternalCancellationCause?.Invoke()
					?? CancellationDetails.External();
			}

			// Compute a progress summary at the moment of cancellation so diagnostics show
			// how far along the run got without forcing consumers to scan per-step records.
			if (cancellationDetails is not null)
			{
				cancellationDetails = AttachProgressSummary(cancellationDetails, orchestration, stepResults, stepRecords);
			}
		}

		// Enrich each Cancelled step's ErrorMessage with the determined cause so
		// the on-disk *-result.json files and run.json carry the precise reason.
		// We only rewrite messages that are still the default "Cancelled" so that
		// any step-specific reason already supplied (e.g. by orchestra_complete)
		// is preserved verbatim.
		if (cancellationDetails is not null)
		{
			var enrichedMessage = $"Cancelled: {cancellationDetails.Reason}";

			foreach (var name in stepResults.Keys.ToArray())
			{
				if (stepResults.TryGetValue(name, out var existing)
					&& existing.Status == ExecutionStatus.Cancelled
					&& IsDefaultCancelledMessage(existing.ErrorMessage))
				{
					var replaced = existing with { ErrorMessage = enrichedMessage };
					stepResults[name] = replaced;
					context.AddResult(name, replaced);

					if (stepRecords.TryGetValue(name, out var record))
					{
						var enriched = CloneRecordWithError(record, enrichedMessage);
						stepRecords[name] = enriched;
						// Republish so any in-flight readers see the enriched error message
						// (the prior publish carried the bare "Cancelled" string).
						_reporter.PublishStepRecord(name, enriched);
					}
					if (allStepRecords.TryGetValue(name, out var allRecord))
					{
						var enrichedAll = CloneRecordWithError(allRecord, enrichedMessage);
						allStepRecords[name] = enrichedAll;
						_reporter.PublishStepRecord(name, enrichedAll);
					}
				}
			}
		}

		var orchestrationResult = OrchestrationResult.From(
			orchestration,
			stepResults.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value),
			orchestrationCompleteStatus,
			orchestrationCompleteReason,
			orchestrationCompleteStepName,
			cancellationDetails,
			tempFileStore?.GetAllFiles() ?? []);

		if (orchestrationResult.Status == ExecutionStatus.Succeeded)
		{
			LogOrchestrationSucceeded(orchestration.Name);
		}
		else if (orchestrationResult.Status == ExecutionStatus.Cancelled)
		{
			LogOrchestrationCancelled(orchestration.Name);
		}
		else
		{
			LogOrchestrationFailed(orchestration.Name);
		}

		// Build and persist the run record.
		// Use CancellationToken.None so the save always completes, even when the
		// orchestration was cancelled — the run record must be persisted to history.
		var runCompletedAt = DateTimeOffset.UtcNow;
		var finalContent = BuildFinalContent(orchestrationResult);
		await ExecuteOrchestrationHooksAsync(hookRuntime, hooks, orchestration, context, runId, runStartedAt, runCompletedAt, triggerId, stepRecords, hookExecutions, finalContent, orchestrationResult.Status, CancellationToken.None).ConfigureAwait(false);

		var runRecord = new OrchestrationRunRecord
		{
			RunId = runId,
			OrchestrationName = orchestration.Name,
			OrchestrationVersion = orchestration.Version,
			StartedAt = runStartedAt,
			CompletedAt = runCompletedAt,
			Status = orchestrationResult.Status,
			Parameters = effectiveParams,
			TriggerId = triggerId,
			TriggeredBy = resolvedTriggeredBy,
			RetriedFromRunId = retryMetadata?.RetriedFromRunId,
			RetryMode = retryMetadata?.RetryMode,
			StepRecords = stepRecords.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value),
			AllStepRecords = allStepRecords.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value),
			FinalContent = finalContent,
			SavedFiles = orchestrationResult.SavedFiles,
			CompletionReason = orchestrationResult.CompletionReason,
			CompletedByStep = orchestrationResult.CompletedByStep,
			IsIncomplete = orchestrationResult.IsIncomplete,
			Cancellation = orchestrationResult.Cancellation,
			TotalUsage = AggregateTokenUsage(allStepRecords.Values),
			HookExecutions = hookExecutions.OrderBy(h => h.StartedAt).ToArray(),
			ParentExecutionId = parentContext?.ParentExecutionId,
			ParentStepName = parentContext?.ParentStepName,
			RootExecutionId = parentContext is null
				? runId
				: (parentContext.RootExecutionId ?? parentContext.ParentExecutionId),
			NestingDepth = parentContext is null ? 0 : parentContext.Depth + 1,
			Context = new RunContext
			{
				RunId = runId,
				OrchestrationName = orchestration.Name,
				OrchestrationVersion = orchestration.Version,
				StartedAt = runStartedAt,
				TriggeredBy = resolvedTriggeredBy,
				TriggerId = triggerId,
				Parameters = effectiveParams,
				Variables = orchestration.Variables,
				ResolvedVariables = new Dictionary<string, string>(context.ResolutionTracker.ResolvedVariables),
				AccessedEnvironmentVariables = new Dictionary<string, string?>(context.ResolutionTracker.AccessedEnvironmentVariables),
				DataDirectory = runDirectory,
			},
		};

		// Report context for live viewers (SSE) before persisting
		if (runRecord.Context is not null)
		{
			_reporter.ReportRunContext(runRecord.Context);
		}

		if (orchestrationResult.Cancellation?.Kind != CancellationCauseKind.HostShutdown)
		{
			try
			{
				await _runStore.SaveRunAsync(runRecord, CancellationToken.None);
			}
			catch (Exception ex)
			{
				LogRunStoreSaveFailed(ex, orchestration.Name, runId);
			}
		}
		else
		{
			LogRunStoreSkippedForHostShutdown(orchestration.Name, runId);
		}

		// Clean up checkpoint now that execution is complete. Host-shutdown cancellation is
		// process-wide interruption, so keep the last durable checkpoint for startup recovery.
		if (orchestrationResult.Cancellation?.Kind != CancellationCauseKind.HostShutdown)
		{
			try
			{
				await _checkpointStore.DeleteCheckpointAsync(orchestration.Name, runId, CancellationToken.None);
			}
			catch (Exception ex)
			{
				LogCheckpointDeleteFailed(ex, orchestration.Name, runId);
			}
		}
		else
		{
			LogCheckpointPreservedForResume(orchestration.Name, runId);
		}

		return orchestrationResult;
	}

	/// <summary>
	/// Resumes a previously interrupted orchestration execution from a checkpoint.
	/// Steps that completed before the interruption are restored from the checkpoint
	/// and not re-executed. Remaining steps execute normally.
	/// </summary>
	public async Task<OrchestrationResult> ResumeAsync(
		Orchestration orchestration,
		CheckpointData checkpoint,
		RetryMetadata? retryMetadata = null,
		ResolveCancellationCauseDelegate? resolveExternalCancellationCause = null,
		CancellationToken cancellationToken = default)
	{
		LogResumingOrchestration(orchestration.Name, checkpoint.RunId);

		var parameters = ValidateAndApplyDefaults(orchestration, checkpoint.Parameters.Count > 0 ? checkpoint.Parameters : null);

		// Scheduler validates the DAG (detects cycles, missing deps)
		_ = _scheduler.Schedule(orchestration);

		// Validate all template expressions before execution. The runtime template-expression
		// validation against parameters now runs inside ExecuteCoreAsync (post-transform), so
		// only the static parse-time validation happens here.
		var parseValidation = TemplateExpressionValidator.ValidateOrchestration(orchestration);
		if (!parseValidation.IsValid)
			throw new InvalidOperationException(parseValidation.FormatErrors());

		// Apply orchestration-level timeout if configured
		CancellationTokenSource? orchestrationTimeoutCts = null;
		var effectiveCancellationToken = cancellationToken;

		if (orchestration.TimeoutSeconds is > 0)
		{
			orchestrationTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			orchestrationTimeoutCts.CancelAfter(TimeSpan.FromSeconds(orchestration.TimeoutSeconds.Value));
			effectiveCancellationToken = orchestrationTimeoutCts.Token;
			LogOrchestrationTimeout(orchestration.Name, orchestration.TimeoutSeconds.Value);
		}

		using var runScope = OrchestraDiagnostics.BeginRun(orchestration.Name, checkpoint.TriggerId, isResume: true);
		try
		{
			var result = await ExecuteCoreAsync(
				orchestration,
				parameters,
				checkpoint.TriggerId,
				effectiveCancellationToken,
				cancellationToken,
				checkpoint,
				retryMetadata: retryMetadata,
				orchestrationTimeoutCts: orchestrationTimeoutCts,
				resolveExternalCancellationCause: resolveExternalCancellationCause,
				triggeredBy: retryMetadata?.TriggeredBy ?? "resume");
			runScope.Complete(result);
			return result;
		}
		catch (OperationCanceledException) when (orchestrationTimeoutCts is not null && orchestrationTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			LogOrchestrationTimedOut(orchestration.Name, orchestration.TimeoutSeconds!.Value);
			var timeout = new TimeoutException($"Orchestration '{orchestration.Name}' timed out after {orchestration.TimeoutSeconds} seconds.");
			runScope.Fault(timeout);
			throw timeout;
		}
		catch (Exception ex)
		{
			runScope.Fault(ex);
			throw;
		}
		finally
		{
			orchestrationTimeoutCts?.Dispose();
		}
	}

	/// <summary>
	/// Saves an initial checkpoint before any step starts so a process failure during
	/// the first running step can restart the run from the beginning.
	/// </summary>
	private async Task SaveInitialCheckpointAsync(
		string runId,
		Orchestration orchestration,
		DateTimeOffset runStartedAt,
		Dictionary<string, string> parameters,
		string? triggerId,
		CancellationToken cancellationToken)
	{
		if (_checkpointStore is NullCheckpointStore)
			return;

		try
		{
			var checkpointData = new CheckpointData
			{
				RunId = runId,
				OrchestrationName = orchestration.Name,
				StartedAt = runStartedAt,
				CheckpointedAt = DateTimeOffset.UtcNow,
				Parameters = parameters,
				TriggerId = triggerId,
				CompletedSteps = [],
			};

			await _checkpointStore.SaveCheckpointAsync(checkpointData, cancellationToken);
			LogInitialCheckpointSaved(orchestration.Name, runId);
		}
		catch (Exception ex)
		{
			LogCheckpointSaveFailed(ex, orchestration.Name, runId, "<initial>");
		}
	}

	/// <summary>
	/// Saves a checkpoint after a step completes successfully.
	/// </summary>
	private async Task SaveCheckpointAfterStepAsync(
		RunCheckpointWriter writer,
		string runId,
		string orchestrationName,
		string completedStepName,
		ExecutionResult result,
		KeyValuePair<string, ExecutionResult>? revisedTarget,
		int totalSteps,
		CancellationToken cancellationToken)
	{
		try
		{
			var count = await writer.SaveAsync(completedStepName, result, revisedTarget, cancellationToken).ConfigureAwait(false);
			if (count is { } completedCount)
			{
				LogCheckpointSaved(orchestrationName, runId, completedStepName, completedCount, totalSteps);
				_reporter.ReportCheckpointSaved(runId, completedStepName, completedCount, totalSteps);
			}
		}
		catch (Exception ex)
		{
			LogCheckpointSaveFailed(ex, orchestrationName, runId, completedStepName);
		}
	}

	/// <summary>
	/// Validates orchestration parameters and applies defaults from the input schema.
	/// When <see cref="Orchestration.Inputs"/> is defined, validates types, enum constraints,
	/// and applies defaults for optional inputs. When not defined, falls back to legacy
	/// behavior of collecting required parameter names from step-level <c>Parameters</c> arrays.
	/// </summary>
	/// <returns>The effective parameters dictionary with defaults applied.</returns>
	internal static Dictionary<string, string>? ValidateAndApplyDefaults(Orchestration orchestration, Dictionary<string, string>? parameters)
	{
		if (orchestration.Inputs is not null)
			return ValidateWithInputSchema(orchestration, parameters);

		return ValidateLegacyParameters(orchestration, parameters);
	}

	/// <summary>
	/// Legacy parameter validation: collects required parameter names from step-level
	/// <c>Parameters</c> arrays and ensures all are provided. No type checking or defaults.
	/// </summary>
	private static Dictionary<string, string>? ValidateLegacyParameters(Orchestration orchestration, Dictionary<string, string>? parameters)
	{
		var requiredByStep = orchestration.Steps
			.SelectMany(step => step.Parameters.Select(param => (param, step.Name)))
			.GroupBy(x => x.param)
			.ToDictionary(g => g.Key, g => g.Select(x => x.Name).ToArray());

		if (requiredByStep.Count == 0)
			return parameters;

		var missing = parameters is null
			? requiredByStep.Keys.ToArray()
			: requiredByStep.Keys.Except(parameters.Keys).ToArray();

		if (missing.Length > 0)
		{
			var details = string.Join("; ", missing.Select(p =>
				$"'{p}' (required by: {string.Join(", ", requiredByStep[p])})"));

			throw new InvalidOperationException(
				$"Missing required parameters: {details}. " +
				$"Provide them via -param key=value.");
		}

		return parameters;
	}

	/// <summary>
	/// Validates parameters against the orchestration's typed input schema.
	/// Checks required inputs, applies defaults, validates types, and enforces enum constraints.
	/// </summary>
	private static Dictionary<string, string>? ValidateWithInputSchema(Orchestration orchestration, Dictionary<string, string>? parameters)
	{
		var inputs = orchestration.Inputs!;

		if (inputs.Count == 0)
			return parameters;

		var effective = parameters is not null
			? new Dictionary<string, string>(parameters)
			: new Dictionary<string, string>();

		var errors = new List<string>();

		foreach (var (name, definition) in inputs)
		{
			if (effective.TryGetValue(name, out var value) && value.Length > 0)
			{
				// Validate type
				var typeError = ValidateInputType(name, value, definition.Type);
				if (typeError is not null)
					errors.Add(typeError);

				// Validate enum constraint
				if (definition.Enum.Length > 0 &&
					!definition.Enum.Contains(value, StringComparer.OrdinalIgnoreCase))
				{
					errors.Add($"Input '{name}' value '{value}' is not one of the allowed values: {string.Join(", ", definition.Enum)}.");
				}
			}
			else if (definition.Required)
			{
				var desc = definition.Description is not null ? $" ({definition.Description})" : "";
				errors.Add($"Missing required input '{name}'{desc}.");
			}
			else if (definition.Default is not null)
			{
				// Apply default value for optional inputs
				effective[name] = definition.Default;
			}
		}

		if (errors.Count > 0)
		{
			throw new InvalidOperationException(
				$"Input validation failed: {string.Join(" ", errors)} " +
				$"Provide them via -param key=value.");
		}

		return effective.Count > 0 ? effective : null;
	}

	/// <summary>
	/// Validates that a parameter value matches the expected <see cref="InputType"/>.
	/// </summary>
	private static string? ValidateInputType(string name, string value, InputType type)
	{
		return type switch
		{
			InputType.Boolean when !bool.TryParse(value, out _) =>
				$"Input '{name}' expects a boolean value ('true' or 'false'), got '{value}'.",
			InputType.Number when !double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out _) =>
				$"Input '{name}' expects a numeric value, got '{value}'.",
			_ => null,
		};
	}

	/// <summary>
	/// Wraps <see cref="ExecuteOrSkipStepAsync"/> with retry logic.
	/// Uses the step's own <see cref="OrchestrationStep.Retry"/> policy if defined,
	/// otherwise falls back to the context's <see cref="OrchestrationExecutionContext.DefaultRetryPolicy"/>.
	/// </summary>
	private async Task<ExecutionResult> ExecuteWithRetryAsync(
		OrchestrationStep step,
		IStepExecutor? executor,
		OrchestrationExecutionContext context,
		ConcurrentDictionary<string, ExecutionResult> stepResults,
		CancellationToken cancellationToken,
		string? loopFeedback = null)
	{
		var retryPolicy = step.Retry ?? context.DefaultRetryPolicy;
		if (loopFeedback is not null)
			context.SetLoopFeedback(step.Name, loopFeedback);

		// No retry policy — execute once
		if (retryPolicy is null || retryPolicy.MaxRetries <= 0)
		{
			return await ExecuteOrSkipStepAsync(step, executor, context, stepResults, cancellationToken);
		}

		// First attempt
		var result = await ExecuteOrSkipStepAsync(step, executor, context, stepResults, cancellationToken);

		// Only retry on failures (not skips or successes)
		if (result.Status != ExecutionStatus.Failed || result.ErrorCategory == StepErrorCategory.McpAdmission)
			return result;

		// Skip retries when the underlying agent client is unhealthy — retrying on a
		// dead client is guaranteed to fail and just wastes the configured retry budget.
		if (result.ErrorCategory == StepErrorCategory.ClientUnhealthy)
		{
			LogStepRetrySkippedClientUnhealthy(step.Name, result.ErrorMessage ?? "(no message)");
			return result;
		}

		// Check if the failure was a timeout and retryOnTimeout is disabled
		if (IsTimeoutFailure(result) && !retryPolicy.RetryOnTimeout)
			return result;

		// Collect retry history
		var retryHistory = new List<RetryAttemptRecord>();

		// Retry loop
		for (var attempt = 1; attempt <= retryPolicy.MaxRetries; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var delay = retryPolicy.GetDelay(attempt);
			LogStepRetry(step.Name, attempt, retryPolicy.MaxRetries, result.ErrorMessage ?? "Unknown error", delay.TotalSeconds);
			_reporter.ReportStepRetry(step.Name, attempt, retryPolicy.MaxRetries, result.ErrorMessage ?? "Unknown error", delay);

			// Record this retry attempt
			retryHistory.Add(new RetryAttemptRecord
			{
				Attempt = attempt,
				Error = result.ErrorMessage ?? "Unknown error",
				AttemptedAt = DateTimeOffset.UtcNow,
				DelaySeconds = delay.TotalSeconds,
				ErrorCategory = result.ErrorCategory,
			});
			OrchestraDiagnostics.RecordRetry(context.OrchestrationInfo.Name, step, result.ErrorCategory);

			await Task.Delay(delay, cancellationToken);

			if (loopFeedback is not null)
				context.SetLoopFeedback(step.Name, loopFeedback);
			result = await ExecuteOrSkipStepAsync(step, executor, context, stepResults, cancellationToken);

			if (result.Status != ExecutionStatus.Failed || result.ErrorCategory == StepErrorCategory.McpAdmission)
			{
				// Succeeded after retries — attach retry history to the result
				return result with { RetryHistory = retryHistory };
			}

			// Check timeout condition for subsequent retries
			if (IsTimeoutFailure(result) && !retryPolicy.RetryOnTimeout)
			{
				LogStepRetryAbortedTimeout(step.Name, attempt);
				break;
			}

			// Stop retrying if the agent client became unhealthy mid-loop.
			if (result.ErrorCategory == StepErrorCategory.ClientUnhealthy)
			{
				LogStepRetrySkippedClientUnhealthy(step.Name, result.ErrorMessage ?? "(no message)");
				break;
			}
		}

		LogStepRetryExhausted(step.Name, retryPolicy.MaxRetries);

		// Attach retry history to the final failed result
		return result with { RetryHistory = retryHistory };
	}

	/// <summary>
	/// Whether a failed result represents a timeout for the purposes of
	/// <see cref="RetryPolicy.RetryOnTimeout"/>. A specific <see cref="StepErrorCategory"/> is
	/// authoritative — e.g. an <see cref="StepErrorCategory.HttpError"/> whose body happens to
	/// say "gateway timed out" is not a step timeout. The message sniff only applies to
	/// uncategorised results (null or <see cref="StepErrorCategory.Unknown"/>), as a fallback
	/// for third-party <see cref="IStepExecutor"/> plugins that report a timeout without
	/// categorising it.
	/// </summary>
	internal static bool IsTimeoutFailure(ExecutionResult result)
	{
		if (result.ErrorCategory is { } category && category != StepErrorCategory.Unknown)
			return category == StepErrorCategory.Timeout;

		return result.ErrorMessage?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true;
	}

	private async Task<ExecutionResult> ExecuteOrSkipStepAsync(
		OrchestrationStep step,
		IStepExecutor? executor,
		OrchestrationExecutionContext context,
		ConcurrentDictionary<string, ExecutionResult> stepResults,
		CancellationToken cancellationToken)
	{
		// Check for cancellation before starting
		if (cancellationToken.IsCancellationRequested)
		{
			LogStepCancelledBeforeStart(step.Name);
			_reporter.ReportStepCancelled(step.Name);
			return ExecutionResult.Cancelled();
		}

		// Check if this step is disabled
		if (!step.Enabled)
		{
			LogStepDisabled(step.Name);
			_reporter.ReportStepSkipped(step.Name, "Step is disabled (enabled: false)");
			return ExecutionResult.Succeeded(string.Empty);
		}

		// Check if any dependency failed or was skipped. A `when:` condition that reasons about
		// outcomes (failure()/success()/always(), or a {{step.status}} reference) suspends this
		// cascade for its step — otherwise an on-failure handler could never run.
		var anyDependencyFailed = context.HasAnyDependencyFailed(step.DependsOn);
		var outcomeAwareCondition = !string.IsNullOrWhiteSpace(step.When)
			&& ConditionEvaluator.ReferencesDependencyOutcome(step.When);
		var shouldSkip = anyDependencyFailed && !outcomeAwareCondition;
		var failedDeps = shouldSkip
			? step.DependsOn
				.Where(dep => stepResults.TryGetValue(dep, out var r) && r.BlocksDependents)
				.ToArray()
			: [];

		if (anyDependencyFailed && outcomeAwareCondition)
			LogStepCascadeSuspendedByCondition(step.Name, step.When!);

		if (shouldSkip)
		{
			// Distinguish between NoAction-based skips and failure-based skips.
			//
			// A dependency contributes a "no-action" cause when either:
			//   (a) its own status is NoAction (the direct case), or
			//   (b) its status is Skipped AND its skip reason was itself driven entirely
			//       by NoAction roots (the transitive case, e.g. a gate set no_action and
			//       multiple layers of dependents got skipped because of it).
			//
			// We treat the entire run as a "nothing to do" skip only when ALL failed deps
			// trace back to NoAction roots — otherwise the skip is rooted in a real
			// failure/cancellation and we preserve the generic message.
			var noActionRoots = new HashSet<string>(StringComparer.Ordinal);
			var allDepsAreNoActionRooted = failedDeps.Length > 0;
			foreach (var dep in failedDeps)
			{
				if (!TryCollectNoActionRoots(dep, stepResults, noActionRoots, visited: []))
				{
					allDepsAreNoActionRooted = false;
				}
			}

			string reason;
			if (allDepsAreNoActionRooted && noActionRoots.Count > 0)
			{
				// Stable, deterministic ordering for diagnostics and tests.
				var orderedRoots = noActionRoots.OrderBy(n => n, StringComparer.Ordinal).ToArray();
				reason = $"{NoActionSkipReasonPrefix} [{string.Join(", ", orderedRoots)}]";
				// Benign cascade: a gate upstream called set_status no_action and the
				// engine is propagating "nothing to do" through the DAG. Log at
				// Information so operators are not paged for the expected case; the
				// dedicated LogStepSkippedDueToNoActionRoots emitter (also Information)
				// already carries the structured root list for filtering.
				LogStepSkippedDueToNoActionRoots(step.Name, string.Join(", ", orderedRoots));
				LogSkippingStepBenign(step.Name, reason);
			}
			else
			{
				reason = $"Skipped because dependencies failed, were cancelled, or were skipped: [{string.Join(", ", failedDeps)}]";
				// Non-benign cascade: an upstream step failed, was cancelled, or was
				// itself skipped for a non-NoAction reason. Keep at Warning so this
				// surfaces in normal log filters.
				LogSkippingStep(step.Name, reason);
			}

			_reporter.ReportStepSkipped(step.Name, reason);
			return ExecutionResult.Skipped(reason);
		}

		// Evaluate the step's own `when:` condition now that every dependency has settled.
		// A false condition is a non-cascading skip (dependents still run and see ""); an
		// evaluation error is a real failure so a typo never silently disables a step.
		if (!string.IsNullOrWhiteSpace(step.When))
		{
			bool conditionResult;
			try
			{
				conditionResult = ConditionEvaluator.Evaluate(step.When, token =>
				{
					var resolved = TemplateResolver.Resolve(token, context.Parameters, context, step.DependsOn, step);
					// TemplateResolver leaves unresolvable references as the literal token.
					return string.Equals(resolved, token, StringComparison.Ordinal) ? null : resolved;
				}, new ConditionContext(AnyDependencyFailed: anyDependencyFailed));
			}
			catch (Exception ex) when (ex is ConditionSyntaxException or InvalidOperationException or RegexMatchTimeoutException)
			{
				var message = $"Failed to evaluate condition '{step.When}': {ex.Message}";
				LogStepConditionError(step.Name, step.When, ex.Message);
				_reporter.ReportStepError(step.Name, message);
				return ExecutionResult.Failed(message, errorCategory: StepErrorCategory.ConditionError);
			}

			if (!conditionResult)
			{
				LogStepConditionFalse(step.Name, step.When);
				var result = ExecutionResult.SkippedByCondition(step.When);
				_reporter.ReportStepSkipped(step.Name, result.ErrorMessage!);
				return result;
			}

			LogStepConditionTrue(step.Name, step.When);
		}

		// Concurrency cap: wait for a slot BEFORE the step is reported as started and before its
		// timeout is armed, so queueing time is neither shown as running nor charged against the
		// step's budget. Waits (Approval, async child dispatch) bypass the limiter.
		var limiter = OccupiesConcurrencySlot(step) ? context.StepConcurrencyLimiter : null;
		if (limiter is not null)
		{
			if (!limiter.Wait(0))
			{
				LogStepWaitingForSlot(step.Name);
				var waitStarted = DateTimeOffset.UtcNow;
				try
				{
					await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					LogStepCancelledBeforeStart(step.Name);
					_reporter.ReportStepCancelled(step.Name);
					return ExecutionResult.Cancelled();
				}
				LogStepAcquiredSlot(step.Name, (DateTimeOffset.UtcNow - waitStarted).TotalSeconds);
			}
		}

		try
		{
			return await ExecuteStepWithTimeoutAsync(step, executor, context, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			try
			{ limiter?.Release(); }
			catch (ObjectDisposedException) { /* run already torn down */ }
		}
	}

	/// <summary>
	/// Whether a step counts against <see cref="Orchestration.MaxConcurrency"/>. Steps that only
	/// wait — an Approval gate, or an Orchestration step that dispatches a child asynchronously
	/// and returns — do not, so a small cap cannot be exhausted by parked gates.
	/// </summary>
	internal static bool OccupiesConcurrencySlot(OrchestrationStep step)
	{
		return step switch
		{
			ApprovalOrchestrationStep => false,
			OrchestrationInvocationStep { Mode: OrchestrationInvocationMode.Async } => false,
			_ => true,
		};
	}

	private async Task<ExecutionResult> ExecuteStepWithTimeoutAsync(
		OrchestrationStep step,
		IStepExecutor? executor,
		OrchestrationExecutionContext context,
		CancellationToken cancellationToken)
	{
		LogRunningStep(step.Name);
		_reporter.ReportStepStarted(step.Name);

		// Apply per-step timeout if configured (step-level overrides orchestration default).
		// Single-child sync Orchestration steps are the exception: the child launcher enforces
		// the same effective timeout through its sync-invoke CTS so the child records a precise
		// SyncInvokeTimeout cause. Arming a second CTS here would start earlier, always win the
		// race, and cancel the child through the caller token with an inaccurate cause.
		CancellationTokenSource? timeoutCts = null;
		var effectiveToken = cancellationToken;
		var effectiveStepTimeout = step.TimeoutSeconds ?? context.DefaultStepTimeoutSeconds;

		if (effectiveStepTimeout is > 0 && OrchestrationStepExecutor.DelegatesStepTimeoutToLauncher(step))
		{
			LogStepTimeoutDelegatedToLauncher(step.Name, effectiveStepTimeout.Value);
		}
		else if (effectiveStepTimeout is > 0)
		{
			timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveStepTimeout.Value));
			effectiveToken = timeoutCts.Token;
			LogStepTimeout(step.Name, effectiveStepTimeout.Value);
		}

		try
		{
			// Resolve after cancellation/skip checks, inside the normal error boundary. A
			// missing plugin used to fault an unobserved worker and leave its DAG TCS open.
			executor ??= _stepExecutorRegistry.Resolve(step.Type);
			var result = await executor.ExecuteAsync(step, context, effectiveToken);
			result = EnrichResultTrace(step, context, result);

			if (result.Status == ExecutionStatus.Succeeded)
			{
				LogStepSucceeded(step.Name);
			}
			else if (result.Status == ExecutionStatus.NoAction)
			{
				LogStepNoAction(step.Name, result.Content);
			}
			else
			{
				LogStepFailed(step.Name, result.ErrorMessage);
			}

			return result;
		}
		catch (StepExecutionCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			var message = $"Step timed out after {effectiveStepTimeout} seconds.";
			LogStepTimedOut(step.Name, effectiveStepTimeout!.Value);
			_reporter.ReportStepError(step.Name, message);
			return EnrichResultTrace(step, context, BuildTimeoutResult(message, ex.PartialResult));
		}
		catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			var message = $"Step timed out after {effectiveStepTimeout} seconds.";
			LogStepTimedOut(step.Name, effectiveStepTimeout!.Value);
			_reporter.ReportStepError(step.Name, message);
			return EnrichResultTrace(step, context, BuildTimeoutResult(message, partialResult: null));
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Plugin exceptions have the same retry and fail-fast semantics as a returned
			// Failed result. Keep orchestration cancellation on its separate unwind path.
			LogStepFailed(step.Name, ex.Message);
			_reporter.ReportStepError(step.Name, ex.Message);
			return ExecutionResult.Failed(ex.Message);
		}
		finally
		{
			timeoutCts?.Dispose();
		}
	}

	private async Task<(string StepName, ExecutionResult Result)> HandleLoopAsync(
		PromptOrchestrationStep checkerStep,
		Dictionary<string, OrchestrationStep> allStepsByName,
		OrchestrationExecutionContext context,
		ConcurrentDictionary<string, ExecutionResult> stepResults,
		Func<OrchestrationStep, ExecutionResult, DateTimeOffset, int?, Task> recordIteration,
		CancellationToken cancellationToken)
	{
		var loop = checkerStep.Loop!;

		if (!allStepsByName.TryGetValue(loop.Target, out var targetStepBase))
		{
			LogLoopTargetNotFound(loop.Target, checkerStep.Name);
			return (checkerStep.Name, context.GetResult(checkerStep.Name));
		}

		if (targetStepBase is not PromptOrchestrationStep targetStep)
		{
			LogLoopTargetNotFound(loop.Target, checkerStep.Name);
			return (checkerStep.Name, context.GetResult(checkerStep.Name));
		}

		var targetExecutor = _stepExecutorRegistry.Resolve(targetStep.Type);
		var checkerExecutor = _stepExecutorRegistry.Resolve(checkerStep.Type);

		async Task PreserveCancelledIterationAsync(PromptOrchestrationStep step, OperationCanceledException error, DateTimeOffset startedAt, int iteration)
		{
			var cancelled = error is StepExecutionCanceledException partial ? partial.PartialResult : ExecutionResult.Cancelled();
			cancelled = EnrichResultTrace(step, context, cancelled);
			await recordIteration(step, cancelled, startedAt, iteration);
			_reporter.ReportStepCancelled(step.Name);
		}

		for (var iteration = 1; iteration <= loop.MaxIterations; iteration++)
		{
			// Check exit condition on the checker's current result
			var checkerResult = context.GetResult(checkerStep.Name);

			if (checkerResult.Content.Contains(loop.ExitPattern, StringComparison.OrdinalIgnoreCase))
			{
				LogLoopExitConditionMet(checkerStep.Name, iteration - 1);
				return (checkerStep.Name, checkerResult);
			}

			LogLoopIteration(checkerStep.Name, iteration, loop.MaxIterations, loop.Target);
			_reporter.ReportLoopIteration(checkerStep.Name, loop.Target, iteration, loop.MaxIterations);

			// Inject checker's feedback into the target step's context
			context.ClearResult(loop.Target);

			// Re-execute the target step
			context.PlanLoopIterations[loop.Target] = iteration;
			var targetStartedAt = DateTimeOffset.UtcNow;
			ExecutionResult targetResult;
			try
			{ targetResult = await ExecuteWithRetryAsync(targetStep, targetExecutor, context, stepResults, cancellationToken, checkerResult.Content); }
			catch (OperationCanceledException ex)
			{
				await PreserveCancelledIterationAsync(targetStep, ex, targetStartedAt, iteration);
				// The loop runs on the checker's worker. Do not attribute the target's partial
				// response and plan to that checker when unwinding the worker's cancellation.
				throw new OperationCanceledException(ex.Message, ex, cancellationToken);
			}
			await recordIteration(targetStep, targetResult, targetStartedAt, iteration);
			if (targetResult.OrchestrationCompleteRequested)
				return (targetStep.Name, targetResult);

			if (targetResult.Status != ExecutionStatus.Succeeded)
			{
				LogLoopTargetFailed(loop.Target, iteration);
				// The initial checker result is no longer valid once its revised input fails.
				// Block its dependents, retaining the original successful checker in history.
				var blocked = targetResult.Status == ExecutionStatus.Cancelled
					? ExecutionResult.Cancelled($"Loop target '{loop.Target}' was cancelled.")
					: ExecutionResult.Skipped(targetResult.Status == ExecutionStatus.NoAction
						? $"{NoActionSkipReasonPrefix} [{loop.Target}]"
						: $"Skipped because loop target '{loop.Target}' ended with status {targetResult.Status}.");
				await recordIteration(checkerStep, blocked, DateTimeOffset.UtcNow, iteration);
				if (blocked.Status == ExecutionStatus.Cancelled)
					_reporter.ReportStepCancelled(checkerStep.Name);
				else
					_reporter.ReportStepSkipped(checkerStep.Name, blocked.ErrorMessage!);
				return (targetStep.Name, targetResult);
			}

			// Re-execute the checker step
			context.PlanLoopIterations[checkerStep.Name] = iteration;
			context.ClearResult(checkerStep.Name);

			var checkerStartedAt = DateTimeOffset.UtcNow;
			ExecutionResult newCheckerResult;
			try
			{ newCheckerResult = await ExecuteWithRetryAsync(checkerStep, checkerExecutor, context, stepResults, cancellationToken); }
			catch (OperationCanceledException ex)
			{
				await PreserveCancelledIterationAsync(checkerStep, ex, checkerStartedAt, iteration);
				throw new OperationCanceledException(ex.Message, ex, cancellationToken);
			}
			await recordIteration(checkerStep, newCheckerResult, checkerStartedAt, iteration);
			if (newCheckerResult.OrchestrationCompleteRequested)
				return (checkerStep.Name, newCheckerResult);

			if (newCheckerResult.Status != ExecutionStatus.Succeeded)
			{
				LogLoopCheckerFailed(checkerStep.Name, iteration);
				return (checkerStep.Name, newCheckerResult);
			}
		}

		// Check exit condition one final time after exhausting all iterations
		var finalResult = context.GetResult(checkerStep.Name);

		if (finalResult.Content.Contains(loop.ExitPattern, StringComparison.OrdinalIgnoreCase))
		{
			LogLoopExitConditionMet(checkerStep.Name, loop.MaxIterations);
		}
		else
		{
			LogLoopExhausted(checkerStep.Name, loop.MaxIterations);
		}
		return (checkerStep.Name, finalResult);
	}

	private void ReportStepCompletion(OrchestrationStep step, ExecutionResult result)
	{
		if (result.Status == ExecutionStatus.Succeeded)
			_reporter.ReportStepOutput(step.Name, result.Content);
		if (result.Status is ExecutionStatus.Succeeded or ExecutionStatus.NoAction)
		{
			_reporter.ReportStepCompleted(step.Name, new AgentResult
			{
				Content = result.Content,
				ActualModel = result.ActualModel,
				SelectedModel = result.SelectedModel,
				RequestedModelInfo = result.RequestedModelInfo,
				SelectedModelInfo = result.SelectedModelInfo,
				ActualModelInfo = result.ActualModelInfo,
			}, step.Type);
		}
	}

	/// <summary>
	/// Converts the partial result of a step that hit its <c>timeoutSeconds</c> into a Failed /
	/// <see cref="StepErrorCategory.Timeout"/> result, keeping whatever the step produced before
	/// the deadline (prompt, model, usage, trace, saved files) for diagnostics.
	/// </summary>
	private static ExecutionResult BuildTimeoutResult(string message, ExecutionResult? partialResult)
	{
		if (partialResult is null)
			return ExecutionResult.Failed(message, errorCategory: StepErrorCategory.Timeout);

		return partialResult with
		{
			Content = string.Empty,
			Status = ExecutionStatus.Failed,
			ErrorMessage = message,
			ErrorCategory = StepErrorCategory.Timeout,
			// The partial result was a cancellation, never a skip or an SDK failure.
			SkipKind = null,
			ErrorDetails = null,
		};
	}

	private ExecutionResult EnrichResultTrace(OrchestrationStep step, OrchestrationExecutionContext context, ExecutionResult result)
	{
		var savedFiles = context.TempFileStore?.GetFilesForStep(step.Name) ?? result.SavedFiles;
		var trace = result.Trace?.WithContext(context, step, savedFiles);
		if (trace is not null)
		{
			_reporter.ReportStepTrace(step.Name, trace);
		}

		return result with { Trace = trace, SavedFiles = savedFiles };
	}

	private static StepRunRecord BuildStepRecord(
		OrchestrationStep step,
		ExecutionResult result,
		Dictionary<string, string> allParams,
		DateTimeOffset startedAt,
		int? loopIteration = null,
		DateTimeOffset? completedAt = null,
		CheckpointStepResult? restored = null)
	{
		// Extract only the parameters relevant to this step
		var stepParams = new Dictionary<string, string>();
		foreach (var paramName in step.Parameters)
		{
			if (allParams.TryGetValue(paramName, out var value))
			{
				stepParams[paramName] = value;
			}
		}

		return new StepRunRecord
		{
			StepName = step.Name,
			Status = result.Status,
			RestoredFromRunId = result.RestoredFromRunId,
			StartedAt = startedAt,
			CompletedAt = completedAt ?? DateTimeOffset.UtcNow,
			Content = result.Content,
			RawContent = result.RawContent,
			ErrorMessage = result.ErrorMessage,
			Parameters = stepParams,
			LoopIteration = loopIteration,
			RawDependencyOutputs = result.RawDependencyOutputs,
			PromptSent = result.PromptSent,
			ActualModel = result.ActualModel,
			SelectedModel = result.SelectedModel,
			RequestedModelInfo = result.RequestedModelInfo,
			SelectedModelInfo = result.SelectedModelInfo,
			ActualModelInfo = result.ActualModelInfo,
			// Provider labels come from the trace (only Prompt steps set them); a
			// configured≠actual pair signals a silent substitution the engine rejected.
			ConfiguredProvider = result.Trace?.ConfiguredProvider,
			ActualProvider = result.Trace?.ActualProvider,
			Usage = result.Usage,
			Trace = result.Trace,
			SavedFiles = result.SavedFiles,
			RetryHistory = result.RetryHistory,
			ErrorCategory = result.ErrorCategory,
			ErrorDetails = result.ErrorDetails,
			SkipKind = result.SkipKind,
			Condition = step.When,
			// Persist only the minimal child reference; the child's full per-step content
			// lives on its own run.json (avoid bloating the parent's record).
			ChildExecutionId = result.ChildOrchestrationInfo?.ExecutionId ?? restored?.ChildExecutionId,
			ChildOrchestrationName = result.ChildOrchestrationInfo?.OrchestrationName ?? restored?.ChildOrchestrationName,
			ChildStatus = result.ChildOrchestrationInfo?.Status ?? restored?.ChildStatus,
		};
	}

	/// <summary>
	/// Projects a child run's persisted <see cref="OrchestrationRunRecord"/> into the
	/// <see cref="ChildOrchestrationInfo"/> shape consumed by parent-step template bindings.
	/// Mirrors the projection in <c>OrchestrationStepExecutor.BuildChildOrchestrationInfo</c>
	/// but reads from <see cref="StepRunRecord"/> entries (persisted shape) rather than
	/// <c>ChildOrchestrationResult</c> (in-process shape).
	/// </summary>
	/// <param name="checkpoint">The parent step's checkpoint, used as the canonical
	/// source for the executionId / orchestrationName / status pointer triple. The child's
	/// run record may report a different (more recent) terminal status if the child was
	/// retried independently — we prefer the parent's snapshot for consistency with what
	/// downstream templates saw at original-run time.</param>
	/// <param name="childRecord">The child run's persisted record as loaded from
	/// <see cref="IRunStore.GetRunAsync"/>.</param>
	private static ChildOrchestrationInfo ProjectRehydratedChildInfo(
		CheckpointStepResult checkpoint,
		OrchestrationRunRecord childRecord)
	{
		var stepResults = childRecord.StepRecords.ToDictionary(
			kvp => kvp.Key,
			kvp => new ChildStepInfo
			{
				Status = kvp.Value.Status,
				Content = kvp.Value.Content,
				RawContent = kvp.Value.RawContent,
				ErrorMessage = kvp.Value.ErrorMessage,
				SavedFiles = kvp.Value.SavedFiles ?? [],
			},
			StringComparer.OrdinalIgnoreCase);

		return new ChildOrchestrationInfo
		{
			ExecutionId = checkpoint.ChildExecutionId ?? childRecord.RunId,
			OrchestrationName = checkpoint.ChildOrchestrationName ?? childRecord.OrchestrationName,
			Status = checkpoint.ChildStatus ?? childRecord.Status,
			ErrorMessage = null,                                 // Top-level error is captured on the parent step's ErrorMessage.
			FinalContent = childRecord.FinalContent,
			CompletionReason = childRecord.CompletionReason,
			Cancellation = childRecord.Cancellation,
			StepResults = stepResults,
			StartedAt = childRecord.StartedAt,
			CompletedAt = childRecord.CompletedAt,
		};
	}

	/// <summary>
	/// Returns true when <paramref name="errorMessage"/> is the bare default emitted by
	/// <see cref="ExecutionResult.Cancelled(string?)"/> with no caller-supplied detail.
	/// Used to decide whether the post-run cancellation-cause enricher may rewrite it.
	/// </summary>
	private static bool IsDefaultCancelledMessage(string? errorMessage) =>
		errorMessage is null || errorMessage == "Cancelled";

	/// <summary>
	/// Prefix used when a step is skipped because <em>all</em> of its dependency failures
	/// trace back to one or more <see cref="ExecutionStatus.NoAction"/> roots. Kept as a
	/// constant so both the producer (the skip-reason builder) and the consumer
	/// (<see cref="TryCollectNoActionRoots"/>) agree on the marker.
	/// </summary>
	private const string NoActionSkipReasonPrefix = "Skipped because dependencies required no action:";

	/// <summary>
	/// Walks back through <paramref name="depName"/>'s ancestry in <paramref name="stepResults"/>
	/// and accumulates the original <see cref="ExecutionStatus.NoAction"/> step names that
	/// caused the cascade.
	/// </summary>
	/// <param name="depName">A direct dependency name of the step being evaluated.</param>
	/// <param name="stepResults">Map of step name → execution result for steps that have completed.</param>
	/// <param name="roots">Accumulator that receives the originating NoAction step names.</param>
	/// <param name="visited">Cycle guard for the recursion.</param>
	/// <returns>
	/// <c>true</c> if <paramref name="depName"/> is rooted (directly or transitively) in a
	/// NoAction step — in which case at least one entry is added to <paramref name="roots"/>.
	/// <c>false</c> if the dep failed, was cancelled, or was skipped for any non-NoAction
	/// reason (or simply is not present in <paramref name="stepResults"/>).
	/// </returns>
	private static bool TryCollectNoActionRoots(
		string depName,
		IReadOnlyDictionary<string, ExecutionResult> stepResults,
		HashSet<string> roots,
		HashSet<string> visited)
	{
		if (!visited.Add(depName))
		{
			// Cycle guard. DAGs shouldn't loop, but be defensive: a previously visited
			// node already contributed (or failed to contribute) its roots; don't recount.
			return true;
		}

		if (!stepResults.TryGetValue(depName, out var result))
		{
			return false;
		}

		if (result.Status == ExecutionStatus.NoAction)
		{
			roots.Add(depName);
			return true;
		}

		if (result.Status == ExecutionStatus.Skipped
			&& result.ErrorMessage is { } msg
			&& msg.StartsWith(NoActionSkipReasonPrefix, StringComparison.Ordinal))
		{
			// Parse out the names from the bracketed list "...: [a, b, c]". Each name
			// must itself be present in stepResults so we can recurse and collect its
			// own NoAction roots (which will normalize the chain to true originators).
			var open = msg.IndexOf('[', StringComparison.Ordinal);
			var close = msg.LastIndexOf(']');
			if (open >= 0 && close > open)
			{
				var inner = msg.Substring(open + 1, close - open - 1);
				var anyResolved = false;
				foreach (var raw in inner.Split(','))
				{
					var name = raw.Trim();
					if (name.Length == 0)
					{
						continue;
					}
					if (TryCollectNoActionRoots(name, stepResults, roots, visited))
					{
						anyResolved = true;
					}
				}
				if (anyResolved)
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Returns a new <see cref="CancellationDetails"/> with <see cref="CancellationDetails.Progress"/>
	/// populated from <paramref name="stepResults"/> and <paramref name="stepRecords"/>. The summary
	/// is computed against the steps DECLARED on the orchestration. The semantics are:
	///   <list type="bullet">
	///     <item>StepsCompleted: ended <c>Succeeded</c>.</item>
	///     <item>StepsCancelled: ended <c>Cancelled</c> (covers both interrupted-in-flight and cascade-cancelled).</item>
	///     <item>StepsFailed: ended <c>Failed</c>.</item>
	///     <item>StepsSkippedOrNoAction: ended <c>Skipped</c> or <c>NoAction</c>.</item>
	///     <item>StepsNotStarted: no record at all (computed as a residual).</item>
	///     <item>CancelledSteps: names of steps that ended <c>Cancelled</c>, in declaration order.</item>
	///   </list>
	/// </summary>
	private static CancellationDetails AttachProgressSummary(
		CancellationDetails details,
		Orchestration orchestration,
		IReadOnlyDictionary<string, ExecutionResult> stepResults,
		IReadOnlyDictionary<string, StepRunRecord> stepRecords)
	{
		var totalSteps = orchestration.Steps.Length;
		var stepsCompleted = 0;
		var stepsCancelled = 0;
		var stepsFailed = 0;
		var stepsSkippedOrNoAction = 0;
		var cancelledSteps = new List<string>();

		foreach (var step in orchestration.Steps)
		{
			if (!stepResults.TryGetValue(step.Name, out var result))
			{
				// No execution record at all — step never reached. Counted as not-started below.
				continue;
			}

			switch (result.Status)
			{
				case ExecutionStatus.Succeeded:
					stepsCompleted++;
					break;
				case ExecutionStatus.Cancelled:
					stepsCancelled++;
					cancelledSteps.Add(step.Name);
					break;
				case ExecutionStatus.Failed:
					stepsFailed++;
					break;
				case ExecutionStatus.Skipped:
				case ExecutionStatus.NoAction:
					stepsSkippedOrNoAction++;
					break;
			}
		}

		var stepsNotStarted = Math.Max(
			0,
			totalSteps - (stepsCompleted + stepsCancelled + stepsFailed + stepsSkippedOrNoAction));

		// Find the most-recently-completed step by looking at successful step records' CompletedAt.
		string? lastCompletedStep = null;
		DateTimeOffset? lastCompletedAt = null;
		foreach (var (name, record) in stepRecords)
		{
			if (record.Status != ExecutionStatus.Succeeded)
				continue;

			if (lastCompletedAt is null || record.CompletedAt > lastCompletedAt)
			{
				lastCompletedAt = record.CompletedAt;
				lastCompletedStep = name;
			}
		}

		var progress = new CancellationProgressSummary
		{
			TotalSteps = totalSteps,
			StepsCompleted = stepsCompleted,
			StepsCancelled = stepsCancelled,
			StepsFailed = stepsFailed,
			StepsSkippedOrNoAction = stepsSkippedOrNoAction,
			StepsNotStarted = stepsNotStarted,
			LastCompletedStep = lastCompletedStep,
			LastCompletedAt = lastCompletedAt,
			CancelledSteps = cancelledSteps,
		};

		return new CancellationDetails
		{
			Kind = details.Kind,
			TimeoutSeconds = details.TimeoutSeconds,
			Source = details.Source,
			Detail = details.Detail,
			RequestedAt = details.RequestedAt,
			Progress = progress,
			CallerReason = details.CallerReason,
			CallerSource = details.CallerSource,
			CallerIdentity = details.CallerIdentity,
			CallerAddress = details.CallerAddress,
			CallerUserAgent = details.CallerUserAgent,
		};
	}

	/// <summary>
	/// Returns a copy of <paramref name="record"/> with only its <see cref="StepRunRecord.ErrorMessage"/> replaced.
	/// Used to enrich Cancelled step records with the determined cancellation cause without
	/// losing any of the other fields the original record carried.
	/// </summary>
	private static StepRunRecord CloneRecordWithError(StepRunRecord record, string? errorMessage, StepExecutionTrace? trace = null) => new()
	{
		StepName = record.StepName,
		Status = record.Status,
		RestoredFromRunId = record.RestoredFromRunId,
		StartedAt = record.StartedAt,
		CompletedAt = record.CompletedAt,
		Content = record.Content,
		RawContent = record.RawContent,
		ErrorMessage = errorMessage,
		Parameters = record.Parameters,
		LoopIteration = record.LoopIteration,
		RawDependencyOutputs = record.RawDependencyOutputs,
		PromptSent = record.PromptSent,
		ActualModel = record.ActualModel,
		SelectedModel = record.SelectedModel,
		RequestedModelInfo = record.RequestedModelInfo,
		SelectedModelInfo = record.SelectedModelInfo,
		ActualModelInfo = record.ActualModelInfo,
		ConfiguredProvider = record.ConfiguredProvider,
		ActualProvider = record.ActualProvider,
		Usage = record.Usage,
		Trace = trace ?? record.Trace,
		SavedFiles = record.SavedFiles,
		RetryHistory = record.RetryHistory,
		ErrorCategory = record.ErrorCategory,
		ErrorDetails = record.ErrorDetails,
		SkipKind = record.SkipKind,
		Condition = record.Condition,
		ChildExecutionId = record.ChildExecutionId,
		ChildOrchestrationName = record.ChildOrchestrationName,
		ChildStatus = record.ChildStatus,
	};

	[LoggerMessage(Level = LogLevel.Warning, Message = "Cancelled step workers did not fully settle before finalizing run {RunId}")]
	private partial void LogStepSettlementIncomplete(Exception exception, string runId);

	private sealed class RemainingDependencies(int count)
	{
		public int Count = count;
	}

	private async Task<IAsyncDisposable> ObserveRunScopeStartupAsync(Task<IAsyncDisposable> starting, CancellationTokenSource cancellation, string runId)
	{
		try
		{ return await starting.ConfigureAwait(false); }
		catch
		{
			await CancelRunScopeStartupAsync(cancellation, runId).ConfigureAwait(false);
			throw;
		}
	}

	private async Task CancelRunScopeStartupAsync(CancellationTokenSource cancellation, string runId)
	{
		try
		{ await cancellation.CancelAsync().ConfigureAwait(false); }
		catch (Exception ex) { LogRunScopeCleanupFailed(ex, runId); }
	}

	[LoggerMessage(Level = LogLevel.Warning, Message = "Failed to clean up a provider scope after startup failure for run {RunId}")]
	private partial void LogRunScopeCleanupFailed(Exception exception, string runId);

	private static void StartStepWorker(
		Func<Task> execute, TaskCompletionSource<ExecutionResult> completion, ConcurrentBag<Task> workers)
	{
		// Register before scheduling: a very fast worker can finish before Task.Run returns.
		var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		workers.Add(settled.Task);
		_ = Task.Run(async () =>
		{
			try
			{
				await execute().ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				completion.TrySetException(ex);
			}
			finally
			{
				settled.TrySetResult();
			}
		});
	}

	private static string BuildFinalContent(OrchestrationResult orchestrationResult)
	{
		if (orchestrationResult.Status is ExecutionStatus.Cancelled or ExecutionStatus.Failed)
		{
			var summary = new System.Text.StringBuilder();

			if (orchestrationResult.CompletionReason is not null)
			{
				summary.AppendLine($"Orchestration completed early: {orchestrationResult.CompletionReason}");
			}
			else if (orchestrationResult.Cancellation is { } cancel)
			{
				// Surface the structured cancellation cause (timeout vs caller-cancel vs orchestra_complete)
				// directly in the human-readable summary so users do not have to back it out from timestamps.
				summary.AppendLine($"Orchestration was cancelled: {cancel.Reason}.");
			}
			else
			{
				summary.AppendLine(orchestrationResult.Status == ExecutionStatus.Cancelled
					? "Orchestration was cancelled."
					: "Orchestration failed.");
			}

			var succeeded = orchestrationResult.StepResults
				.Where(kv => kv.Value.Status == ExecutionStatus.Succeeded)
				.Select(kv => kv.Key).ToList();
			var failed = orchestrationResult.StepResults
				.Where(kv => kv.Value.Status == ExecutionStatus.Failed)
				.Select(kv => kv.Key).ToList();
			var cancelled = orchestrationResult.StepResults
				.Where(kv => kv.Value.Status == ExecutionStatus.Cancelled)
				.Select(kv => kv.Key).ToList();
			var skipped = orchestrationResult.StepResults
				.Where(kv => kv.Value.Status == ExecutionStatus.Skipped)
				.Select(kv => kv.Key).ToList();
			var noAction = orchestrationResult.StepResults
				.Where(kv => kv.Value.Status == ExecutionStatus.NoAction)
				.Select(kv => kv.Key).ToList();

			if (succeeded.Count > 0)
				summary.AppendLine($"Completed steps: {string.Join(", ", succeeded)}");
			if (noAction.Count > 0)
				summary.AppendLine($"No action steps: {string.Join(", ", noAction)}");
			if (failed.Count > 0)
			{
				summary.AppendLine($"Failed steps: {string.Join(", ", failed)}");
				foreach (var stepName in failed)
				{
					var errorMessage = orchestrationResult.StepResults[stepName].ErrorMessage;
					if (!string.IsNullOrEmpty(errorMessage))
						summary.AppendLine($"  {stepName}: {errorMessage}");
				}
			}
			if (cancelled.Count > 0)
				summary.AppendLine($"Cancelled steps: {string.Join(", ", cancelled)}");
			if (skipped.Count > 0)
				summary.AppendLine($"Skipped steps: {string.Join(", ", skipped)}");

			return summary.ToString();
		}

		// For successful completions, include completion reason if available
		if (orchestrationResult.CompletionReason is not null)
		{
			return $"Orchestration completed: {orchestrationResult.CompletionReason}";
		}

		if (orchestrationResult.Results.Count == 1)
		{
			return orchestrationResult.Results.Values.First().Content;
		}

		return string.Join("\n\n---\n\n",
			orchestrationResult.Results
				.Where(kv => kv.Value.Status == ExecutionStatus.Succeeded)
				.Select(kv => $"## {kv.Key}\n{kv.Value.Content}"));
	}

	private async Task ExecuteStepHooksAsync(
		HookRuntime hookRuntime,
		HookDefinition[] hooks,
		Orchestration orchestration,
		OrchestrationExecutionContext executionContext,
		string runId,
		DateTimeOffset runStartedAt,
		string? triggerId,
		IReadOnlyDictionary<string, StepRunRecord> stepRecords,
		IReadOnlyDictionary<string, OrchestrationStep> allSteps,
		StepRunRecord currentRecord,
		ConcurrentQueue<HookExecutionRecord> hookExecutions,
		string? finalContent,
		CancellationToken cancellationToken)
	{
		if (hooks.Length == 0)
			return;

		var terminalStepNames = GetTerminalStepNames(allSteps);
		var context = new HookExecutionContext
		{
			Orchestration = orchestration,
			ExecutionContext = executionContext,
			RunId = runId,
			RunStartedAt = runStartedAt,
			TriggerId = triggerId,
			StepRecords = stepRecords,
			TerminalStepNames = terminalStepNames,
			CurrentStepRecord = currentRecord,
			FinalContent = finalContent,
		};

		if (currentRecord.Status == ExecutionStatus.Failed)
		{
			EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.StepFailure, context, cancellationToken).ConfigureAwait(false));
		}
		else if (currentRecord.Status == ExecutionStatus.Succeeded)
		{
			EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.StepSuccess, context, cancellationToken).ConfigureAwait(false));
		}

		EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.StepAfter, context, cancellationToken).ConfigureAwait(false));
	}

	private async Task ExecuteOrchestrationHooksAsync(
		HookRuntime hookRuntime,
		HookDefinition[] hooks,
		Orchestration orchestration,
		OrchestrationExecutionContext executionContext,
		string runId,
		DateTimeOffset runStartedAt,
		DateTimeOffset runCompletedAt,
		string? triggerId,
		IReadOnlyDictionary<string, StepRunRecord> stepRecords,
		ConcurrentQueue<HookExecutionRecord> hookExecutions,
		string finalContent,
		ExecutionStatus orchestrationStatus,
		CancellationToken cancellationToken)
	{
		if (hooks.Length == 0)
			return;

		var allSteps = orchestration.Steps.ToDictionary(s => s.Name, s => s);
		var context = new HookExecutionContext
		{
			Orchestration = orchestration,
			ExecutionContext = executionContext,
			RunId = runId,
			RunStartedAt = runStartedAt,
			RunCompletedAt = runCompletedAt,
			TriggerId = triggerId,
			OrchestrationStatus = orchestrationStatus,
			StepRecords = stepRecords,
			TerminalStepNames = GetTerminalStepNames(allSteps),
			FinalContent = finalContent,
		};

		if (orchestrationStatus == ExecutionStatus.Failed)
		{
			EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.OrchestrationFailure, context, cancellationToken).ConfigureAwait(false));
		}
		else if (orchestrationStatus == ExecutionStatus.Succeeded)
		{
			EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.OrchestrationSuccess, context, cancellationToken).ConfigureAwait(false));
		}

		EnqueueHookExecutions(hookExecutions, await hookRuntime.ExecuteAsync(hooks, HookEventType.OrchestrationAfter, context, cancellationToken).ConfigureAwait(false));
	}

	private static string[] GetTerminalStepNames(IReadOnlyDictionary<string, OrchestrationStep> allSteps)
	{
		var dependedOn = new HashSet<string>(
			allSteps.Values.SelectMany(s => s.DependsOn),
			StringComparer.OrdinalIgnoreCase);

		return allSteps.Keys
			.Where(name => !dependedOn.Contains(name))
			.ToArray();
	}

	/// <summary>
	/// Fires the <c>step.awaitingInput</c> hook event for a step that has begun waiting
	/// for human input. Wired into <see cref="OrchestrationExecutionContext.OnAwaitingInput"/>
	/// so step executors and engine tools can trigger the notification path. Failures are
	/// logged and swallowed so they don't propagate into the wait.
	/// </summary>
	private async Task FireAwaitingInputHookSafeAsync(
		HookRuntime hookRuntime,
		HookDefinition[] hooks,
		Orchestration orchestration,
		string runId,
		DateTimeOffset runStartedAt,
		string? triggerId,
		IReadOnlyDictionary<string, StepRunRecord> stepRecords,
		IReadOnlyDictionary<string, OrchestrationStep> allSteps,
		PendingInputRecord pending,
		ConcurrentQueue<HookExecutionRecord> hookExecutions)
	{
		try
		{
			// Synthesize a StepRunRecord for the in-progress await so the hook payload's
			// "current step" is meaningful. Status is AwaitingInput.
			var awaitingRecord = new StepRunRecord
			{
				StepName = pending.StepName,
				Status = ExecutionStatus.AwaitingInput,
				StartedAt = pending.CreatedAt,
				CompletedAt = pending.CreatedAt,
				Content = pending.Prompt,
				Parameters = new Dictionary<string, string>(),
				RawDependencyOutputs = new Dictionary<string, string>(),
			};

			// Build a synthetic context. We don't have an OrchestrationExecutionContext at
			// hand here, so construct a minimal one for hook payload formatting.
			var dummyContext = new OrchestrationExecutionContext
			{
				OrchestrationInfo = new OrchestrationInfo(
					orchestration.Name,
					orchestration.Version,
					runId,
					runStartedAt,
					orchestration.SourcePath,
					orchestration.SourceDirectory),
			};

			var ctx = new HookExecutionContext
			{
				Orchestration = orchestration,
				ExecutionContext = dummyContext,
				RunId = runId,
				RunStartedAt = runStartedAt,
				TriggerId = triggerId,
				StepRecords = stepRecords,
				TerminalStepNames = GetTerminalStepNames(allSteps),
				CurrentStepRecord = awaitingRecord,
				FinalContent = pending.Prompt,
			};

			var executions = await hookRuntime.ExecuteAsync(hooks, HookEventType.StepAwaitingInput, ctx, CancellationToken.None).ConfigureAwait(false);
			EnqueueHookExecutions(hookExecutions, executions);
		}
		catch (Exception ex)
		{
			LogAwaitingInputHookFailed(pending.StepName, ex);
		}
	}

	private static HookDefinition[] CombineHooks(HookDefinition[] globalHooks, HookDefinition[] orchestrationHooks)
	{
		var markedOrchestrationHooks = MarkHookSources(orchestrationHooks, HookSource.Orchestration);

		if (globalHooks.Length == 0)
			return markedOrchestrationHooks;
		if (markedOrchestrationHooks.Length == 0)
			return globalHooks;

		return [.. globalHooks, .. markedOrchestrationHooks];
	}

	private static HookDefinition[] MarkHookSources(HookDefinition[] hooks, HookSource source)
	{
		foreach (var hook in hooks)
		{
			hook.Source = source;
		}

		return hooks;
	}

	private static void EnqueueHookExecutions(ConcurrentQueue<HookExecutionRecord> queue, IReadOnlyList<HookExecutionRecord> executions)
	{
		foreach (var execution in executions)
		{
			queue.Enqueue(execution);
		}
	}

	/// <summary>
	/// Aggregates token usage across all step records that have usage data.
	/// Returns null if no steps have token usage.
	/// </summary>
	private static TokenUsage? AggregateTokenUsage(IEnumerable<StepRunRecord> stepRecords)
	{
		var totalInput = 0;
		var totalOutput = 0;
		var totalCacheRead = 0;
		var totalCacheWrite = 0;
		double? totalCost = null;
		double? totalDuration = null;
		var hasUsage = false;

		foreach (var record in stepRecords)
		{
			if (record.Usage is null || record.RestoredFromRunId is not null)
				continue;
			hasUsage = true;

			totalInput += record.Usage.InputTokens;
			totalOutput += record.Usage.OutputTokens;
			totalCacheRead += record.Usage.CacheReadTokens;
			totalCacheWrite += record.Usage.CacheWriteTokens;

			if (record.Usage.Cost is not null)
				totalCost = (totalCost ?? 0) + record.Usage.Cost.Value;
			if (record.Usage.Duration is not null)
				totalDuration = (totalDuration ?? 0) + record.Usage.Duration.Value;
		}

		if (!hasUsage)
			return null;

		return new TokenUsage
		{
			InputTokens = totalInput,
			OutputTokens = totalOutput,
			CacheReadTokens = totalCacheRead,
			CacheWriteTokens = totalCacheWrite,
			Cost = totalCost,
			Duration = totalDuration,
		};
	}

	#region Source-Generated Logging

	[LoggerMessage(Level = LogLevel.Information, Message = "Starting orchestration '{Name}'...")]
	private partial void LogStartingOrchestration(string name);

	[LoggerMessage(Level = LogLevel.Information, Message = "Launching step '{StepName}' (no dependencies)")]
	private partial void LogLaunchingStep(string stepName);

	[LoggerMessage(Level = LogLevel.Information, Message = "Orchestration '{Name}' completed successfully.")]
	private partial void LogOrchestrationSucceeded(string name);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Orchestration '{Name}' completed with failures.")]
	private partial void LogOrchestrationFailed(string name);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Orchestration '{Name}' was cancelled.")]
	private partial void LogOrchestrationCancelled(string name);

	[LoggerMessage(Level = LogLevel.Error, Message = "Failed to save run record for orchestration '{Name}', run '{RunId}'.")]
	private partial void LogRunStoreSaveFailed(Exception ex, string name, string runId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Run record for orchestration '{Name}', run '{RunId}' was not saved because the host is shutting down; checkpoint remains resumable.")]
	private partial void LogRunStoreSkippedForHostShutdown(string name, string runId);

	// A step cancelled before it ran is an expected outcome of the orchestration wrapping up —
	// e.g. an upstream step called orchestra_complete / set_status to finish early, or the run was
	// cancelled. It is not an error, so log at Information rather than paging operators with a warning.
	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' cancelled before starting.")]
	private partial void LogStepCancelledBeforeStart(string stepName);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Skipping step '{StepName}': {Reason}")]
	private partial void LogSkippingStep(string stepName, string reason);

	[LoggerMessage(Level = LogLevel.Information, Message = "Skipping step '{StepName}': {Reason}")]
	private partial void LogSkippingStepBenign(string stepName, string reason);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' skipped because all dependency failures trace back to NoAction root(s): {Roots}")]
	private partial void LogStepSkippedDueToNoActionRoots(string stepName, string roots);

	[LoggerMessage(Level = LogLevel.Information, Message = "Running step '{StepName}'...")]
	private partial void LogRunningStep(string stepName);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' completed successfully.")]
	private partial void LogStepSucceeded(string stepName);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' completed with no action: {Reason}")]
	private partial void LogStepNoAction(string stepName, string reason);

	[LoggerMessage(Level = LogLevel.Error, Message = "Step '{StepName}' failed: {Error}")]
	private partial void LogStepFailed(string stepName, string? error);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Loop target '{Target}' not found for checker '{Checker}', skipping loop.")]
	private partial void LogLoopTargetNotFound(string target, string checker);

	[LoggerMessage(Level = LogLevel.Information, Message = "[{Checker}] Loop exit condition met after {Iterations} iteration(s).")]
	private partial void LogLoopExitConditionMet(string checker, int iterations);

	[LoggerMessage(Level = LogLevel.Information, Message = "[{Checker}] Loop iteration {Iteration}/{MaxIterations} — re-running '{Target}' with feedback.")]
	private partial void LogLoopIteration(string checker, int iteration, int maxIterations, string target);

	[LoggerMessage(Level = LogLevel.Warning, Message = "[{Target}] Failed during loop iteration {Iteration}, stopping loop.")]
	private partial void LogLoopTargetFailed(string target, int iteration);

	[LoggerMessage(Level = LogLevel.Warning, Message = "[{Checker}] Failed during loop iteration {Iteration}, stopping loop.")]
	private partial void LogLoopCheckerFailed(string checker, int iteration);

	[LoggerMessage(Level = LogLevel.Warning, Message = "[{Checker}] Loop exhausted {MaxIterations} iterations without meeting exit condition. Using last result.")]
	private partial void LogLoopExhausted(string checker, int maxIterations);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' has a timeout of {TimeoutSeconds} seconds.")]
	private partial void LogStepTimeout(string stepName, int timeoutSeconds);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' has a timeout of {TimeoutSeconds} seconds, enforced by the child launcher's sync-invoke timeout.")]
	private partial void LogStepTimeoutDelegatedToLauncher(string stepName, int timeoutSeconds);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Step '{StepName}' timed out after {TimeoutSeconds} seconds.")]
	private partial void LogStepTimedOut(string stepName, int timeoutSeconds);

	[LoggerMessage(Level = LogLevel.Information, Message = "Orchestration '{Name}' has a timeout of {TimeoutSeconds} seconds.")]
	private partial void LogOrchestrationTimeout(string name, int timeoutSeconds);

	[LoggerMessage(Level = LogLevel.Error, Message = "Orchestration '{Name}' timed out after {TimeoutSeconds} seconds.")]
	private partial void LogOrchestrationTimedOut(string name, int timeoutSeconds);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Step '{StepName}' failed, retrying ({Attempt}/{MaxRetries}): {Error}. Waiting {DelaySeconds}s...")]
	private partial void LogStepRetry(string stepName, int attempt, int maxRetries, string error, double delaySeconds);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Step '{StepName}' retry aborted: step timed out and retryOnTimeout is disabled (attempt {Attempt}).")]
	private partial void LogStepRetryAbortedTimeout(string stepName, int attempt);

	[LoggerMessage(Level = LogLevel.Error, Message = "Step '{StepName}' failed after exhausting all {MaxRetries} retry attempts.")]
	private partial void LogStepRetryExhausted(string stepName, int maxRetries);

	[LoggerMessage(Level = LogLevel.Error, Message = "Step '{StepName}' not retried — agent client is unhealthy. Error: {Error}")]
	private partial void LogStepRetrySkippedClientUnhealthy(string stepName, string error);

	[LoggerMessage(Level = LogLevel.Information, Message = "Checkpoint saved for orchestration '{Name}', run '{RunId}' after step '{StepName}' ({CompletedSteps}/{TotalSteps}).")]
	private partial void LogCheckpointSaved(string name, string runId, string stepName, int completedSteps, int totalSteps);

	[LoggerMessage(Level = LogLevel.Information, Message = "Initial checkpoint saved for orchestration '{Name}', run '{RunId}'.")]
	private partial void LogInitialCheckpointSaved(string name, string runId);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Failed to save checkpoint for orchestration '{Name}', run '{RunId}' after step '{StepName}'.")]
	private partial void LogCheckpointSaveFailed(Exception ex, string name, string runId, string stepName);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete checkpoint for orchestration '{Name}', run '{RunId}'.")]
	private partial void LogCheckpointDeleteFailed(Exception ex, string name, string runId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Checkpoint preserved for orchestration '{Name}', run '{RunId}' because the host is shutting down.")]
	private partial void LogCheckpointPreservedForResume(string name, string runId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Resuming orchestration '{Name}' from checkpoint, run '{RunId}'.")]
	private partial void LogResumingOrchestration(string name, string runId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Resuming orchestration '{Name}', run '{RunId}', restoring {CompletedSteps} completed step(s) from checkpoint.")]
	private partial void LogResumingFromCheckpoint(string name, string runId, int completedSteps);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Child orchestration rehydration failed for restored step '{StepName}' (child executionId '{ChildExecutionId}'); downstream templates may not resolve {{stepName.steps.*}} bindings.")]
	private partial void LogChildRehydrationFailed(string stepName, string childExecutionId, Exception exception);

	[LoggerMessage(Level = LogLevel.Information, Message = "Child orchestration run.json missing for restored step '{StepName}' (child executionId '{ChildExecutionId}'); skipping ChildOrchestrationInfo rehydration. Downstream templates {{stepName.steps.*}} will not resolve in this retry.")]
	private partial void LogChildRehydrationMissing(string stepName, string childExecutionId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' requested orchestration completion: {Reason}")]
	private partial void LogOrchestrationCompleteRequested(string stepName, string reason);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' is disabled (enabled: false), skipping with empty result.")]
	private partial void LogStepDisabled(string stepName);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}' skipped: condition evaluated to false: {Condition}")]
	private partial void LogStepConditionFalse(string stepName, string condition);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Step '{StepName}' condition evaluated to true: {Condition}")]
	private partial void LogStepConditionTrue(string stepName, string condition);

	[LoggerMessage(Level = LogLevel.Error, Message = "Step '{StepName}' failed: could not evaluate condition '{Condition}': {Error}")]
	private partial void LogStepConditionError(string stepName, string condition, string error);

	[LoggerMessage(Level = LogLevel.Information, Message = "Step '{StepName}': a dependency did not succeed, but its condition reasons about outcomes ('{Condition}'), so the condition decides instead of the failure cascade.")]
	private partial void LogStepCascadeSuspendedByCondition(string stepName, string condition);

	[LoggerMessage(Level = LogLevel.Information, Message = "Orchestration '{Name}': step concurrency limited to {MaxConcurrency} at a time.")]
	private partial void LogStepConcurrencyLimit(string name, int maxConcurrency);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Step '{StepName}' failed and onStepFailure is 'stop': cancelling every unfinished step. Error: {Error}")]
	private partial void LogStepFailureStop(string stepName, string error);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Step '{StepName}' is ready but waiting for a concurrency slot.")]
	private partial void LogStepWaitingForSlot(string stepName);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Step '{StepName}' acquired a concurrency slot after waiting {WaitedSeconds:F1}s.")]
	private partial void LogStepAcquiredSlot(string stepName, double waitedSeconds);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Step '{StepName}' has unresolved template expression: {Expression}")]
	private partial void LogUnresolvedTemplateExpression(string stepName, string expression);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Step '{StepName}': scheduling launch on thread {ThreadId}")]
	private partial void LogStepLaunchScheduled(string stepName, int threadId);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Step '{StepName}': task started on thread {ThreadId}")]
	private partial void LogStepTaskStarted(string stepName, int threadId);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Run '{RunId}': about to create run scope on thread {ThreadId}")]
	private partial void LogRunScopeAboutToCreate(string runId, int threadId);

	[LoggerMessage(Level = LogLevel.Debug, Message = "Run '{RunId}': run scope ready on thread {ThreadId}")]
	private partial void LogRunScopeReady(string runId, int threadId);

	[LoggerMessage(Level = LogLevel.Information, Message = "Run '{RunId}' ({OrchestrationName}): input handler started; no step runs until it completes.")]
	private partial void LogInputHandlerStarted(string runId, string orchestrationName);

	[LoggerMessage(Level = LogLevel.Information, Message = "Run '{RunId}' ({OrchestrationName}): input handler completed in {ElapsedSeconds:F1}s (parametersReplaced={ParametersReplaced}).")]
	private partial void LogInputHandlerCompleted(string runId, string orchestrationName, double elapsedSeconds, bool parametersReplaced);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Run '{RunId}' ({OrchestrationName}): input handler cancelled after {ElapsedSeconds:F1}s.")]
	private partial void LogInputHandlerCancelled(string runId, string orchestrationName, double elapsedSeconds);

	[LoggerMessage(Level = LogLevel.Debug, Message = "AsyncLocal diagnostic [{Where}]: runScopedClient={ClientHash} on thread {ThreadId}")]
	private partial void LogAsyncLocalDiagnostic(string where, string clientHash, int threadId);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Awaiting-input hook for step '{StepName}' failed.")]
	private partial void LogAwaitingInputHookFailed(string stepName, Exception ex);

	#endregion
}
