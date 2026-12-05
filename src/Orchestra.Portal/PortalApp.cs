using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging.Console;
using Orchestra.Composition;
using Orchestra.Engine;
using Orchestra.Host.Extensions;
using Orchestra.Host.Hosting;
using Orchestra.Host.Logging;
using Orchestra.Host.McpServer;
using Orchestra.Host.Api;
using Orchestra.Host.Workspaces;

namespace Orchestra.Portal;

internal static class PortalApp
{
	public static async Task RunAsync(string[] args, Type loggerCategoryType)
	{
		await RunAsync(args, loggerCategoryType, useAppBaseContentRoot: false);
	}

	public static async Task RunAsync(string[] args, Type loggerCategoryType, bool useAppBaseContentRoot)
		=> await RunAsync(args, loggerCategoryType, useAppBaseContentRoot, onStarted: null);

	/// <summary>
	/// Builds and runs the portal host. <paramref name="onStarted"/> receives the addresses
	/// Kestrel actually bound once the server is listening (so <c>--open</c> can launch a browser
	/// at the real port even when 0 or a config default was used).
	/// </summary>
	public static async Task RunAsync(string[] args, Type loggerCategoryType, bool useAppBaseContentRoot, Action<IReadOnlyList<string>>? onStarted, bool background = false)
	{
		ConfigureThreadPool();
		var orchestraConfig = OrchestraConfigLoader.Load();

		var builder = useAppBaseContentRoot
			? WebApplication.CreateBuilder(new WebApplicationOptions
			{
				Args = args,
				ContentRootPath = AppContext.BaseDirectory,
				WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
			})
			: WebApplication.CreateBuilder(args);

		var urlsOverrideSource = string.IsNullOrWhiteSpace(builder.Configuration["urls"]) ? null
			: args.Contains("--urls", StringComparer.OrdinalIgnoreCase) ? "--urls"
			: Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is not null ? "ASPNETCORE_URLS"
			: Environment.GetEnvironmentVariable("DOTNET_URLS") is not null ? "DOTNET_URLS" : "Host configuration";
		builder.Configuration.ApplyOrchestraUrls(orchestraConfig);

		// Make orchestra.json's logLevel the authoritative default minimum level (overrides
		// appsettings.json's Logging:LogLevel:Default). No-op when logLevel is unset.
		builder.Configuration.ApplyOrchestraLogLevel(orchestraConfig);

		builder.Logging.AddSimpleConsole(options =>
		{
			options.SingleLine = true;
			options.IncludeScopes = false;
			options.TimestampFormat = "HH:mm:ss ";
			options.ColorBehavior = LoggerColorBehavior.Enabled;
		});

		// Register every agent provider (copilot + opencode) as a keyed AgentBuilder plus the
		// multi-provider AgentProviderRegistry, so a step's `provider` field is honored. A single
		// non-keyed CopilotAgentBuilder would instead fall back to SingleAgentProviderRegistry,
		// which ignores `provider` and silently routes every step (e.g. `provider: opencode`) to
		// Copilot.
		builder.Services.AddOrchestraAgentProviders();

		builder.Services.AddOrchestraHost((options, configuration) =>
		{
			var dataPath = configuration["data-path"]
				?? Environment.GetEnvironmentVariable("ORCHESTRA_PORTAL_DATA_PATH")
				?? configuration["executions-path"];

			if (dataPath is not null)
				options.DataPath = dataPath;

			var scanPath = Environment.GetEnvironmentVariable("ORCHESTRA_ORCHESTRATIONS_PATH")
				?? configuration["orchestrations-path"];
			if (scanPath is not null)
			{
				if (options.Scan is not null)
					options.Scan.Directory = scanPath;
				else
					options.Scan = new ScanConfig { Directory = scanPath };
			}

			options.LoadPersistedOrchestrations = true;
			options.RegisterJsonTriggers = true;
		});

		builder.Services.AddOrchestraMcpServer();
		// OpenTelemetry export; a no-op unless a collector endpoint is configured.
		builder.Services.AddOrchestraTelemetry(orchestraConfig);
		builder.Services.AddOrchestraHostCors();
		builder.Services.AddSingleton<PortalStatusService>();
		builder.Services.AddPortalWorkspace(urlsOverrideSource);
		builder.Services.AddSingleton<IProviderSetupBackend, ProviderSetupBackend>();
		builder.Services.AddSingleton<ProviderSetupJobs>();
		builder.Services.AddSingleton(sp => EngineToolRegistry.CreateDefault()
			.Register(new WorkspaceValidationTool(() => sp.GetRequiredService<PortalWorkspaceService>()))
			.Register(new WorkspaceInspectionTool(() => sp.GetRequiredService<WorkspaceSettingsStore>(), () => sp.GetRequiredService<Host.Registry.OrchestrationRegistry>()))
			.Register(new WorkspaceSettingsValidationTool(() => sp.GetRequiredService<WorkspaceSettingsStore>())));

		await using var instance = new PortalInstance();
		await using var app = builder.Build();
		// Claim before InitializeOrchestraHostAsync can clean up or launch any sidecar processes.
		if (background || !app.Environment.IsEnvironment("Testing"))
		{
			var executions = app.Services.GetRequiredService<System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>>();
			instance.Claim(PortalProfile.Current(), background, app.Lifetime, () => executions.Count, app.Services.GetRequiredService<Orchestra.Host.Mcp.AuthenticationInbox>(),
				!background && Environment.UserInteractive && !Console.IsErrorRedirected
					? (origin, code) => Console.Error.WriteLine($"Orchestra inbox connection code for {origin}: {code} (valid for 2 minutes). Enter it only in the tab where you requested it.")
					: null);
		}

		await app.Services.InitializeOrchestraHostAsync();
		_ = app.Services.GetRequiredService<WorkspaceSettingsStore>(); // Capture config provenance in the host's startup context.
		if (!app.Environment.IsEnvironment("Testing"))
			await app.Services.GetRequiredService<PortalWorkspaceService>().InitializeAsync(app.Lifetime.ApplicationStopping);

		var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(loggerCategoryType);
		var resolvedDataPath = app.Services.GetRequiredService<OrchestrationHostOptions>().DataPath;
		startupLogger.LogInformation("Orchestra Portal started with data path: {DataPath}", resolvedDataPath);

		// Same problem-details + CORS pipeline as Orchestra.Server, so `orchestra portal` returns
		// application/problem+json for API faults instead of ASP.NET's default HTML page.
		app.UseOrchestraHostPipeline();
		app.UseStaticFiles();
		app.MapOrchestraHostEndpoints();
		app.MapOrchestraMcpEndpoints();
		app.MapWorkspaceApi();
		MapPortalEndpoints(app);

		app.Lifetime.ApplicationStarted.Register(() =>
		{
			var addresses = app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.ToArray() ?? app.Urls.ToArray();
			instance.Ready(addresses);
			onStarted?.Invoke(addresses);
		});

		await app.RunAsync();
	}

