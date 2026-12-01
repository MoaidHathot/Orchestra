using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Engine;
using Orchestra.Engine.Serialization;
using Orchestra.Host.Extensions;
using Orchestra.ProcessHost;

namespace Orchestra.Host.Hosting;

/// <summary>
/// Loads Orchestra configuration from a JSON file on disk.
/// Resolution order:
///   1. Explicit path via ORCHESTRA_CONFIG_PATH environment variable
///   2. Project-local config found by walking up from the working directory
///      (<c>./orchestra.json</c>, then <c>./.orchestra/orchestra.json</c> at each level,
///      stopping at a repository root). This is what <c>orchestra init</c> scaffolds.
///   3. XDG_CONFIG_HOME/Orchestra/orchestra.json (all platforms, including Windows)
///   4. Platform-specific fallback:
///      - Windows: %APPDATA%/Orchestra/orchestra.json
///      - Linux/macOS: ~/.config/Orchestra/orchestra.json
///   5. If no file is found, returns defaults.
/// </summary>
public static class OrchestraConfigLoader
{
	/// <summary>
	/// The config file name within the Orchestra config directory.
	/// </summary>
	public const string ConfigFileName = "orchestra.json";

	/// <summary>
	/// The directory name under the config root.
	/// </summary>
	public const string ConfigDirectoryName = "Orchestra";

