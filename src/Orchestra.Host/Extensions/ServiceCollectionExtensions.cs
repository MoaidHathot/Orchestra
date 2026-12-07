using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orchestra.Engine;
using Orchestra.Engine.Serialization;
using Orchestra.Host.Api;
using Orchestra.Host.Export;
using Orchestra.Host.Hosting;
using Orchestra.Host.Mcp;
using Orchestra.Host.McpServer;
using Orchestra.Host.Persistence;
using Orchestra.Host.Profiles;
using Orchestra.Host.Registry;
using Orchestra.Host.Services;
using Orchestra.Host.Triggers;
using Orchestra.ProcessHost;
using Orchestra.Watchers;
using Orchestra.Watchers.Runtime;
using Orchestra.Watchers.State;

namespace Orchestra.Host.Extensions;

/// <summary>
/// Extension methods for registering Orchestra Host services with dependency injection.
/// </summary>
public static class ServiceCollectionExtensions
{
	/// <summary>
	/// Adds Orchestra Host services to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Optional configuration action.</param>
	/// <param name="loadConfigurationFile">
	/// When <c>true</c> (default), <c>orchestra.json</c> is loaded and applied before the
	/// <paramref name="configure"/> overrides run. Set to <c>false</c> for a reproducible host
	/// that ignores the user's <c>orchestra.json</c> entirely (used by <c>orchestra-exec --no-config</c>).
	/// </param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOrchestraHost(
		this IServiceCollection services,
		Action<OrchestrationHostOptions>? configure = null,
		bool loadConfigurationFile = true)
	{
		return services.AddOrchestraHost((options, _) => configure?.Invoke(options), loadConfigurationFile);
	}

	/// <summary>
	/// Adds Orchestra Host services to the service collection with access to <see cref="IConfiguration"/>.
	/// The configure callback receives the host's <see cref="IConfiguration"/> resolved from the
	/// service provider, which includes values injected by <c>WebApplicationFactory.ConfigureAppConfiguration</c>.
	/// This overload is the recommended way to wire data-path and other settings in ASP.NET Core apps
	/// because it guarantees test overrides are visible.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action receiving options and the host's IConfiguration.</param>
	/// <param name="loadConfigurationFile">
	/// When <c>true</c> (default), <c>orchestra.json</c> is loaded and applied before the
	/// <paramref name="configure"/> overrides run. Set to <c>false</c> for a reproducible host
	/// that ignores the user's <c>orchestra.json</c> entirely (used by <c>orchestra-exec --no-config</c>).
	/// </param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOrchestraHost(
		this IServiceCollection services,
		Action<OrchestrationHostOptions, IConfiguration> configure,
		bool loadConfigurationFile = true)
	{
		// Register OrchestrationHostOptions via a factory delegate so creation is
		// deferred until first resolution.  This is critical for
		// WebApplicationFactory-based tests: their ConfigureAppConfiguration
		// callbacks run during Build(), which is *after* AddOrchestraHost() but
		// *before* service resolution.  By deferring options creation we allow
		// test overrides (e.g. data-path) to take effect.
		//
		// We resolve IConfiguration from the service provider — this is the
		// *host's* configuration which includes all sources added by the factory.
		services.AddSingleton(sp =>
		{
			var options = new OrchestrationHostOptions();
			var configuration = sp.GetRequiredService<IConfiguration>();
			var configLogger = sp.GetRequiredService<ILoggerFactory>()
				.CreateLogger("Orchestra.Host.OrchestraConfigLoader");

			// Load config file first (orchestra.json), then let programmatic overrides win.
			// Skipping the file (loadConfigurationFile=false) yields a reproducible host that
			// uses built-in defaults plus only the explicit programmatic overrides.
			if (loadConfigurationFile)
				OrchestraConfigLoader.LoadAndApply(options, configLogger);
			configure.Invoke(options, configuration);

			// Resolve HostBaseUrl: prefer the application's own listening address over
			// the value from orchestra.json.  The config file value may target a different
			// host (e.g. the Server on :5200 while the Portal runs on :5100).  Using the
			// current process's address ensures {{server.url}} resolves correctly for
			// self-referential MCP data-plane connections.
			var appUrl = configuration["Urls"]
				?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
				?? Environment.GetEnvironmentVariable("DOTNET_URLS");
			if (appUrl is not null)
			{
				options.HostBaseUrl = appUrl
					.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.FirstOrDefault()
					?? options.HostBaseUrl;
			}

			// Ensure data path exists
			Directory.CreateDirectory(options.DataPath);

			return options;
		});

		// Register engine services (if not already registered by the consumer)
		services.TryAddSingleton<IScheduler, OrchestrationScheduler>();

		// IHttpContextAccessor is required by DataPlaneTools to read parent-execution
		// headers (set by the engine when an orchestration's prompt step targets /mcp/data)
		// and auto-populate parentExecutionId for nested invoke_orchestration calls.
		services.AddHttpContextAccessor();

		// Engine tool registry (default includes all built-in tools; consumers can customize via AddEngineTools)
		if (!services.Any(d => d.ServiceType == typeof(EngineToolRegistry)))
		{
			services.AddSingleton(EngineToolRegistry.CreateDefault());
		}

		// Register default execution callback if none provided
		// This must be done before TriggerManager is created
		services.TryAddSingleton<ITriggerExecutionCallback, DefaultExecutionCallback>();

		// Dashboard event broadcaster: fans out profile/execution changes to connected Portal
		// SSE clients so the UI can update in real time instead of polling.
		services.TryAddSingleton<DashboardEventBroadcaster>();

		// Turns registry / trigger mutations into `orchestrations-changed` dashboard events so
		// the Portal refreshes its list on change instead of on a timer. Started in
		// InitializeOrchestraHostAsync once the registry and trigger manager exist.
		services.TryAddSingleton<OrchestrationChangeNotifier>();

		// SseOptions: derived from OrchestrationHostOptions.Sse so SSE pipeline caps
		// (replay buffer / channel capacity / subscriber limit / heartbeat) are configurable
		// via orchestra.json or programmatic overrides. Resolved through the options
		// singleton above, which means test ConfigureAppConfiguration callbacks apply.
		services.AddSingleton(sp => sp.GetRequiredService<OrchestrationHostOptions>().Sse);

		// Reporter factory: creates SseReporter instances for all execution paths.
		// Tests can override this with NullOrchestrationReporterFactory via DI.
		services.TryAddSingleton<IOrchestrationReporterFactory, SseReporterFactory>();

		// User-curated run annotations (favorite / title / tags / note).
		// Registered before the run store, which consults it to protect favorites from retention.
		services.AddSingleton<RunAnnotationStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new RunAnnotationStore(opts.DataPath, sp.GetRequiredService<ILogger<RunAnnotationStore>>());
		});

		// File-based run store
		services.AddSingleton<FileSystemRunStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new FileSystemRunStore(
				opts.DataPath,
				sp.GetRequiredService<ILogger<FileSystemRunStore>>(),
				sp.GetRequiredService<RunAnnotationStore>());
		});
		services.AddSingleton<IRunStore>(sp => sp.GetRequiredService<FileSystemRunStore>());

		// Run export (bundle / report / data)
		services.AddSingleton<RunExporter>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new RunExporter(
				opts.DataPath,
				sp.GetRequiredService<FileSystemRunStore>(),
				sp.GetRequiredService<RunAnnotationStore>(),
				sp.GetRequiredService<ILogger<RunExporter>>());
		});

		// File-based checkpoint store
		services.AddSingleton<FileSystemCheckpointStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new FileSystemCheckpointStore(opts.DataPath, sp.GetRequiredService<ILogger<FileSystemCheckpointStore>>());
		});
		services.AddSingleton<ICheckpointStore>(sp => sp.GetRequiredService<FileSystemCheckpointStore>());

		// File-based pending input store (for HITL)
		services.AddSingleton<FileSystemPendingInputStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new FileSystemPendingInputStore(opts.DataPath, sp.GetRequiredService<ILogger<FileSystemPendingInputStore>>());
		});
		services.AddSingleton<IPendingInputStore>(sp => sp.GetRequiredService<FileSystemPendingInputStore>());

		// In-memory waiter for HITL responses
		services.AddSingleton<InMemoryHumanInputWaiter>(sp =>
			new InMemoryHumanInputWaiter(sp.GetRequiredService<ILogger<InMemoryHumanInputWaiter>>()));
		services.AddSingleton<IHumanInputWaiter>(sp => sp.GetRequiredService<InMemoryHumanInputWaiter>());

		// Step type parser registry with built-in parsers (stateless, safe as singleton)
		services.AddSingleton<StepTypeParserRegistry>(_ => OrchestrationParser.CreateDefaultParserRegistry());

		// Active executions tracking
		var activeExecutions = new ConcurrentDictionary<string, CancellationTokenSource>();
		var activeExecutionInfos = new ConcurrentDictionary<string, ActiveExecutionInfo>();
		services.AddSingleton(activeExecutions);
		services.AddSingleton(activeExecutionInfos);

		// Version store for tracking orchestration version history
		services.AddSingleton<FileSystemOrchestrationVersionStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new FileSystemOrchestrationVersionStore(opts.DataPath, sp.GetRequiredService<ILogger<FileSystemOrchestrationVersionStore>>());
		});
		services.AddSingleton<IOrchestrationVersionStore>(sp => sp.GetRequiredService<FileSystemOrchestrationVersionStore>());

		// Orchestration registry (with version store wired up)
		services.AddSingleton<OrchestrationRegistry>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			var registryPersistPath = Path.Combine(opts.DataPath, "registered-orchestrations.json");
			var logger = sp.GetService<ILogger<OrchestrationRegistry>>();
			var versionStore = sp.GetRequiredService<IOrchestrationVersionStore>();
			return new OrchestrationRegistry(persistPath: registryPersistPath, logger: logger, versionStore: versionStore, dataPath: opts.DataPath);
		});

		// McpManager: manages globally shared MCP servers from orchestra.mcp.json
		services.TryAddSingleton<EntraMcpCredentials>();
		services.TryAddSingleton<IInboxIdentity>(sp => sp.GetRequiredService<EntraMcpCredentials>());
		services.TryAddSingleton<AuthenticationInbox>();
		services.AddHostedService<InboxNotifications>();
		services.TryAddSingleton<IInboxDesktopSender, WindowsInboxSender>();
		services.TryAddSingleton<DesktopInboxAlerts>();
		services.AddHostedService(sp => sp.GetRequiredService<DesktopInboxAlerts>());
		services.AddSingleton<McpManager>();
		services.TryAddSingleton<IWatcherMcpBroker>(sp => sp.GetRequiredService<McpManager>());

		// McpServerOptions: a default registration so the launcher can resolve it even when
		// the consumer hasn't called AddMcpServer. AddMcpServer (if called) registers its own
		// configured instance, which wins because AddSingleton wins by last-registration.
		services.TryAddSingleton<McpServerOptions>();

		// ChildOrchestrationLauncher: centralized in-process child orchestration launcher.
		// Used by DataPlaneTools.InvokeOrchestration, TriggerManager, and the manual SSE run
		// endpoint to share a single code path for execution-id generation, nesting, cancellation
		// linking, and ActiveExecutionInfo registration. Registered via an explicit factory so the
		// IAgentProviderRegistry constructor is selected unambiguously (the type also exposes a
		// back-compat AgentBuilder constructor for tests).
		services.AddSingleton<IChildOrchestrationLauncher>(sp => new ChildOrchestrationLauncher(
			sp.GetRequiredService<OrchestrationRegistry>(),
			sp.GetRequiredService<IAgentProviderRegistry>(),
			sp.GetRequiredService<IScheduler>(),
			sp.GetRequiredService<ILoggerFactory>(),
			sp.GetRequiredService<FileSystemRunStore>(),
			sp.GetRequiredService<OrchestrationHostOptions>(),
			sp.GetRequiredService<EngineToolRegistry>(),
			sp.GetRequiredService<McpServerOptions>(),
			sp.GetRequiredService<IOrchestrationReporterFactory>(),
			sp.GetRequiredService<McpManager>(),
			sp.GetRequiredService<ConcurrentDictionary<string, CancellationTokenSource>>(),
			sp.GetRequiredService<ConcurrentDictionary<string, ActiveExecutionInfo>>(),
			sp.GetRequiredService<IPendingInputStore>(),
			sp.GetRequiredService<IHumanInputWaiter>(),
			sp.GetRequiredService<ICheckpointStore>()));

		// ServiceManager: manages external processes and hooks from orchestra.services.json
		services.AddSingleton<ProcessTracker>(sp =>
		{
			// Track PIDs next to the orchestra.json that is actually in effect, not the
			// user-global default. The services being tracked come from the discovered
			// orchestra.services.json (which sits beside the resolved config), so pinning the
			// PID file to the default location would make one project's tracker adopt - and on
			// shutdown, kill - processes started for a different project.
			var configDir = OrchestraConfigLoader.ResolveConfigDirectory();
			var pidFilePath = Path.Combine(configDir, ".orchestra.pids.json");
			return new ProcessTracker(pidFilePath, sp.GetRequiredService<ILogger<ProcessTracker>>());
		});
		services.AddSingleton<ServiceManager>(sp =>
			new ServiceManager(
				sp.GetRequiredService<ILogger<ServiceManager>>(),
				sp.GetRequiredService<ProcessTracker>()));

		// External infrastructure shutdown: registered FIRST so it stops LAST
		// (IHostedService instances are stopped in reverse registration order). This
		// lets triggers and other hosted services shut down before MCPs and managed
		// services are stopped together.
		services.AddHostedService<InfrastructureShutdownService>();

		// ── Profiles & Tags ──

		// Tag store for host-managed orchestration tags
		services.AddSingleton<OrchestrationTagStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new OrchestrationTagStore(opts.DataPath, sp.GetRequiredService<ILogger<OrchestrationTagStore>>());
		});

		// Profile store for file-system profile persistence
		services.AddSingleton<ProfileStore>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();
			return new ProfileStore(opts.DataPath, sp.GetRequiredService<ILogger<ProfileStore>>());
		});

		// Profile manager as a hosted background service (schedule evaluation loop)
		services.AddSingleton<ProfileManager>(sp =>
			new ProfileManager(
				sp.GetRequiredService<ProfileStore>(),
				sp.GetRequiredService<OrchestrationTagStore>(),
				sp.GetRequiredService<OrchestrationRegistry>(),
				sp.GetRequiredService<ILogger<ProfileManager>>())
			{
				SchedulingEnabled = sp.GetRequiredService<OrchestrationHostOptions>().EnableScheduler,
			});
		services.AddHostedService(sp => sp.GetRequiredService<ProfileManager>());

		// Agent provider registry: resolves the AgentBuilder per provider name for per-step /
		// per-orchestration provider selection. Multi-provider composition roots (Server, Exec)
		// register a real AgentProviderRegistry (last registration wins). Single-provider hosts
		// (playgrounds, tests) register only an AgentBuilder, so this fallback wraps it so the
		// engine's IAgentProviderRegistry seam still resolves.
		services.TryAddSingleton<IAgentProviderRegistry>(sp =>
			new SingleAgentProviderRegistry(sp.GetRequiredService<AgentBuilder>()));

		// TriggerManager as a hosted background service
		services.AddSingleton<TriggerManager>(sp =>
		{
			var opts = sp.GetRequiredService<OrchestrationHostOptions>();

			var triggerManager = new TriggerManager(
				sp.GetRequiredService<ConcurrentDictionary<string, CancellationTokenSource>>(),
				sp.GetRequiredService<ConcurrentDictionary<string, ActiveExecutionInfo>>(),
				sp.GetRequiredService<IAgentProviderRegistry>(),
				sp.GetRequiredService<IScheduler>(),
				sp.GetRequiredService<ILoggerFactory>(),
				sp.GetRequiredService<ILogger<TriggerManager>>(),
				opts.DataPath,
				sp.GetRequiredService<IRunStore>(),
				sp.GetRequiredService<ICheckpointStore>(),
				sp.GetRequiredService<IChildOrchestrationLauncher>(),
				sp.GetRequiredService<ITriggerExecutionCallback>(),
				sp.GetRequiredService<EngineToolRegistry>(),
				mcpResolver: sp.GetRequiredService<McpManager>(),
				serverUrl: opts.HostBaseUrl,
				defaultModel: opts.DefaultModel,
				globalHooks: opts.Hooks,
				pendingInputStore: sp.GetRequiredService<IPendingInputStore>(),
				humanInputWaiter: sp.GetRequiredService<IHumanInputWaiter>(),
				defaultReasoningLevel: opts.DefaultReasoningLevel,
				defaultMaxConcurrency: opts.DefaultMaxConcurrency);

			// Apply shutdown timeout from configuration
			triggerManager.ShutdownTimeout = TimeSpan.FromSeconds(opts.ShutdownTimeoutSeconds);

			// Disable the scheduling loop for API-only / isolated one-shot hosts.
			triggerManager.SchedulingEnabled = opts.EnableScheduler;

			// Watcher triggers subscribe through the watcher runtime (registered below).
			triggerManager.WatcherSink = sp.GetRequiredService<IWatcherSubscriptionSink>();

			return triggerManager;
		});
		services.AddHostedService(sp => sp.GetRequiredService<TriggerManager>());

		// Watcher runtime. Registered after TriggerManager so it starts after it and, more
		// importantly, stops BEFORE it (hosted services stop in reverse order): no new watcher
		// dispatches arrive while the trigger manager drains in-flight runs. Dispatches go through
		// TriggerManager so watcher-launched runs count on the trigger like every other origin.
		// State lives beside the orchestra.json in effect - the same root as the PID file above.
		services.TryAddSingleton<IWatcherDispatcher>(sp => new TriggerManagerWatcherDispatcher(sp));
		services.AddOrchestraWatchers(static _ => FileWatcherStateStore.ResolveStateDirectory(OrchestraConfigLoader.ResolveConfigDirectory()));

		// Run retention background service — registered unconditionally; the service
		// itself checks at resolution time whether retention is configured.
		services.AddSingleton(sp => sp.GetRequiredService<OrchestrationHostOptions>().Retention);
		services.AddHostedService<RunRetentionService>();

		// Orchestration sync service — watches the scan directory for file changes.
		// Registered unconditionally; the service exits immediately if watch is disabled.
		services.AddHostedService<OrchestrationSyncService>();

		return services;
	}

	/// <summary>
	/// Adds a trigger execution callback to the service collection.
	/// Call this before AddOrchestraHost if you want to provide a custom callback.
	/// </summary>
	public static IServiceCollection AddTriggerExecutionCallback<T>(this IServiceCollection services)
		where T : class, ITriggerExecutionCallback
	{
		services.AddSingleton<ITriggerExecutionCallback, T>();
		return services;
	}

	/// <summary>
	/// Adds a trigger execution callback instance to the service collection.
	/// Call this before AddOrchestraHost if you want to provide a custom callback.
	/// </summary>
	public static IServiceCollection AddTriggerExecutionCallback(
		this IServiceCollection services,
		ITriggerExecutionCallback callback)
	{
		services.AddSingleton(callback);
		return services;
	}

	/// <summary>
	/// Configures the engine tool registry with custom tools.
	/// Call this before AddOrchestraHost to customize the tools available to prompt steps.
	/// The configure action receives a default registry pre-populated with built-in tools.
	/// </summary>
	public static IServiceCollection AddEngineTools(
		this IServiceCollection services,
		Action<EngineToolRegistry> configure)
	{
		var registry = EngineToolRegistry.CreateDefault();
		configure(registry);
		// Remove any previously registered EngineToolRegistry
		var existing = services.FirstOrDefault(d => d.ServiceType == typeof(EngineToolRegistry));
		if (existing is not null)
			services.Remove(existing);
		services.AddSingleton(registry);
		return services;
	}

	// Helper to conditionally register services
	private static void TryAddSingleton<TService, TImplementation>(this IServiceCollection services)
		where TService : class
		where TImplementation : class, TService
	{
		if (!services.Any(d => d.ServiceType == typeof(TService)))
		{
			services.AddSingleton<TService, TImplementation>();
		}
	}

	private static void TryAddSingleton<TService>(this IServiceCollection services)
		where TService : class
	{
		if (!services.Any(d => d.ServiceType == typeof(TService)))
		{
			services.AddSingleton<TService>();
		}
	}
}