	private static void ConfigureThreadPool()
	{
		ThreadPool.GetMinThreads(out var workerMin, out var ioMin);
		var targetMin = Math.Max(workerMin, 64);
		var targetIoMin = Math.Max(ioMin, 64);
		ThreadPool.SetMinThreads(targetMin, targetIoMin);
	}

	private static void MapPortalEndpoints(WebApplication app)
	{
		app.MapGet("/api/portal/companions", (Orchestra.ProcessHost.ServiceManager manager, HttpResponse response) =>
		{
			response.Headers.CacheControl = "no-store";
			return Results.Ok(manager.GetCompanionApps());
		});

		app.MapGet("/api/browse", ([AsParameters] BrowseRequest request) =>
		{
			var directory = request.Directory;
			if (string.IsNullOrWhiteSpace(directory))
				directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

			if (!Directory.Exists(directory))
				return Results.BadRequest(new { error = $"Directory not found: {directory}" });

			try
			{
				directory = Path.GetFullPath(directory);
				var entries = new List<object>();

				var parent = Directory.GetParent(directory);
				if (parent != null)
				{
					entries.Add(new
					{
						name = "..",
						path = parent.FullName,
						isDirectory = true,
						isParent = true
					});
				}

				foreach (var dir in Directory.GetDirectories(directory).OrderBy(d => d))
				{
					var dirInfo = new DirectoryInfo(dir);
					entries.Add(new
					{
						name = dirInfo.Name,
						path = dirInfo.FullName,
						isDirectory = true,
						isParent = false
					});
				}

				foreach (var file in OrchestrationParser.GetOrchestrationFiles(directory).OrderBy(f => f))
				{
					var fileInfo = new FileInfo(file);
					entries.Add(new
					{
						name = fileInfo.Name,
						path = fileInfo.FullName,
						isDirectory = false,
						isParent = false,
						size = fileInfo.Length
					});
				}

				return Results.Json(new
				{
					currentDirectory = directory,
					roots = OperatingSystem.IsWindows() ? Directory.GetLogicalDrives() : ["/"],
					entries
				});
			}
			catch (Exception ex)
			{
				return Results.BadRequest(new { error = ex.Message });
			}
		});

		app.MapGet("/api/folder/browse", async (IWebHostEnvironment env) =>
		{
			if (env.EnvironmentName == "Testing")
				return Results.Json(new { cancelled = true, path = (string?)null });

			if (!OperatingSystem.IsWindows())
				return Results.BadRequest(new { error = "Native folder dialog is only supported on Windows." });

			try
			{
				var psi = new System.Diagnostics.ProcessStartInfo
				{
					FileName = "powershell",
					Arguments = "-NoProfile -Command \"Add-Type -AssemblyName System.Windows.Forms; $d = New-Object System.Windows.Forms.FolderBrowserDialog; $d.Description = 'Select orchestration folder'; $d.ShowNewFolderButton = $false; if ($d.ShowDialog() -eq 'OK') { $d.SelectedPath } else { '' }\"",
					RedirectStandardOutput = true,
					UseShellExecute = false,
					CreateNoWindow = true,
				};

				using var proc = System.Diagnostics.Process.Start(psi);
				if (proc is null)
					return Results.BadRequest(new { error = "Failed to launch folder dialog." });

				var output = (await proc.StandardOutput.ReadToEndAsync()).Trim();
				await proc.WaitForExitAsync();

				return string.IsNullOrEmpty(output)
					? Results.Json(new { cancelled = true, path = (string?)null })
					: Results.Json(new { cancelled = false, path = output });
			}
			catch (Exception ex)
			{
				return Results.BadRequest(new { error = ex.Message });
			}
		});

		app.MapPost("/api/folder/scan", (FolderScanRequest request) =>
		{
			try
			{
				if (string.IsNullOrWhiteSpace(request.Directory))
					return Results.BadRequest(new { error = "Directory path is required." });

				if (!Directory.Exists(request.Directory))
					return Results.BadRequest(new { error = $"Directory not found: {request.Directory}" });

				var files = OrchestrationParser.GetOrchestrationFiles(request.Directory);
				var orchestrations = new List<object>();

				foreach (var file in files.OrderBy(f => f))
				{
					if (Path.GetFileName(file).Equals("orchestra.mcp.json", StringComparison.OrdinalIgnoreCase))
						continue;

					try
					{
						var orchestration = OrchestrationParser.ParseOrchestrationFileMetadataOnly(file);

						orchestrations.Add(new
						{
							path = file,
							fileName = Path.GetFileName(file),
							name = orchestration.Name,
							description = orchestration.Description,
							stepCount = orchestration.Steps.Length,
							steps = orchestration.Steps.Select(s => s.Name).ToArray(),
							parameters = orchestration.Steps.SelectMany(s => s.Parameters).Distinct().ToArray(),
							hasInlineMcps = orchestration.Mcps.Length > 0,
							inlineMcpNames = orchestration.Mcps.Select(m => m.Name).ToArray(),
							valid = true,
							error = (string?)null,
						});
					}
					catch (Exception ex)
					{
						orchestrations.Add(new
						{
							path = file,
							fileName = Path.GetFileName(file),
							name = (string?)null,
							description = (string?)null,
							stepCount = 0,
							steps = Array.Empty<string>(),
							parameters = Array.Empty<string>(),
							hasInlineMcps = false,
							inlineMcpNames = Array.Empty<string>(),
							valid = false,
							error = ex.Message,
						});
					}
				}

				return Results.Json(new
				{
					directory = request.Directory,
					count = orchestrations.Count,
					orchestrations,
				});
			}
			catch (Exception ex)
			{
				return Results.BadRequest(new { error = ex.Message });
			}
		});

		app.MapGet("/api/file/read", (string path) =>
		{
			try
			{
				if (string.IsNullOrWhiteSpace(path))
					return Results.BadRequest(new { error = "File path is required." });

				if (!System.IO.File.Exists(path))
					return Results.NotFound(new { error = $"File not found: {path}" });

				// This is the JSON profile-import preview, not a general filesystem reader.
				// In particular, never serve the launcher's private HTML handoffs or browser storage.
				if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
					return Results.BadRequest(new { error = "Only JSON documents can be previewed." });
				var content = System.IO.File.ReadAllText(path);
				using var document = System.Text.Json.JsonDocument.Parse(content, new() { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
				if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || !document.RootElement.EnumerateObject().Any(p => p.Name.Equals("name", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString())))
					return Results.BadRequest(new { error = "Expected a named profile or orchestration document." });
				return Results.Content(content, "application/json");
			}
			catch (Exception ex)
			{
				return Results.BadRequest(new { error = ex.Message });
			}
		});

		app.MapFallbackToFile("index.html");
	}

	private sealed record BrowseRequest(string? Directory);
	private sealed record FolderScanRequest(string? Directory);
}