	/// <summary>
	/// The per-project directory name (holding schemas and, optionally, a project-local
	/// <c>orchestra.json</c>) that <c>orchestra init</c> scaffolds into a workspace.
	/// </summary>
	public const string ProjectDirectoryName = ".orchestra";

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = true,
		Converters =
		{
			new HookEventTypeJsonConverter(),
			new HookStepSelectionJsonConverter(),
			new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
			new ServiceEntryJsonConverter(),
		}
	};

	/// <summary>
	/// Resolves the configuration file path according to the resolution order.
	/// Returns null if no configuration file exists at any location.
	/// </summary>
	/// <param name="startDirectory">
	/// Directory the project-local walk-up starts from. Defaults to the process working
	/// directory; tests pass an explicit directory to stay hermetic.
	/// </param>
	public static string? ResolveConfigPath(string? startDirectory = null)
	{
		// 1. Explicit path via environment variable
		var envPath = Environment.GetEnvironmentVariable("ORCHESTRA_CONFIG_PATH");
		if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
			return envPath;

		// 2. Project-local config, discovered by walking up from the working directory.
		//    Deliberately ranked above the user-global locations so that `cd`-ing into a
		//    scaffolded workspace makes that workspace's settings win — the same contract
		//    as .editorconfig / global.json / Directory.Build.props.
		var projectPath = ResolveProjectConfigPath(startDirectory);
		if (projectPath is not null)
			return projectPath;

		// 3. XDG_CONFIG_HOME (works on all platforms, including Windows)
		var xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
		if (!string.IsNullOrWhiteSpace(xdgConfigHome))
		{
			var xdgPath = Path.Combine(xdgConfigHome, ConfigDirectoryName, ConfigFileName);
			if (File.Exists(xdgPath))
				return xdgPath;
		}

		// 4. Platform-specific fallback
		var fallbackPath = GetPlatformConfigPath();
		if (fallbackPath is not null && File.Exists(fallbackPath))
			return fallbackPath;

		return null;
	}

	/// <summary>
	/// Walks up from <paramref name="startDirectory"/> looking for a project-local
	/// <c>orchestra.json</c> — first directly in the directory, then under
	/// <c>.orchestra/</c>. The walk stops after inspecting a repository root (a directory
	/// containing <c>.git</c>), so a config belonging to an unrelated parent checkout is
	/// never picked up.
	/// </summary>
	/// <remarks>
	/// Returns null when no project-local config exists, which lets
	/// <see cref="ResolveConfigPath"/> fall through to the user-global locations.
	/// I/O errors while probing a directory are treated as "not here" rather than
	/// propagated: config discovery runs on nearly every CLI verb and must never throw.
	/// </remarks>
	public static string? ResolveProjectConfigPath(string? startDirectory = null)
	{
		DirectoryInfo? directory;
		try
		{
			directory = new DirectoryInfo(startDirectory ?? Directory.GetCurrentDirectory());
		}
		catch
		{
			return null;
		}

		for (; directory is not null && directory.Exists; directory = directory.Parent)
		{
			try
			{
				var direct = Path.Combine(directory.FullName, ConfigFileName);
				if (File.Exists(direct))
					return direct;

				var nested = Path.Combine(directory.FullName, ProjectDirectoryName, ConfigFileName);
				if (File.Exists(nested))
					return nested;

				// `.git` is a directory in a normal clone but a file in worktrees and
				// submodules — both mark a repository root, so both end the walk.
				var gitMarker = Path.Combine(directory.FullName, ".git");
				if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
					return null;
			}
			catch (UnauthorizedAccessException)
			{
				// Unreadable directory: keep walking toward the root.
			}
			catch (IOException)
			{
			}
		}

		return null;
	}

	/// <summary>
	/// Reports which configuration file (if any) wins for the current working directory and
	/// whether it actually parses, <em>without</em> applying it or mutating any options.
	/// </summary>
	/// <remarks>
	/// The normal load paths (<see cref="Load"/> / <see cref="LoadAndApply"/>) deliberately
	/// degrade to defaults when a config file is malformed, so a typo can silently change
	/// how the host behaves. This method exists so <c>orchestra doctor</c> can surface that
	/// state explicitly. It never throws — every failure is reported through
	/// <see cref="OrchestraConfigDiagnostic.Error"/>.
	/// </remarks>
	public static OrchestraConfigDiagnostic Describe(string? startDirectory = null)
	{
		var (path, source) = ResolveConfigPathWithSource(startDirectory);
		if (path is null)
			return new OrchestraConfigDiagnostic(null, OrchestraConfigSource.None, Parsed: true, Error: null);

		try
		{
			var json = File.ReadAllText(path);
			json = EnvironmentVariableExpander.Expand(json, path);
			var config = JsonSerializer.Deserialize<OrchestraConfigFile>(json, JsonOptions);
			return config is null
				? new OrchestraConfigDiagnostic(path, source, Parsed: false, Error: "File is empty or contains only 'null'.")
				: new OrchestraConfigDiagnostic(path, source, Parsed: true, Error: null);
		}
		catch (Exception ex)
		{
			return new OrchestraConfigDiagnostic(path, source, Parsed: false, Error: ex.Message);
		}
	}

	/// <summary>
	/// Same resolution order as <see cref="ResolveConfigPath"/>, but also reports which
	/// step produced the winning path so callers can explain the outcome to a human.
	/// </summary>
	private static (string? Path, OrchestraConfigSource Source) ResolveConfigPathWithSource(string? startDirectory)
	{
		var envPath = Environment.GetEnvironmentVariable("ORCHESTRA_CONFIG_PATH");
		if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
			return (envPath, OrchestraConfigSource.EnvironmentVariable);

		var projectPath = ResolveProjectConfigPath(startDirectory);
		if (projectPath is not null)
			return (projectPath, OrchestraConfigSource.Project);

		var xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
		if (!string.IsNullOrWhiteSpace(xdgConfigHome))
		{
			var xdgPath = Path.Combine(xdgConfigHome, ConfigDirectoryName, ConfigFileName);
			if (File.Exists(xdgPath))
				return (xdgPath, OrchestraConfigSource.XdgConfigHome);
		}

		var fallbackPath = GetPlatformConfigPath();
		if (fallbackPath is not null && File.Exists(fallbackPath))
			return (fallbackPath, OrchestraConfigSource.PlatformDefault);

		return (null, OrchestraConfigSource.None);
	}

	/// <summary>
	/// The global MCP configuration file name, co-located with orchestra.json.
	/// </summary>
	public const string McpConfigFileName = "orchestra.mcp.json";

	/// <summary>
	/// The global service configuration file name, co-located with orchestra.json.
	/// </summary>
	public const string ServiceConfigFileName = "orchestra.services.json";

	/// <summary>
	/// The watcher library file name, co-located with orchestra.json.
	/// </summary>
	public const string WatchersConfigFileName = "orchestra.watchers.json";

	/// <summary>
	/// The directory that holds the <c>orchestra.json</c> in effect (or would hold the default one
	/// when none exists). Every per-installation artifact that must sit beside the configuration -
	/// the <c>ProcessTracker</c> PID file and the watcher state directory - derives from this single
	/// helper so they can never disagree about which project they belong to.
	/// </summary>
	public static string ResolveConfigDirectory()
	{
		var configPath = ResolveConfigPath() ?? GetDefaultConfigPath();
		return Path.GetDirectoryName(Path.GetFullPath(configPath))!;
	}

	/// <summary>
	/// Resolves the path to the orchestra.watchers.json in effect (co-located with orchestra.json).
	/// Returns null if none exists.
	/// </summary>
	public static string? ResolveWatchersConfigPath()
	{
		return ResolveSidecar(WatchersConfigFileName).EffectivePath;
	}

	/// <summary>
	/// Resolves the path to the global orchestra.mcp.json file.
	/// It lives in the same directory as orchestra.json.
	/// Returns null if no orchestra.mcp.json exists.
	/// </summary>
	public static string? ResolveGlobalMcpPath()
	{
		return ResolveSidecar(McpConfigFileName).EffectivePath;
	}

	/// <summary>
	/// Resolves the path to the global orchestra.services.json file.
	/// It lives in the same directory as orchestra.json.
	/// Returns null if no orchestra.services.json exists.
	/// </summary>
	public static string? ResolveServiceConfigPath()
	{
		return ResolveSidecar(ServiceConfigFileName).EffectivePath;
	}

	/// <summary>
	/// Where a sidecar file (<see cref="McpConfigFileName"/>, <see cref="ServiceConfigFileName"/>)
	/// was found, plus the user-global copy that is deliberately <em>not</em> being used when a
	/// project configuration is in effect — so hosts can tell the user why their global MCPs or
	/// services are absent inside a scaffolded workspace.
	/// </summary>
	/// <param name="EffectivePath">The sidecar in effect, or null when none applies.</param>
	/// <param name="ShadowedGlobalPath">
	/// A user-global sidecar that exists but is ignored because a project-level (or
	/// <c>ORCHESTRA_CONFIG_PATH</c>) <c>orchestra.json</c> won discovery. Null otherwise.
	/// </param>
	public sealed record SidecarResolution(string? EffectivePath, string? ShadowedGlobalPath);

	/// <summary>
	/// Resolves a config file co-located with the <c>orchestra.json</c> that is in effect.
	/// </summary>
	/// <remarks>
	/// Sidecars follow the winning <c>orchestra.json</c> and nothing else: a scaffolded workspace
	/// is self-contained, and the user-global directory (<c>%APPDATA%\Orchestra</c> /
	/// <c>~/.config/Orchestra</c>) applies only when no <c>orchestra.json</c> was found at all.
	/// Falling back to the global directory <em>while</em> a project config is in effect used to
	/// start every globally configured service and MCP proxy inside every workspace — and a
	/// single <c>required</c> global service that failed to start would fail a
	/// <c>smoke-test</c> run that references no MCP whatsoever.
	/// </remarks>
	public static SidecarResolution ResolveSidecar(string fileName)
	{
		var configPath = ResolveConfigPath();
		var defaultDir = Path.GetDirectoryName(GetDefaultConfigPath())!;
		var globalSidecar = Path.Combine(defaultDir, fileName);
		var globalExists = File.Exists(globalSidecar);

		if (configPath is null)
		{
			// No orchestra.json anywhere: a lone global sidecar still applies.
			return new SidecarResolution(globalExists ? globalSidecar : null, ShadowedGlobalPath: null);
		}

		var dir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
		var colocated = Path.Combine(dir, fileName);
		var colocatedExists = File.Exists(colocated);

		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var isGlobalConfig = string.Equals(
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)),
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultDir)),
			comparison);

		return new SidecarResolution(
			colocatedExists ? colocated : null,
			ShadowedGlobalPath: !isGlobalConfig && !colocatedExists && globalExists ? globalSidecar : null);
	}

	/// <summary>
	/// Loads and deserializes the orchestra.services.json file into an array of <see cref="ServiceEntry"/>.
	/// Returns null if the file cannot be parsed.
	/// </summary>
	/// <remarks>
	/// <c>${VAR}</c> and <c>"env:VAR"</c> references inside the JSON are expanded
	/// against the process environment before deserialization. Missing variables
	/// surface as load-time errors rather than silently leaking literal
	/// <c>${VAR}</c> strings into the spawned process command lines.
	/// </remarks>
	public static ServiceEntry[]? LoadServiceConfig(string path, ILogger? logger = null)
	{
		logger ??= NullLogger.Instance;

		try
		{
			var json = File.ReadAllText(path);
			json = EnvironmentVariableExpander.Expand(json, path);
			var config = JsonSerializer.Deserialize<ServiceConfigFile>(json, JsonOptions);

			// Apply the file-level default readiness timeout to any process service that does
			// not set its own. This keeps the readiness timeout configurable (orchestra.services.json)
			// rather than hardcoded, while still letting a service override it.
			if (config?.DefaultReadinessTimeoutSeconds is { } defaultReadinessTimeout)
			{
				foreach (var entry in config.Services ?? [])
				{
					if (entry is ProcessService { Readiness: { TimeoutSeconds: null } readiness })
					{
						readiness.TimeoutSeconds = defaultReadinessTimeout;
					}
				}
			}

			return config?.Services;
		}
		catch (EnvironmentVariableExpansionException ex)
		{
			// A missing env var is a configuration error, not a transient I/O
			// problem — log at Error so it shows up in CI/operator triage and
			// rethrow so the caller can decide whether to fail fast.
			logger.LogError(ex, "Service configuration {ConfigPath} references unset environment variable '{VariableName}'.", path, ex.VariableName);
			throw;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Failed to load service configuration from {ConfigPath}.", path);
			return null;
		}
	}

	/// <summary>
	/// Gets the default config file path for the current platform.
	/// This is where the config file would be created if one doesn't exist.
	/// </summary>
	public static string GetDefaultConfigPath()
	{
		// Prefer XDG_CONFIG_HOME if set
		var xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
		if (!string.IsNullOrWhiteSpace(xdgConfigHome))
			return Path.Combine(xdgConfigHome, ConfigDirectoryName, ConfigFileName);

		return GetPlatformConfigPath()
			?? Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
				ConfigDirectoryName,
				ConfigFileName);
	}

	/// <summary>
	/// Loads the configuration file and returns the deserialized config, or null if no file exists
	/// or it cannot be parsed. Useful for consumers that need to read config values (such as LogLevel)
	/// before calling <see cref="LoadAndApply"/>.
	/// </summary>
	/// <remarks>
	/// <c>${VAR}</c> and <c>"env:VAR"</c> references inside the JSON are expanded
	/// against the process environment before deserialization. Missing variables
	/// throw <see cref="EnvironmentVariableExpansionException"/>.
	/// </remarks>
	public static OrchestraConfigFile? Load(ILogger? logger = null)
	{
		logger ??= NullLogger.Instance;

		var configPath = ResolveConfigPath();
		if (configPath is null)
		{
			logger.LogDebug("No Orchestra configuration file found.");
			return null;
		}

		try
		{
			return ReadConfigFile(configPath);
		}
		catch (EnvironmentVariableExpansionException ex)
		{
			logger.LogError(ex, "Orchestra configuration {ConfigPath} references unset environment variable '{VariableName}'.", configPath, ex.VariableName);
			throw;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Failed to load Orchestra configuration from {ConfigPath}.", configPath);
			return null;
		}
	}

	/// <summary>Strictly read the selected configuration without changing process-wide discovery or starting services.</summary>
	public static OrchestraConfigFile ReadConfigFile(string path) =>
		JsonSerializer.Deserialize<OrchestraConfigFile>(EnvironmentVariableExpander.Expand(File.ReadAllText(path), path), JsonOptions)
		?? throw new JsonException($"Empty Orchestra configuration: {path}");

	/// <summary>
	/// Resolves the effective <c>dataPath</c> configured in the discovered <c>orchestra.json</c>,
	/// applying the same relative-to-config-directory resolution as <see cref="ApplyConfig"/>.
	/// Returns null when no config file is found or it sets no <c>dataPath</c> (so the caller should
	/// fall back to the host default). Useful for lightweight tools (e.g. the CLI's management verbs)
	/// that need to read/write the same data path as the host <em>without</em> loading the rest of
	/// orchestra.json (scan/services/MCP), which can be expensive and has side effects.
	/// </summary>
	public static string? ResolveConfiguredDataPath(ILogger? logger = null)
	{
		var configPath = ResolveConfigPath();
		if (configPath is null)
			return null;

		var config = Load(logger);
		if (config?.DataPath is not { } dataPath)
			return null;

		var configDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath));
		return ResolvePath(dataPath, configDirectory);
	}

	/// <summary>
	/// Resolves the effective <c>scan.directory</c> configured in the discovered
	/// <c>orchestra.json</c>, applying the same relative-to-config-directory resolution as
	/// <see cref="ApplyConfig"/>. Returns null when no config file is found, no <c>scan</c>
	/// block is set, or the directory does not exist.
	/// </summary>
	/// <remarks>
	/// Counterpart to <see cref="ResolveConfiguredDataPath"/>, and used for the same reason: the
	/// CLI's management verbs spawn a deliberately inert host with <c>NoConfig</c> so they never
	/// pay for starting <c>orchestra.services.json</c> processes or MCP proxies. They still need
	/// the workspace's orchestrations to be registered, though, otherwise <c>orchestra list</c>
	/// and <c>orchestra run &lt;name&gt;</c> come up empty inside a scaffolded project. Injecting
	/// just this one value keeps the fast path fast while honouring the project's scan config.
	/// </remarks>
	public static string? ResolveConfiguredScanDirectory(ILogger? logger = null)
	{
		var configPath = ResolveConfigPath();
		if (configPath is null)
			return null;

		var config = Load(logger);
		if (config?.Scan?.Directory is not { } directory)
			return null;

		var configDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath));
		var resolved = ResolvePath(directory, configDirectory);
		return Directory.Exists(resolved) ? resolved : null;
	}

	/// <summary>
	/// Loads configuration from the resolved config file path and applies it to the options.
	/// Values in the config file are applied first, then the programmatic configure action
	/// runs on top (allowing overrides).
	/// </summary>
	/// <remarks>
	/// <c>${VAR}</c> and <c>"env:VAR"</c> references inside the JSON are expanded
	/// against the process environment before deserialization. Missing variables
	/// throw <see cref="EnvironmentVariableExpansionException"/> so the host fails
	/// fast at startup rather than continuing with partial configuration.
	/// </remarks>
	public static void LoadAndApply(OrchestrationHostOptions options, ILogger? logger = null)
	{
		logger ??= NullLogger.Instance;

		var configPath = ResolveConfigPath();
		if (configPath is null)
		{
			logger.LogDebug("No Orchestra configuration file found. Using defaults.");
			return;
		}

		logger.LogInformation("Loading Orchestra configuration from {ConfigPath}", configPath);

		try
		{
			var json = File.ReadAllText(configPath);
			json = EnvironmentVariableExpander.Expand(json, configPath);
			var config = JsonSerializer.Deserialize<OrchestraConfigFile>(json, JsonOptions);
			if (config is null)
			{
				logger.LogWarning("Configuration file at {ConfigPath} was empty or invalid. Using defaults.", configPath);
				return;
			}

			var configDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath));
			ApplyConfig(options, config, configDirectory, logger);
			logger.LogInformation("Orchestra configuration loaded successfully from {ConfigPath}", configPath);
		}
		catch (EnvironmentVariableExpansionException ex)
		{
			logger.LogError(ex, "Orchestra configuration {ConfigPath} references unset environment variable '{VariableName}'.", configPath, ex.VariableName);
			throw;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Failed to load Orchestra configuration from {ConfigPath}. Using defaults.", configPath);
		}
	}

	/// <summary>
	/// Applies a deserialized config file to the options.
	/// Only non-null values in the config file override the defaults.
	/// Relative paths for <c>dataPath</c> and <c>orchestrationsScan.directory</c>
	/// are resolved against the config file's directory.
	/// </summary>
	internal static void ApplyConfig(OrchestrationHostOptions options, OrchestraConfigFile config, string? configDirectory = null, ILogger? logger = null)
	{
		if (config.DataPath is not null)
			options.DataPath = ResolvePath(config.DataPath, configDirectory);

		if (config.HostBaseUrl is not null)
			options.HostBaseUrl = config.HostBaseUrl;

		if (config.Scan is not null)
		{
			// `directory` is what makes a scan block meaningful: ScanConfig requires it, and
			// without one there is nothing for watch/recursive to apply to. Previously a block
			// with only watch/recursive was dropped in complete silence, so an operator who
			// omitted `directory` saw no scanning and no explanation. Honour the flags when a
			// directory already exists (e.g. injected by the CLI), and otherwise say so.
			if (config.Scan.Directory is not null)
			{
				var resolvedDirectory = ResolvePath(config.Scan.Directory, configDirectory);
				options.Scan ??= new ScanConfig { Directory = resolvedDirectory };
				options.Scan.Directory = resolvedDirectory;
			}

			if (options.Scan is not null)
			{
				if (config.Scan.Watch.HasValue)
					options.Scan.Watch = config.Scan.Watch.Value;

				if (config.Scan.Recursive.HasValue)
					options.Scan.Recursive = config.Scan.Recursive.Value;
			}
			else if (config.Scan.Watch.HasValue || config.Scan.Recursive.HasValue)
			{
				logger?.LogWarning(
					"orchestra.json defines a 'scan' block with watch/recursive but no 'directory', so no workspace will be scanned. Set scan.directory to the workspace root (the folder containing 'orchestrations/').");
			}
		}

		if (config.ShutdownTimeoutSeconds.HasValue)
			options.ShutdownTimeoutSeconds = config.ShutdownTimeoutSeconds.Value;

		if (config.AutoResumeCheckpointsOnStartup.HasValue)
			options.AutoResumeCheckpointsOnStartup = config.AutoResumeCheckpointsOnStartup.Value;

		if (config.EnableScheduler.HasValue)
			options.EnableScheduler = config.EnableScheduler.Value;

		if (config.LogLevel is not null)
			options.LogLevel = config.LogLevel;

		// The file sink follows the host's logLevel unless logging.file.level says otherwise, so
		// a single `logLevel: Debug` turns up in the file as well as the console.
		if (Enum.TryParse<LogLevel>(config.LogLevel, ignoreCase: true, out var hostLevel))
			options.FileLogging.MinimumLevel = hostLevel;

		if (config.Logging?.File is { } fileLogging)
		{
			if (fileLogging.Enabled.HasValue)
				options.FileLogging.Enabled = fileLogging.Enabled.Value;

			if (!string.IsNullOrWhiteSpace(fileLogging.Directory))
				options.FileLogging.Directory = ResolvePath(fileLogging.Directory, configDirectory);

			if (fileLogging.Level is not null)
			{
				if (Enum.TryParse<LogLevel>(fileLogging.Level, ignoreCase: true, out var fileLevel))
					options.FileLogging.MinimumLevel = fileLevel;
				else
					HostInitializationLog.InvalidFileLogLevel(logger ?? NullLogger.Instance, fileLogging.Level);
			}

			if (fileLogging.RetainedFiles is { } retained)
			{
				if (retained < 1)
					HostInitializationLog.InvalidFileLogRetention(logger ?? NullLogger.Instance, retained);
				else
					options.FileLogging.RetainedFiles = retained;
			}
		}

		if (config.Retention is not null)
		{
			if (config.Retention.MaxRunsPerOrchestration.HasValue)
				options.Retention.MaxRunsPerOrchestration = config.Retention.MaxRunsPerOrchestration.Value;

			if (config.Retention.MaxRunAgeDays.HasValue)
				options.Retention.MaxRunAgeDays = config.Retention.MaxRunAgeDays.Value;
		}

		if (config.Polling is not null)
		{
			if (config.Polling.ActiveExecutionsMs.HasValue)
				options.Polling.ActiveExecutionsMs = config.Polling.ActiveExecutionsMs.Value;

			if (config.Polling.OrchestrationsMs.HasValue)
				options.Polling.OrchestrationsMs = config.Polling.OrchestrationsMs.Value;

			if (config.Polling.HistoryMs.HasValue)
				options.Polling.HistoryMs = config.Polling.HistoryMs.Value;

			if (config.Polling.ServerStatusMs.HasValue)
				options.Polling.ServerStatusMs = config.Polling.ServerStatusMs.Value;
		}

		if (config.DefaultModel is not null)
			options.DefaultModel = config.DefaultModel;

		if (config.DefaultReasoningLevel is not null)
			options.DefaultReasoningLevel = config.DefaultReasoningLevel;

		if (config.DefaultMaxConcurrency is { } defaultMaxConcurrency)
		{
			// A zero cap would deadlock every run. The loader's contract is warn-and-continue
			// (only env-var expansion is fatal), so ignore the value rather than throw: a throw
			// here would be swallowed by LoadAndApply and abandon every setting below this line.
			if (defaultMaxConcurrency <= 0)
				HostInitializationLog.InvalidDefaultMaxConcurrency(logger ?? NullLogger.Instance, defaultMaxConcurrency);
			else
				options.DefaultMaxConcurrency = defaultMaxConcurrency;
		}

		if (config.AgentPool is not null)
		{
			if (config.AgentPool.MinInstances.HasValue)
				options.AgentPool.MinInstances = config.AgentPool.MinInstances.Value;

			if (config.AgentPool.MaxInstances.HasValue)
				options.AgentPool.MaxInstances = config.AgentPool.MaxInstances.Value;

			if (config.AgentPool.MaxSessionsPerInstance.HasValue)
				options.AgentPool.MaxSessionsPerInstance = config.AgentPool.MaxSessionsPerInstance.Value;

			if (config.AgentPool.IdleTimeoutSeconds.HasValue)
				options.AgentPool.IdleTimeoutSeconds = config.AgentPool.IdleTimeoutSeconds.Value;
		}

		if (config.Copilot?.Swap is { } swapConfig)
		{
			if (swapConfig.BudgetPerStep.HasValue)
				options.Copilot.Swap.BudgetPerStep = swapConfig.BudgetPerStep.Value;

			if (swapConfig.ResumeOnSwap.HasValue)
				options.Copilot.Swap.ResumeOnSwap = swapConfig.ResumeOnSwap.Value;

			if (swapConfig.ResumeAlreadyInUseWaitSeconds.HasValue)
				options.Copilot.Swap.ResumeAlreadyInUseWaitSeconds = swapConfig.ResumeAlreadyInUseWaitSeconds.Value;

			if (swapConfig.ResumeAlreadyInUsePollIntervalMs.HasValue)
				options.Copilot.Swap.ResumeAlreadyInUsePollIntervalMs = swapConfig.ResumeAlreadyInUsePollIntervalMs.Value;
		}

		if (config.Copilot is { } copilotConfig)
		{
			if (copilotConfig.EnableConfigDiscovery.HasValue)
				options.Copilot.EnableConfigDiscovery = copilotConfig.EnableConfigDiscovery.Value;
			if (copilotConfig.EnableOnDemandInstructionDiscovery.HasValue)
				options.Copilot.EnableOnDemandInstructionDiscovery = copilotConfig.EnableOnDemandInstructionDiscovery.Value;

			if (!string.IsNullOrWhiteSpace(copilotConfig.GitHubToken))
				options.Copilot.GitHubToken = copilotConfig.GitHubToken;

			if (copilotConfig.UseLoggedInUser.HasValue)
				options.Copilot.UseLoggedInUser = copilotConfig.UseLoggedInUser.Value;

			if (copilotConfig.McpStartupTimeoutSeconds.HasValue)
				options.Copilot.McpStartupTimeoutSeconds = copilotConfig.McpStartupTimeoutSeconds.Value;
		}

		// Default agent provider (top-level "provider" or "defaultProvider").
		var providerDefault = config.Provider ?? config.DefaultProvider;
		if (!string.IsNullOrWhiteSpace(providerDefault))
			options.Provider = providerDefault.Trim();

		if (config.OpenCode is { } openCodeConfig)
		{
			if (!string.IsNullOrWhiteSpace(openCodeConfig.CliPath))
				options.OpenCode.CliPath = openCodeConfig.CliPath;
			if (!string.IsNullOrWhiteSpace(openCodeConfig.Hostname))
				options.OpenCode.Hostname = openCodeConfig.Hostname;
			if (!string.IsNullOrWhiteSpace(openCodeConfig.ServerPassword))
				options.OpenCode.ServerPassword = openCodeConfig.ServerPassword;
			if (!string.IsNullOrWhiteSpace(openCodeConfig.ServerUsername))
				options.OpenCode.ServerUsername = openCodeConfig.ServerUsername;
			if (!string.IsNullOrWhiteSpace(openCodeConfig.FallbackProvider))
				options.OpenCode.FallbackProvider = openCodeConfig.FallbackProvider;
			if (openCodeConfig.StartupTimeoutSeconds.HasValue)
				options.OpenCode.StartupTimeoutSeconds = openCodeConfig.StartupTimeoutSeconds.Value;
			if (openCodeConfig.EngineToolBridgeEnabled.HasValue)
				options.OpenCode.EngineToolBridgeEnabled = openCodeConfig.EngineToolBridgeEnabled.Value;
			if (openCodeConfig.SwapBudgetPerStep.HasValue)
				options.OpenCode.SwapBudgetPerStep = openCodeConfig.SwapBudgetPerStep.Value;
			if (openCodeConfig.ResumeOnSwapEnabled.HasValue)
				options.OpenCode.ResumeOnSwapEnabled = openCodeConfig.ResumeOnSwapEnabled.Value;
		}

		if (config.Hooks is { Length: > 0 })
		{
			HookDefinitionResolver.ApplyBaseDirectory(config.Hooks, configDirectory);
			options.Hooks = config.Hooks;
		}

		if (config.Sse is not null)
		{
			if (config.Sse.MaxAccumulatedEvents.HasValue)
				options.Sse.MaxAccumulatedEvents = config.Sse.MaxAccumulatedEvents.Value;

			if (config.Sse.MaxChannelCapacity.HasValue)
				options.Sse.MaxChannelCapacity = config.Sse.MaxChannelCapacity.Value;

			if (config.Sse.MaxSubscribers.HasValue)
				options.Sse.MaxSubscribers = config.Sse.MaxSubscribers.Value;

			if (config.Sse.HeartbeatIntervalSeconds.HasValue && config.Sse.HeartbeatIntervalSeconds.Value > 0)
				options.Sse.HeartbeatInterval = TimeSpan.FromSeconds(config.Sse.HeartbeatIntervalSeconds.Value);
		}
	}

	/// <summary>
	/// Resolves a path from the config file. If the path is relative and a config directory
	/// is known, it is resolved against the config file's directory. Otherwise, it is returned as-is
	/// (which means it will resolve against the process working directory at point of use).
	/// </summary>
	private static string ResolvePath(string path, string? configDirectory)
	{
		if (configDirectory is not null && !Path.IsPathRooted(path))
			return Path.GetFullPath(Path.Combine(configDirectory, path));

		return path;
	}

	private static string? GetPlatformConfigPath()
	{
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
			if (!string.IsNullOrEmpty(appData))
				return Path.Combine(appData, ConfigDirectoryName, ConfigFileName);
		}
		else
		{
			// Linux and macOS: ~/.config/Orchestra/orchestra.json
			var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			if (!string.IsNullOrEmpty(home))
				return Path.Combine(home, ".config", ConfigDirectoryName, ConfigFileName);
		}

		return null;
	}
}