/// <summary>
/// Extension methods for initializing Orchestra Host after the host is built.
/// </summary>
public static class ServiceProviderExtensions
{
	/// <summary>
	/// Initializes Orchestra Host by loading persisted orchestrations and registering triggers.
	/// Call this after the host is built but before it starts.
	///
	/// When running in the "Testing" environment (set by test factories via
	/// <c>UseEnvironment("Testing")</c>), external configuration files
	/// (<c>orchestra.services.json</c> and <c>orchestra.mcp.json</c>) are skipped to prevent
	/// authentication prompts, port conflicts, and other side effects from the developer's
	/// local service configuration. This can also be controlled explicitly by setting the
	/// <c>"skip-services"</c> configuration key to <c>"true"</c>.
	/// </summary>
	public static async Task InitializeOrchestraHostAsync(this IServiceProvider services)
	{
		var options = services.GetRequiredService<OrchestrationHostOptions>();
		var registry = services.GetRequiredService<OrchestrationRegistry>();
		var triggerManager = services.GetRequiredService<TriggerManager>();
		var profileManager = services.GetRequiredService<ProfileManager>();
		var mcpManager = services.GetRequiredService<McpManager>();
		var serviceManager = services.GetRequiredService<ServiceManager>();
		var loggerFactory = services.GetRequiredService<ILoggerFactory>();
		var initLogger = loggerFactory.CreateLogger("Orchestra.Host.Initialization");

		AttachFileLogging(loggerFactory, options, initLogger);
		services.GetRequiredService<OrchestrationChangeNotifier>().Start();

		// Determine whether to skip external service/MCP config loading.
		// Tests should not load the developer's local orchestra.services.json (which
		// may contain hooks that require authentication or bind to ports), and should
		// not load orchestra.mcp.json (which may start real MCP proxy processes).
		var hostEnv = services.GetService<IHostEnvironment>();
		var config = services.GetService<IConfiguration>();
		var lifetime = services.GetService<IHostApplicationLifetime>();
		var skipExternalServices = hostEnv?.IsEnvironment("Testing") == true
			|| string.Equals(config?["skip-services"], "true", StringComparison.OrdinalIgnoreCase);

		// Use the ApplicationStopping token so that Ctrl+C immediately cancels any
		// long-running hooks instead of waiting for the full timeout to expire.
		var shutdownToken = lifetime?.ApplicationStopping ?? CancellationToken.None;

		// Load both configurations up front. The lifecycle waits for service readiness
		// before validating MCP backends, since those services may host the MCP routes.
		ServiceEntry[] serviceEntries = [];
		Engine.Mcp[] globalMcps = [];

		// Global MCP DEFINITIONS feed orchestration parsing (registry.GlobalMcps / triggerManager.GlobalMcps):
		// an orchestration that references a global MCP fails to parse without them. They are cheap to
		// parse and carry no side effects, so load them whenever config is available — even for a
		// read-only management host that starts no external infrastructure. Only the reproducible
		// Testing / skip-services mode skips them.
		if (!skipExternalServices)
		{
			var mcpSidecar = OrchestraConfigLoader.ResolveSidecar(OrchestraConfigLoader.McpConfigFileName);
			if (mcpSidecar.ShadowedGlobalPath is not null)
				HostInitializationLog.GlobalSidecarShadowed(initLogger, OrchestraConfigLoader.McpConfigFileName, mcpSidecar.ShadowedGlobalPath, OrchestraConfigLoader.ResolveConfigPath()!);
			if (mcpSidecar.EffectivePath is not null)
			{
				globalMcps = OrchestrationParser.ParseMcpFile(mcpSidecar.EffectivePath);
			}
		}
		else
		{
			initLogger.LogInformation("Skipping external MCP config (orchestra.mcp.json) in test environment");
		}

		// Watcher library. Loaded before triggers are registered below so watcher triggers can
		// resolve library references. Mirrors skip-services: the Testing environment and the
		// skip-watchers configuration key leave the library empty (inline definitions still work,
		// which is what host tests exercise). A broken file is logged and treated as empty so the
		// host still starts; the affected triggers surface the problem as an Error status.
		var skipWatchers = hostEnv?.IsEnvironment("Testing") == true
			|| string.Equals(config?[WatcherServiceCollectionExtensions.SkipWatchersConfigurationKey], "true", StringComparison.OrdinalIgnoreCase);
		var watcherManager = services.GetService<WatcherManager>();
		if (watcherManager is not null)
		{
			if (skipWatchers)
			{
				HostInitializationLog.WatcherLibrarySkipped(initLogger, hostEnv?.IsEnvironment("Testing") == true ? "Testing environment" : "skip-watchers=true");
			}
			else
			{
				var watchersSidecar = OrchestraConfigLoader.ResolveSidecar(OrchestraConfigLoader.WatchersConfigFileName);
				if (watchersSidecar.ShadowedGlobalPath is not null)
					HostInitializationLog.GlobalSidecarShadowed(initLogger, OrchestraConfigLoader.WatchersConfigFileName, watchersSidecar.ShadowedGlobalPath, OrchestraConfigLoader.ResolveConfigPath()!);
				if (watchersSidecar.EffectivePath is not null)
				{
					try
					{
						watcherManager.LoadLibrary(watchersSidecar.EffectivePath);
					}
					catch (Exception ex) when (ex is WatcherValidationException or IOException or UnauthorizedAccessException or EnvironmentVariableExpansionException)
					{
						HostInitializationLog.WatcherLibraryLoadFailed(initLogger, watchersSidecar.EffectivePath, ex.Message, ex);
					}
				}
			}
		}

		// Starting external infrastructure — the processes in orchestra.services.json and the MCP proxy
		// connections — is the expensive, side-effecting part (it can take tens of seconds). A read-only
		// management host (StartExternalServices = false) skips it entirely; the definitions loaded above
		// are enough to parse and list orchestrations. The skip-services / Testing path keeps its prior
		// behavior (it still calls the lifecycle with empty arrays).
		if (options.StartExternalServices)
		{
			if (!skipExternalServices)
			{
				var servicesSidecar = OrchestraConfigLoader.ResolveSidecar(OrchestraConfigLoader.ServiceConfigFileName);
				if (servicesSidecar.ShadowedGlobalPath is not null)
					HostInitializationLog.GlobalSidecarShadowed(initLogger, OrchestraConfigLoader.ServiceConfigFileName, servicesSidecar.ShadowedGlobalPath, OrchestraConfigLoader.ResolveConfigPath()!);
				if (servicesSidecar.EffectivePath is not null)
				{
					serviceEntries = OrchestraConfigLoader.LoadServiceConfig(servicesSidecar.EffectivePath, initLogger) ?? [];
					initLogger.LogInformation("Loaded {Count} service(s) from {Path}", serviceEntries.Length, servicesSidecar.EffectivePath);
				}
			}
			else
			{
				initLogger.LogInformation("Skipping external service config (orchestra.services.json) in test environment");
			}

			await OrchestraInfrastructureLifecycle.InitializeAsync(
				serviceManager,
				mcpManager,
				serviceEntries,
				globalMcps,
				shutdownToken);
		}
		else
		{
			initLogger.LogInformation(
				"StartExternalServices=false: loaded {Count} global MCP definition(s) for parsing only; not starting services or MCP proxies",
				globalMcps.Length);
		}

		// Make global MCPs available to the registry for parsing orchestration files
		registry.GlobalMcps = globalMcps;
		triggerManager.GlobalMcps = globalMcps;

		// Load persisted orchestrations
		if (options.LoadPersistedOrchestrations)
		{
			registry.LoadFromDisk();
		}

		// Sync orchestrations and profiles from the configured scan directory
		var scanConfig = options.Scan;
		if (scanConfig is not null && Directory.Exists(scanConfig.Directory))
		{
			initLogger.LogInformation(
				"Scan config active: Directory={Directory}, Watch={Watch}, Recursive={Recursive}",
				scanConfig.Directory, scanConfig.Watch, scanConfig.Recursive);

			// Sync orchestrations from the orchestrations/ subdirectory
			var orchestrationsDir = Path.Combine(scanConfig.Directory, OrchestrationSyncService.OrchestrationsDirName);
			if (Directory.Exists(orchestrationsDir))
			{
				registry.SyncDirectory(orchestrationsDir, scanConfig.Recursive);
			}

			// Sync profiles from the profiles/ subdirectory
			var profileStore = services.GetRequiredService<ProfileStore>();
			var profilesDir = Path.Combine(scanConfig.Directory, OrchestrationSyncService.ProfilesDirName);
			if (Directory.Exists(profilesDir))
			{
				// Prime the in-memory profile dictionary BEFORE syncing the scan directory.
				// SyncDirectory uses Get(id) to decide between "update (preserve IsActive)" and
				// "new (force IsActive=false)" — without loading first, a previously-activated
				// scan-sourced profile would be treated as new on every startup and have its
				// activation state silently reset. ProfileManager.Initialize() will call
				// LoadAll() again after sync, which is fine (idempotent).
				profileStore.LoadAll();

				var syncResult = profileStore.SyncDirectory(profilesDir);
				initLogger.LogInformation(
					"Profile sync from {Directory}: {Added} added, {Updated} updated, {Removed} removed, {Unchanged} unchanged, {Failed} failed",
					profilesDir, syncResult.Added, syncResult.Updated, syncResult.Removed, syncResult.Unchanged, syncResult.Failed);
			}
			else
			{
				initLogger.LogDebug("No profiles/ subdirectory found in scan directory {Directory}", scanConfig.Directory);
			}
		}
		else if (scanConfig is not null)
		{
			initLogger.LogWarning("Scan directory does not exist: {Directory}", scanConfig.Directory);
		}
		else
		{
			initLogger.LogDebug("No scan config set. Profiles will not be auto-loaded from a workspace directory.");
		}

		// Register triggers for loaded orchestrations
		if (options.RegisterJsonTriggers)
		{
			foreach (var entry in registry.GetAll())
			{
				var trigger = entry.Orchestration.Trigger;
				var triggerId = entry.Id;

				// Check for a persisted enabled-state override (user disabled/enabled this JSON trigger previously)
				var enabledOverride = triggerManager.GetJsonTriggerEnabledOverride(triggerId);
				var effectiveEnabled = enabledOverride ?? trigger.Enabled;

				if (!effectiveEnabled && !trigger.Enabled)
					continue; // Disabled in JSON and no override — skip entirely

				// Register with the effective enabled state
				var effectiveTrigger = effectiveEnabled != trigger.Enabled
					? TriggerManager.CloneTriggerConfigWithEnabled(trigger, effectiveEnabled)
					: trigger;

				triggerManager.RegisterTrigger(
					entry.Path,
					effectiveTrigger,
					null,
					TriggerSource.Json,
					entry.Id,
					entry.Orchestration,
					entry.SourcePath);
			}
		}

		// Initialize profile manager: loads profiles, ensures default, computes initial active set
		profileManager.Initialize();

		// Subscribe TriggerManager to profile changes: enable/disable triggers based on active set
		profileManager.OnEffectiveActiveSetChanged += evt =>
		{
			foreach (var id in evt.ActivatedOrchestrationIds)
			{
				triggerManager.SetTriggerEnabled(id, true);
			}
			foreach (var id in evt.DeactivatedOrchestrationIds)
			{
				triggerManager.SetTriggerEnabled(id, false);
			}
		};

		// Subscribe the dashboard broadcaster to profile changes so the Portal receives a
		// real-time push when schedules activate/deactivate profiles (no polling needed).
		var dashboardBroadcaster = services.GetRequiredService<DashboardEventBroadcaster>();
		profileManager.OnEffectiveActiveSetChanged += evt =>
		{
			dashboardBroadcaster.BroadcastProfileActiveSetChanged(
				evt.ActivatedOrchestrationIds,
				evt.DeactivatedOrchestrationIds,
				evt.Trigger);
		};

		// Apply the initial effective active set to trigger states.
		// Orchestrations NOT in the active set should have their triggers disabled.
		var activeIds = profileManager.GetEffectiveActiveOrchestrationIds();
		foreach (var trigger in triggerManager.GetAllTriggers())
		{
			if (!activeIds.Contains(trigger.Id) && trigger.Config.Enabled)
			{
				triggerManager.SetTriggerEnabled(trigger.Id, false);
			}
		}

		if (options.AutoResumeCheckpointsOnStartup)
		{
			var checkpointStore = services.GetRequiredService<ICheckpointStore>();
			var runStoreForRecovery = services.GetRequiredService<FileSystemRunStore>();
			var pendingInputStore = services.GetRequiredService<IPendingInputStore>();

			// Step 1: clean up orphaned engine-tool waits. These cannot survive a host
			// restart (the agent session is volatile), so we delete the persisted record
			// and let the run fail-fast on resume — authors retry from the previous step's
			// checkpoint via the existing retry infrastructure.
			async Task CleanupOrphanedEngineToolWaitsAsync()
			{
				try
				{
					var pending = await pendingInputStore.ListAsync();
					// EngineTool / Elicitation / ExitPlanMode are all session-bound (held inside
					// the in-memory agent session) and cannot be re-attached across a restart.
					// Approval records survive (re-driven by checkpoint resume).
					foreach (var record in pending.Where(r => r.Kind != PendingInputKind.Approval))
					{
						initLogger.LogWarning(
							"Cleaning up orphaned engine-tool wait for orchestration {OrchestrationName}, run {RunId}, step {StepName}: agent session was lost across host restart",
							record.OrchestrationName, record.RunId, record.StepName);
						await pendingInputStore.DeleteAsync(record.OrchestrationName, record.RunId, record.StepName);
					}
				}
				catch (Exception ex)
				{
					initLogger.LogError(ex, "Failed to clean up orphaned engine-tool waits on startup");
				}
			}

			async Task ResumePersistedCheckpointsAsync()
			{
				try
				{
					var checkpoints = await checkpointStore.ListCheckpointsAsync();
					foreach (var checkpoint in checkpoints.OrderBy(c => c.StartedAt))
					{
						var existingRun = await runStoreForRecovery.GetRunAsync(checkpoint.OrchestrationName, checkpoint.RunId);
						if (existingRun is not null
							&& existingRun.Cancellation?.Kind != CancellationCauseKind.HostShutdown)
						{
							initLogger.LogDebug(
								"Skipping checkpoint auto-resume for orchestration {OrchestrationName}, run {RunId}: terminal run already exists",
								checkpoint.OrchestrationName,
								checkpoint.RunId);
							continue;
						}

						var entry = registry.GetAll().FirstOrDefault(e => string.Equals(
							e.Orchestration.Name,
							checkpoint.OrchestrationName,
							StringComparison.OrdinalIgnoreCase));
						if (entry is null)
						{
							initLogger.LogWarning(
								"Cannot auto-resume checkpoint for orchestration {OrchestrationName}, run {RunId}: orchestration is not registered",
								checkpoint.OrchestrationName,
								checkpoint.RunId);
							continue;
						}

						var executionId = await triggerManager.ResumeFromCheckpointAsync(entry, checkpoint);
						initLogger.LogInformation(
							"Auto-resumed checkpoint for orchestration {OrchestrationName}, run {RunId}, execution {ExecutionId}",
							checkpoint.OrchestrationName,
							checkpoint.RunId,
							executionId);
					}
				}
				catch (Exception ex)
				{
					initLogger.LogError(ex, "Failed to auto-resume persisted orchestration checkpoints");
				}
			}

			_ = Task.Run(async () =>
			{
				try
				{
					// Hosted startup hooks refresh app-owned definitions after the listener binds.
					// A resumed HTTP step must see that final address, rather than an old port
					// captured before a restart (or a server that is not listening yet).
					if (lifetime is not null)
					{
						var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
						using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
						await started.Task.WaitAsync(shutdownToken);
					}
					await CleanupOrphanedEngineToolWaitsAsync();
					await ResumePersistedCheckpointsAsync();
				}
				catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { }
			});
		}

		// Fire-and-forget preload of the run-history index so the first
		// /api/history request doesn't pay the cold-load penalty.
		var runStore = services.GetRequiredService<FileSystemRunStore>();
		_ = Task.Run(async () =>
		{
			try
			{
				await runStore.PreloadIndexAsync();

				// Then read run output into the search index for any runs that were already on
				// disk. This is a whole-store read and can take minutes on a large history from a
				// cold file cache, which is exactly why it runs behind the host instead of
				// delaying startup. Search covers progressively more of the history as it
				// proceeds, and resumes where it left off if the process restarts.
				await runStore.BackfillSearchContentAsync(shutdownToken);
			}
			catch (Exception ex)
			{
				var preloadLogger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServiceProviderExtensions));
				preloadLogger.LogError(ex, "Failed to preload run-history index");
			}
		});
	}

	/// <summary>
	/// Adds the host's rolling file log to the live logger factory. Done here, after the
	/// options singleton exists, rather than as a DI-registered <see cref="ILoggerProvider"/>:
	/// the options factory itself resolves <see cref="ILoggerFactory"/> (the config loader logs),
	/// so a provider that depended on the options would be a circular dependency.
	/// <see cref="ILoggerFactory.AddProvider"/> retrofits the new sink onto loggers that already
	/// exist, and the factory disposes the provider - draining its buffer - on shutdown.
	/// </summary>
	private static void AttachFileLogging(ILoggerFactory loggerFactory, OrchestrationHostOptions options, ILogger initLogger)
	{
		if (!options.FileLogging.Enabled)
			return;

		try
		{
			var provider = new Logging.FileLoggerProvider(options.FileLogging, options.DataPath);
			loggerFactory.AddProvider(provider);
			HostInitializationLog.FileLoggingEnabled(initLogger, provider.PathFor(DateTime.Now), options.FileLogging.MinimumLevel, options.FileLogging.RetainedFiles);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// An unwritable log directory must not take the host down; the console still works.
			HostInitializationLog.FileLoggingUnavailable(initLogger, options.FileLogging.ResolveDirectory(options.DataPath), ex);
		}
	}
}
