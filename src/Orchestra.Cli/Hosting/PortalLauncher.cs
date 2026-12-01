using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Orchestra.Host.Hosting;
using Orchestra.Portal;

namespace Orchestra.Cli.Hosting;

internal static class PortalLauncher
{
	internal const string ChildVerb = "__portal-host";
	internal static async Task<PortalInstanceInfo?> OpenAsync(PortalProfile profile, bool stop, CancellationToken token)
	{
		FileStream? gate;
		while ((gate = profile.TryLock("launcher")) is null) await Task.Delay(100, token);
		using (gate)
		{
			Process? child = null;
			try
			{
				while (true)
				{
					token.ThrowIfCancellationRequested();
					var info = await profile.ContactAsync(stop, token);
					if (info is not null)
					{
						if (stop)
						{
							if (!info.Background) throw new InvalidOperationException("This Portal was started in the foreground. Stop it in its own terminal.");
							while (true)
							{
								using var stopped = profile.TryLock("owner");
								if (stopped is not null) return null;
								await Task.Delay(100, token);
							}
						}
						if (info.State == "ready")
						{
							if (info.Url is null || PortalProfile.LocalOrigin(info.Url) != info.Url) throw new InvalidOperationException("The running Portal did not report a loopback URL.");
							return info;
						}
					}
					else if (child is null)
					{
						using var owner = profile.TryLock("owner");
						if (owner is not null)
						{
							if (stop) return null;
							var bindings = ReadBindings(profile);
							CheckPorts(bindings);
							if (Orchestra.ProcessHost.ProcessTracker.HasAmbiguousLiveOwner(profile.ConfigPath))
								throw new InvalidOperationException("Live services are tracked by an unidentified host. Stop the old host first; use 'orchestra portal' for deliberate orphan recovery.");
							// Release before the child claims ownership. Racing foreground/other launchers
							// must also claim the lifetime lock before any infrastructure can be touched.
							owner.Dispose(); child = Start(profile, bindings);
						}
					}
					else if (child.HasExited)
						throw new InvalidOperationException($"Portal exited during startup. See {profile.StartupLog}");
					await Task.Delay(125, token);
				}
			}
			finally { child?.Dispose(); } // Releasing this handle never terminates the host.
		}
	}

	private static string ReadBindings(PortalProfile profile)
	{
		var config = File.Exists(profile.ConfigPath) ? OrchestraConfigLoader.ReadConfigFile(profile.ConfigPath) : null;
		return new[] { Environment.GetEnvironmentVariable("DOTNET_URLS"), Environment.GetEnvironmentVariable("ASPNETCORE_URLS"), config?.Urls }
			.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? "http://localhost:5000";
	}

	private static void CheckPorts(string bindings)
	{
		var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
		var urls = bindings.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (urls.Length == 0) throw new ArgumentException("Configure a fixed, local Portal URL in orchestra.json.");
		foreach (var value in urls)
		{
			var origin = PortalProfile.LocalOrigin(value.Replace("://*:", "://localhost:").Replace("://+:", "://localhost:")) ??
				throw new ArgumentException("Cold startup needs a fixed loopback or wildcard HTTP(S) binding in 'urls'. Use 'orchestra portal' for other bindings.");
			if (listeners.Any(endpoint => endpoint.Port == new Uri(origin).Port))
				throw new InvalidOperationException($"{origin} is already in use, but no matching local Portal identified itself. Check for an older Portal or another service; no host was started.");
		}
	}

	internal static (string Executable, string[] Prefix) Self()
	{
		var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the Orchestra executable.");
		return (executable, Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? [typeof(Program).Assembly.Location] : []);
	}

	private static Process Start(PortalProfile profile, string bindings)
	{
		var (exe, prefix) = Self();
		string[] args = [.. prefix, ChildVerb, profile.ConfigPath, bindings];
		if (OperatingSystem.IsWindows())
		{
			var pid = WindowsDetachedProcess.Start(exe, args);
			try { return Process.GetProcessById(pid); }
			catch (ArgumentException) { throw new InvalidOperationException($"Portal exited during startup. See {profile.StartupLog}"); }
		}
		var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
			RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var arg in args) start.ArgumentList.Add(arg);
		return Process.Start(start) ?? throw new InvalidOperationException("Could not start the Portal.");
	}

	[DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
	private static extern int CreateSession();
	[DllImport("libc", EntryPoint = "getsid")]
	private static extern int GetSession(int pid);

	internal static async Task<int> RunBackgroundAsync(string configPath, string bindings)
	{
		var profile = new PortalProfile(configPath); profile.EnsureDirectory();
		Environment.SetEnvironmentVariable("ORCHESTRA_CONFIG_PATH", profile.ConfigPath);
		var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.Read };
		if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		using var output = new StreamWriter(new FileStream(profile.StartupLog, options)) { AutoFlush = true };
		var startup = new StartupWriter(output);
		var writer = TextWriter.Synchronized(startup);
		Console.SetOut(writer); Console.SetError(writer); Console.SetIn(TextReader.Null);
		try
		{
			if (!OperatingSystem.IsWindows() && CreateSession() < 0 && GetSession(0) != Environment.ProcessId)
				throw new InvalidOperationException("Could not detach the Portal from its launching terminal.");
			await PortalApp.RunAsync(["--urls", bindings], typeof(Program), useAppBaseContentRoot: true, onStarted: _ =>
			{
				// Normal runtime logs are managed by the host. Don't grow an unbounded second console log.
				startup.Finished = true;
				Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
			}, background: true);
			return 0;
		}
		catch (Exception ex) { await output.WriteLineAsync(ex.Message); return 1; }
	}
	private sealed class StartupWriter(TextWriter output) : TextWriter
	{
		private int _remaining = 256 * 1024;
		public volatile bool Finished;
		public override Encoding Encoding => output.Encoding;
		public override void Write(char value) { if (!Finished && _remaining > 0) { _remaining--; output.Write(value); } }
		public override void Write(string? value)
		{
			if (Finished || _remaining <= 0 || value is null) return;
			var length = Math.Min(value.Length, _remaining); output.Write(value.AsSpan(0, length)); _remaining -= length;
		}
	}
}