/// <summary>
/// Which step of the configuration resolution order produced the winning file.
/// </summary>
public enum OrchestraConfigSource
{
	/// <summary>No configuration file was found; built-in defaults apply.</summary>
	None,

	/// <summary>An explicit path supplied via <c>ORCHESTRA_CONFIG_PATH</c>.</summary>
	EnvironmentVariable,

	/// <summary>A project-local file found by walking up from the working directory.</summary>
	Project,

	/// <summary><c>$XDG_CONFIG_HOME/Orchestra/orchestra.json</c>.</summary>
	XdgConfigHome,

	/// <summary>The per-user platform default (<c>%APPDATA%</c> or <c>~/.config</c>).</summary>
	PlatformDefault,
}

/// <summary>
/// The outcome of configuration discovery: which file won, how it was found, and whether
/// it parses. Produced by <see cref="OrchestraConfigLoader.Describe"/> for diagnostics.
/// </summary>
/// <param name="Path">Absolute path of the winning file, or null when none was found.</param>
/// <param name="Source">Which resolution step produced <paramref name="Path"/>.</param>
/// <param name="Parsed">
/// False when a file was found but could not be read, expanded, or deserialized — the case
/// where the host silently falls back to defaults.
/// </param>
/// <param name="Error">Human-readable failure reason when <paramref name="Parsed"/> is false.</param>
public sealed record OrchestraConfigDiagnostic(
	string? Path,
	OrchestraConfigSource Source,
	bool Parsed,
	string? Error);

