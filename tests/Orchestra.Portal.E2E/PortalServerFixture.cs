using System.Diagnostics;
using Xunit;

namespace Orchestra.Portal.E2E;

/// <summary>
/// Manages the Portal server lifecycle for E2E tests.
/// Starts the server before tests and stops it after.
/// Always starts its own isolated server on a dynamic port to prevent
/// test data from polluting a user's real Portal instance.
/// </summary>
public class PortalServerFixture : IAsyncLifetime
{
	private Process? _serverProcess;
	private readonly List<string> _serverOutput = new();
	private readonly List<string> _serverErrors = new();
	private readonly string _testDataPath;

	public string BaseUrl { get; private set; } = null!;
	public bool IsRunning { get; private set; }
	public string? StartupError { get; private set; }
	public string TestDataPath => _testDataPath;

	public PortalServerFixture()
	{
		// Create isolated test data directory
		_testDataPath = Path.Combine(Path.GetTempPath(), "Orchestra.Portal.E2E", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_testDataPath);
		File.WriteAllText(Path.Combine(_testDataPath, "orchestra.json"), "{}");
		File.WriteAllText(Path.Combine(_testDataPath, "portal-onboarding.json"), "{\"showWelcome\":false}");
		Console.WriteLine($"E2E Test data directory: {_testDataPath}");
	}

	public async Task InitializeAsync()
	{
		// Let Kestrel claim an ephemeral port and get the actual address from this profile's pipe.
		// Probing a port and releasing it before launch could mistake a parallel fixture for our own.
		var profile = new PortalProfile(Path.Combine(_testDataPath, "orchestra.json"));

		var projectPath = FindProjectPath();
		Console.WriteLine($"Starting Portal server from: {projectPath}");
		Console.WriteLine($"Using isolated test data path: {_testDataPath}");

		_serverProcess = new Process
		{
			StartInfo = new ProcessStartInfo
			{
				FileName = "dotnet",
				Arguments = $"run --project \"{projectPath}\" --no-launch-profile --no-build -- --urls http://127.0.0.1:0",
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true,
				WorkingDirectory = projectPath
			}
		};

		// Set environment variable for test data isolation
		_serverProcess.StartInfo.EnvironmentVariables["ORCHESTRA_PORTAL_DATA_PATH"] = _testDataPath;
		_serverProcess.StartInfo.EnvironmentVariables["ORCHESTRA_CONFIG_PATH"] = profile.ConfigPath;
		_serverProcess.StartInfo.EnvironmentVariables["DOTNET_ENVIRONMENT"] = "Production";
		_serverProcess.StartInfo.EnvironmentVariables.Remove("ORCHESTRA_ORCHESTRATIONS_PATH");

		_serverProcess.OutputDataReceived += (_, e) =>
		{
			if (e.Data != null)
			{
				_serverOutput.Add(e.Data);
				Console.WriteLine($"[Server] {e.Data}");
			}
		};
		_serverProcess.ErrorDataReceived += (_, e) =>
		{
			if (e.Data != null)
			{
				_serverErrors.Add(e.Data);
				Console.WriteLine($"[Server Error] {e.Data}");
			}
		};

		try
		{
			_serverProcess.Start();
			_serverProcess.BeginOutputReadLine();
			_serverProcess.BeginErrorReadLine();
		}
		catch (Exception ex)
		{
			StartupError = $"Failed to start server process: {ex.Message}";
			Console.WriteLine(StartupError);
			return;
		}

		// Wait for server to be ready
		var maxRetries = 60; // Wait up to 60 seconds
		for (var i = 0; i < maxRetries; i++)
		{
			await Task.Delay(1000);

			// Check if process exited unexpectedly
			if (_serverProcess.HasExited)
			{
				StartupError = $"Server process exited with code {_serverProcess.ExitCode}. Errors: {string.Join("\n", _serverErrors)}";
				Console.WriteLine(StartupError);
				return;
			}

			if (await profile.ContactAsync(false, CancellationToken.None) is not { State: "ready", Url: { } url }) continue;
			BaseUrl = url;
			if (await CheckServerRunning())
			{
				IsRunning = true;
				Console.WriteLine($"Portal server started successfully on {BaseUrl}");
				return;
			}
		}

		StartupError = $"Portal server failed to start within {maxRetries} seconds. Last output: {string.Join("\n", _serverOutput.TakeLast(10))}";
		Console.WriteLine(StartupError);
	}

	private async Task<bool> CheckServerRunning()
	{
		try
		{
			using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
			using var response = await httpClient.GetAsync($"{BaseUrl}/api/orchestrations");
			return response.IsSuccessStatusCode;
		}
		catch
		{
			return false;
		}
	}

	public async Task DisposeAsync()
	{
		// Stop the server (we always own it)
		if (_serverProcess != null)
		{
			try
			{
				if (!_serverProcess.HasExited) _serverProcess.Kill(entireProcessTree: true);
				await _serverProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
				Console.WriteLine("Server process stopped");
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Error killing server process: {ex.Message}");
			}
			_serverProcess.Dispose();
		}

		// Clean up test data directory
		if (Directory.Exists(_testDataPath))
		{
			try
			{
				await OnboardingUiTests.DeleteDirectoryAsync(_testDataPath);
				Console.WriteLine($"Cleaned up test data directory: {_testDataPath}");
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Warning: Could not clean up test data directory: {ex.Message}");
				// Don't fail the test for cleanup issues
			}
		}
	}

	private static string FindProjectPath()
	{
		var currentDir = Directory.GetCurrentDirectory();
		Console.WriteLine($"Current directory: {currentDir}");

		// Walk up to the repository root (the folder holding the solution) and resolve the
		// portal project from there; robust to where the test host was launched from.
		var dir = new DirectoryInfo(currentDir);
		while (dir != null)
		{
			if (File.Exists(Path.Combine(dir.FullName, "OrchestrationEngine.slnx")))
			{
				var portalPath = Path.Combine(dir.FullName, "src", "Orchestra.Portal");
				if (Directory.Exists(portalPath))
				{
					Console.WriteLine($"Found project at: {portalPath}");
					return portalPath;
				}
			}
			dir = dir.Parent;
		}

		throw new Exception($"Could not find Portal project path (src/Orchestra.Portal). Started from: {currentDir}");
	}
}