/// <summary>
/// Represents the on-disk orchestra.json configuration file structure.
/// All fields are nullable — only non-null values override defaults.
/// </summary>
public class OrchestraConfigFile
{
	/// <summary>
	/// URL binding configuration for the ASP.NET host.
	/// Example: "http://127.0.0.1:5200" or multiple URLs separated by semicolons.
	/// </summary>
	public string? Urls { get; set; }

	/// <summary>
	/// Root data path for runs, triggers, registry, etc.
	/// </summary>
	public string? DataPath { get; set; }

	/// <summary>
	/// Base URL for the Orchestra web UI.
	/// </summary>
	public string? HostBaseUrl { get; set; }

	/// <summary>
	/// Configuration for automatic directory scanning and watching.
	/// </summary>
	public ScanConfigFile? Scan { get; set; }

	/// <summary>
	/// Retention policy for automatic cleanup of old run records.
	/// </summary>
	public RetentionPolicyConfig? Retention { get; set; }

	/// <summary>
	/// Maximum time in seconds to wait for in-flight tasks during graceful shutdown.
	/// </summary>
	public int? ShutdownTimeoutSeconds { get; set; }

	/// <summary>
	/// Whether to automatically resume persisted orchestration checkpoints on startup.
	/// </summary>
	public bool? AutoResumeCheckpointsOnStartup { get; set; }

	/// <summary>
	/// Whether the background scheduling loops run (trigger scheduler + profile schedules).
	/// Set to <c>false</c> for an API-only server that never auto-fires anything.
	/// </summary>
	public bool? EnableScheduler { get; set; }

	/// <summary>
	/// Default minimum log level for the host (console and file). Values: Trace, Debug,
	/// Information, Warning, Error, Critical.
	/// </summary>
	public string? LogLevel { get; set; }

	/// <summary>
	/// Host log output settings. Only the file sink is configurable today; see
	/// <see cref="LoggingConfigFile"/>.
	/// </summary>
	public LoggingConfigFile? Logging { get; set; }

	/// <summary>
	/// OpenTelemetry export. Omit to export nothing (the engine's instrumentation is then a
	/// no-op); the standard <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> variable also turns it on.
	/// </summary>
	public TelemetryConfigFile? Telemetry { get; set; }

	/// <summary>
	/// Polling intervals for the web UI, in milliseconds.
	/// </summary>
	public PollingConfig? Polling { get; set; }

	/// <summary>
	/// Default AI model for Prompt steps that resolve no model from the step or the
	/// orchestration, and for internal LLM calls (e.g., trigger input handlers).
	/// </summary>
	public string? DefaultModel { get; set; }

	/// <summary>
	/// Default reasoning effort (<c>low</c> / <c>medium</c> / <c>high</c> / <c>xhigh</c> /
	/// <c>max</c>) for Prompt steps that set no <c>reasoningLevel</c> and belong to an
	/// orchestration with no <c>defaultReasoningLevel</c>.
	/// </summary>
	public ReasoningLevel? DefaultReasoningLevel { get; set; }

	/// <summary>
	/// Default cap on concurrently executing steps within one run, for orchestrations that set
	/// no <c>maxConcurrency</c>. Positive integer; omit for unbounded.
	/// </summary>
	public int? DefaultMaxConcurrency { get; set; }

	/// <summary>
	/// Default agent worker pool settings for orchestration runs.
	/// </summary>
	public AgentPoolConfig? AgentPool { get; set; }

	/// <summary>
	/// Copilot-provider-specific runtime settings (swap budget, session-resume policy).
	/// See <see cref="CopilotProviderOptions"/> for the schema. Leaving this null uses
	/// the built-in defaults defined in <c>CopilotAgentPoolOptions</c>.
	/// </summary>
	public CopilotProviderConfig? Copilot { get; set; }

	/// <summary>
	/// OpenCode-provider-specific runtime settings. See <see cref="OpenCodeProviderOptions"/>
	/// for the schema. Leaving this null uses the built-in defaults.
	/// </summary>
	public OpenCodeProviderConfig? OpenCode { get; set; }

	/// <summary>
	/// Default agent provider name (e.g. <c>"copilot"</c> or <c>"opencode"</c>) applied to
	/// orchestrations/steps that do not declare their own provider.
	/// </summary>
	public string? Provider { get; set; }

	/// <summary>Alias for <see cref="Provider"/>.</summary>
	public string? DefaultProvider { get; set; }

	/// <summary>
	/// MCP server endpoint configuration.
	/// </summary>
	public McpServerConfig? McpServer { get; set; }

	/// <summary>
	/// Global hooks applied to all orchestrations executed by the host.
	/// </summary>
	public HookDefinition[]? Hooks { get; set; }

	/// <summary>
	/// SSE event-streaming pipeline configuration (replay buffer / channel / subscriber caps).
	/// </summary>
	public SseConfig? Sse { get; set; }
}

/// <summary>
/// Polling interval configuration section of the config file.
/// All values are in milliseconds. Null means use the default.
/// </summary>
public class PollingConfig
{
	/// <summary>
	/// How often to poll for active execution updates. Default: 1000ms.
	/// </summary>
	public int? ActiveExecutionsMs { get; set; }

	/// <summary>
	/// How often to poll the orchestrations list. Default: 5000ms.
	/// </summary>
	public int? OrchestrationsMs { get; set; }

	/// <summary>
	/// How often to poll execution history. Default: 5000ms.
	/// </summary>
	public int? HistoryMs { get; set; }

	/// <summary>
	/// How often to poll server status. Default: 5000ms.
	/// </summary>
	public int? ServerStatusMs { get; set; }
}

/// <summary>
/// Retention policy section of the config file.
/// </summary>
public class RetentionPolicyConfig
{
	/// <summary>
	/// Maximum number of runs to keep per orchestration.
	/// 0 or null means no limit (keep forever).
	/// </summary>
	public int? MaxRunsPerOrchestration { get; set; }

	/// <summary>
	/// Maximum age of runs in days.
	/// 0 or null means no age limit (keep forever).
	/// </summary>
	public int? MaxRunAgeDays { get; set; }
}

/// <summary>
/// <c>logging</c> section of the config file.
/// </summary>
public class LoggingConfigFile
{
	/// <summary>The host's rolling log file. Omit for the defaults (on, <c>{dataPath}/logs</c>).</summary>
	public FileLoggingConfigFile? File { get; set; }
}

/// <summary>
/// <c>logging.file</c> section of the config file. All fields are nullable — only non-null
/// values override <see cref="Logging.FileLoggingOptions"/> defaults.
/// </summary>
public class FileLoggingConfigFile
{
	/// <summary>Set <c>false</c> to write no log file at all.</summary>
	public bool? Enabled { get; set; }

	/// <summary>Directory for the daily files; relative paths resolve against the config file. Default <c>{dataPath}/logs</c>.</summary>
	public string? Directory { get; set; }

	/// <summary>Minimum level written to the file. Default: the host's <c>logLevel</c>, else Information.</summary>
	public string? Level { get; set; }

	/// <summary>How many daily files to keep. Default 14.</summary>
	public int? RetainedFiles { get; set; }
}

/// <summary>
/// <c>telemetry</c> section of the config file. All fields are nullable; the OTEL_* environment
/// variables fill in whatever is omitted (see <see cref="Extensions.TelemetryOptions.Resolve"/>).
/// </summary>
public class TelemetryConfigFile
{
	/// <summary>Force export on/off. Default: on when an endpoint is known, else off.</summary>
	public bool? Enabled { get; set; }

	/// <summary>OTLP collector endpoint, e.g. <c>http://localhost:4317</c>.</summary>
	public string? OtlpEndpoint { get; set; }

	/// <summary><c>grpc</c> (default) or <c>http/protobuf</c>.</summary>
	public string? OtlpProtocol { get; set; }

	/// <summary><c>service.name</c> resource attribute. Default <c>orchestra</c>.</summary>
	public string? ServiceName { get; set; }

	/// <summary>Export spans. Default true.</summary>
	public bool? Traces { get; set; }

	/// <summary>Export metrics. Default true.</summary>
	public bool? Metrics { get; set; }
}

/// <summary>
/// SSE pipeline configuration section of the config file. All fields are nullable —
/// only non-null values override defaults in <see cref="SseOptions"/>.
/// </summary>
public class SseConfig
{
	/// <summary>
	/// Maximum events kept in the per-execution circular replay buffer.
	/// </summary>
	public int? MaxAccumulatedEvents { get; set; }

	/// <summary>
	/// Maximum events buffered per attached subscriber's outbound channel.
	/// </summary>
	public int? MaxChannelCapacity { get; set; }

	/// <summary>
	/// Maximum number of concurrent SSE subscribers per execution.
	/// </summary>
	public int? MaxSubscribers { get; set; }

	/// <summary>
	/// Heartbeat interval (seconds) for keepalive frames on active SSE streams.
	/// </summary>
	public int? HeartbeatIntervalSeconds { get; set; }
}

/// <summary>
/// MCP server configuration section of the config file.
/// </summary>
public class McpServerConfig
{
	/// <summary>
	/// Whether the data-plane MCP server is enabled.
	/// Default: true.
	/// </summary>
	public bool? DataPlaneEnabled { get; set; }

	/// <summary>
	/// Route path for the data-plane MCP endpoint.
	/// Default: "/mcp/data".
	/// </summary>
	public string? DataPlaneRoute { get; set; }

	/// <summary>
	/// Whether the control-plane MCP server is enabled.
	/// Default: false.
	/// </summary>
	public bool? ControlPlaneEnabled { get; set; }

	/// <summary>
	/// Route path for the control-plane MCP endpoint.
	/// Default: "/mcp/control".
	/// </summary>
	public string? ControlPlaneRoute { get; set; }

	/// <summary>
	/// Maximum nesting depth for orchestration-to-orchestration invocations.
	/// 0 = top-level only (no nesting). Default: 5.
	/// </summary>
	public int? MaxNestingDepth { get; set; }

	/// <summary>
	/// Default timeout (seconds) applied to MCP tool calls that target Orchestra's
	/// own data-plane MCP endpoint when the orchestration's <c>mcps[]</c> entry does
	/// not specify a <c>timeoutSeconds</c>. Use this to raise the cap above the
	/// Copilot SDK's ~3-minute default for long-running <c>invoke_orchestration</c>
	/// calls in sync mode. Default: 1800 (30 minutes). Set to 0 or negative to disable.
	/// </summary>
	public int? DefaultOrchestraInvokeTimeoutSeconds { get; set; }

	/// <summary>
	/// Catch-all default transport timeout (seconds) applied to MCP tool calls for
	/// servers that are NOT the Orchestra data plane, when the orchestration's
	/// <c>mcps[]</c> entry does not specify a <c>timeoutSeconds</c>. <c>null</c> /
	/// missing leaves the Copilot SDK's built-in ~3-minute default in place;
	/// <c>0</c> applies an effectively-infinite transport timeout; a positive number
	/// applies that many seconds. Per-<c>mcps[]</c> overrides always win.
	/// </summary>
	public int? DefaultMcpToolCallTimeoutSeconds { get; set; }

	/// <summary>
	/// Default value for the <c>timeoutSeconds</c> argument of the
	/// <c>invoke_orchestration</c> MCP tool when the LLM caller doesn't supply one,
	/// in sync mode. Default: 300 seconds (5 minutes).
	/// </summary>
	public int? DefaultInvokeOrchestrationSyncTimeoutSeconds { get; set; }

	/// <summary>
	/// Per-backend budget for startup connection and tool discovery. A failure aborts
	/// host startup. Maps to <see cref="McpServerOptions.BackendStartupTimeoutSeconds"/>.
	/// Default: 60 seconds. Values less than 1 are clamped to 1.
	/// </summary>
	public int? BackendStartupTimeoutSeconds { get; set; }

	/// <summary>
	/// Per-server timeout (seconds) applied by <c>McpManager.GetGlobalMcpToolCountsAsync</c>
	/// when probing a required MCP's <c>tools/list</c> at step start. Raise this above the
	/// default for backends that use deferred-connection / interactive-OAuth: the first
	/// <c>tools/list</c> blocks while the backend lazily connects and authenticates, which
	/// can exceed the short default and surface as a spurious "returned 0 tools at pre-flight"
	/// failure. Maps to <see cref="McpServerOptions.ToolDiscoveryProbeTimeoutSeconds"/>.
	/// Default: 5. Values &lt; 1 are clamped to 1.
	/// </summary>
	public int? ToolDiscoveryProbeTimeoutSeconds { get; set; }

	/// <summary>
	/// Per-MCP timeout (seconds) applied by <c>McpManager.ProbeEndpointReachabilityAsync</c>
	/// when TCP-probing a remote MCP endpoint on the pre-flight error path (to distinguish
	/// "backend offline" from "backend reachable but returned 0 tools"). Maps to
	/// <see cref="McpServerOptions.EndpointReachabilityProbeTimeoutSeconds"/>. Default: 2.
	/// Values &lt; 1 are clamped to 1.
	/// </summary>
	public int? EndpointReachabilityProbeTimeoutSeconds { get; set; }
}

/// <summary>
/// Scan configuration section of the config file.
/// All fields are nullable — only non-null values override defaults.
/// </summary>
public class ScanConfigFile
{
	/// <summary>
	/// Root directory path to scan. Expected to contain <c>orchestrations/</c> and/or <c>profiles/</c> subdirectories.
	/// </summary>
	public string? Directory { get; set; }

	/// <summary>
	/// If true, watch the directory for file changes at runtime and
	/// automatically register, update, or remove orchestrations and profiles.
	/// </summary>
	public bool? Watch { get; set; }

	/// <summary>
	/// If true, scan subdirectories recursively within <c>orchestrations/</c> and <c>profiles/</c>.
	/// </summary>
	public bool? Recursive { get; set; }
}

/// <summary>
/// Copilot-provider-specific configuration section of the orchestra.json file.
/// All fields are nullable — only non-null values override the built-in defaults
/// captured in <see cref="CopilotProviderOptions"/>.
/// </summary>
public class CopilotProviderConfig
{
	/// <summary>Default ambient configuration discovery for Copilot sessions.</summary>
	public bool? EnableConfigDiscovery { get; set; }

	/// <summary>Default nested instruction discovery after agent file reads.</summary>
	public bool? EnableOnDemandInstructionDiscovery { get; set; }

	/// <summary>
	/// Settings for the CLI-swap-and-resume recovery loop in <c>CopilotAgent</c>.
	/// </summary>
	public CopilotSwapConfig? Swap { get; set; }

	/// <summary>
	/// Optional GitHub token for Copilot authentication. <c>${VAR}</c> / <c>env:VAR</c>
	/// references are expanded before deserialization, so <c>"${GITHUB_TOKEN}"</c> works.
	/// </summary>
	public string? GitHubToken { get; set; }

	/// <summary>
	/// Optional override for the SDK's <c>UseLoggedInUser</c> flag.
	/// </summary>
	public bool? UseLoggedInUser { get; set; }

	/// <summary>
	/// Optional bound (seconds) on a Copilot session create/resume, covering inline MCP stdio
	/// server startup + initialize handshake. Null = built-in default (120s); 0 disables.
	/// See <see cref="CopilotProviderOptions.McpStartupTimeoutSeconds"/>.
	/// </summary>
	public int? McpStartupTimeoutSeconds { get; set; }
}

/// <summary>
/// OpenCode provider section of the config file. All fields are nullable — only non-null
/// values override the built-in <c>OpenCodeAgentPoolOptions</c> defaults. See
/// <see cref="OpenCodeProviderOptions"/> for full semantics.
/// </summary>
public class OpenCodeProviderConfig
{
	/// <summary>Path to the <c>opencode</c> binary (else PATH). The provider always spawns its own server.</summary>
	public string? CliPath { get; set; }

	/// <summary>Hostname spawned servers bind to (default <c>127.0.0.1</c>).</summary>
	public string? Hostname { get; set; }

	/// <summary>HTTP basic-auth password (OpenCode <c>OPENCODE_SERVER_PASSWORD</c>). Supports <c>${VAR}</c>.</summary>
	public string? ServerPassword { get; set; }

	/// <summary>HTTP basic-auth username (default <c>opencode</c>).</summary>
	public string? ServerUsername { get; set; }

	/// <summary>Provider applied to bare model ids (default <c>github-copilot</c>).</summary>
	public string? FallbackProvider { get; set; }

	/// <summary>Seconds to wait for a spawned server to become healthy (default 60).</summary>
	public int? StartupTimeoutSeconds { get; set; }

	/// <summary>Whether the engine-tool MCP bridge is enabled (default true).</summary>
	public bool? EngineToolBridgeEnabled { get; set; }

	/// <summary>Max in-provider cold-restart swaps per step after a transport failure (default 1).</summary>
	public int? SwapBudgetPerStep { get; set; }

	/// <summary>Whether a swap resumes the prior session vs cold-restarting (default true).</summary>
	public bool? ResumeOnSwapEnabled { get; set; }
}

/// <summary>
/// CLI swap policy section of the config file. See <see cref="CopilotSwapOptions"/>
/// for full semantics.
/// </summary>
public class CopilotSwapConfig
{
	/// <summary>
	/// Maximum number of CLI swaps a single prompt step may attempt before failing.
	/// Default: 3. Set to 0 to disable swap recovery entirely.
	/// </summary>
	public int? BudgetPerStep { get; set; }

	/// <summary>
	/// When true, the swap path calls <c>ResumeSessionAsync</c> on the new CLI with
	/// the prior session id, preserving conversation history. Default: true.
	/// </summary>
	public bool? ResumeOnSwap { get; set; }

	/// <summary>
	/// Maximum total time (seconds) the swap path waits for the SDK to report
	/// whether the resumed session is <c>AlreadyInUse</c> by the dying CLI before
	/// falling back to a cold restart. Default: 5.
	/// </summary>
	public double? ResumeAlreadyInUseWaitSeconds { get; set; }

	/// <summary>
	/// Interval (milliseconds) between resume-attempt polls inside the
	/// <see cref="ResumeAlreadyInUseWaitSeconds"/> window. Default: 500.
	/// </summary>
	public double? ResumeAlreadyInUsePollIntervalMs { get; set; }
}

/// <summary>
/// Represents the on-disk orchestra.services.json configuration file structure.
/// Uses a polymorphic <c>type</c> discriminator to deserialize into
/// <see cref="ProcessService"/> or <see cref="CommandHook"/> subtypes.
/// </summary>
public class ServiceConfigFile
{
	/// <summary>
	/// The list of service entries to manage.
	/// </summary>
	public ServiceEntry[]? Services { get; set; }

	/// <summary>
	/// Default readiness timeout (in seconds) applied to every process service whose own
	/// <c>readiness.timeoutSeconds</c> is not set. When this is also unset, the built-in
	/// default (<see cref="ReadinessCheck.DefaultTimeoutSeconds"/>) applies.
	/// </summary>
	public int? DefaultReadinessTimeoutSeconds { get; set; }
}

/// <summary>
/// Custom JSON converter that deserializes <see cref="ServiceEntry"/> objects based on
/// the <c>type</c> discriminator property: <c>"process"</c> maps to <see cref="ProcessService"/>
/// and <c>"command"</c> maps to <see cref="CommandHook"/>.
/// </summary>
public class ServiceEntryJsonConverter : JsonConverter<ServiceEntry>
{
	public override ServiceEntry? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		using var doc = JsonDocument.ParseValue(ref reader);
		var root = doc.RootElement;

		if (!root.TryGetProperty("type", out var typeProp))
			throw new JsonException("Service entry missing required 'type' property.");

		var type = typeProp.GetString();
		var json = root.GetRawText();

		// Create options without this converter to avoid infinite recursion
		var innerOptions = new JsonSerializerOptions(options);
		// Remove all ServiceEntryJsonConverter instances
		for (int i = innerOptions.Converters.Count - 1; i >= 0; i--)
		{
			if (innerOptions.Converters[i] is ServiceEntryJsonConverter)
				innerOptions.Converters.RemoveAt(i);
		}

		return type switch
		{
			"process" => JsonSerializer.Deserialize<ProcessService>(json, innerOptions),
			"command" => JsonSerializer.Deserialize<CommandHook>(json, innerOptions),
			_ => throw new JsonException($"Unknown service entry type '{type}'. Expected 'process' or 'command'."),
		};
	}

	public override void Write(Utf8JsonWriter writer, ServiceEntry value, JsonSerializerOptions options)
	{
		JsonSerializer.Serialize(writer, value, value.GetType(), options);
	}
}
