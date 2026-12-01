using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Orchestra.Portal;

namespace Orchestra.Cli.Hosting;

/// <summary>One desktop window per connected Portal. Only its native close dialog can request shutdown.</summary>
internal static class AppWindow
{
	internal const string ChildVerb = "__portal-window";
	private const PipeOptions PipeFlags = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
	private static string WindowKey(PortalInstanceInfo host) => host.InstanceId == Guid.Empty ? $"legacy-{host.Pid}" : host.InstanceId.ToString("N");
	private static string FocusPipe(PortalProfile profile, string key)
	{
		var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(profile.DirectoryPath + key));
		var name = "orchestra-window-" + Convert.ToHexStringLower(hash)[..32];
		return OperatingSystem.IsWindows() ? name : "/tmp/" + name;
	}
	internal static async Task OpenAsync(PortalProfile profile, PortalInstanceInfo host, CancellationToken token)
	{
		var key = WindowKey(host); var pipe = FocusPipe(profile, key);
		FileStream? gate;
		while ((gate = profile.TryLock("window-launch")) is null) await Task.Delay(100, token);
		using (gate)
		{
			var (exe, prefix) = PortalLauncher.Self();
			string[] args = [.. prefix, ChildVerb, profile.ConfigPath, key, host.Url!];
			var error = Path.Combine(profile.DirectoryPath, "window-start-error.txt");
			Process? child = null;
			try
			{
				while (!await ActivateAsync(pipe, token))
				{
					// A previous opener may have timed out, or the previous window may still be closing.
					// Wait for its controller to advertise readiness or release its lock.
					using var available = profile.TryLock("window-" + key);
					if (available != null)
					{
						if (child?.HasExited == true) throw new InvalidOperationException($"Could not open the desktop window. {(File.Exists(error) ? File.ReadAllText(error) : "Check the desktop runtime.")} The Portal is at {host.Url}. Use 'orchestra open --browser' for a browser tab.");
						available.Dispose();
						if (child == null) { File.Delete(error); child = StartController(exe, args); }
					}
					await Task.Delay(100, token);
				}
			}
			finally { child?.Dispose(); }
		}
	}
	private static Process StartController(string exe, string[] args)
	{
		if (OperatingSystem.IsWindows()) return Process.GetProcessById(WindowsDetachedProcess.Start(exe, args));
		var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
		foreach (var arg in new[] { "-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "orchestra-window", exe }.Concat(args)) start.ArgumentList.Add(arg);
		return Process.Start(start) ?? throw new InvalidOperationException("Could not start the desktop controller.");
	}
	private static async Task<bool> ActivateAsync(string name, CancellationToken token)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(1000);
		using var pipe = new NamedPipeClientStream(".", name, PipeDirection.In, PipeFlags);
		try { await pipe.ConnectAsync(160, deadline.Token); var ack = new byte[1]; await pipe.ReadExactlyAsync(ack, deadline.Token); return ack[0] == 1; }
		catch (TimeoutException) { return false; }
		catch (IOException) { return false; }
		catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
	}
	private static async Task ServeFocusAsync(string name, TextWriter input, CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			using var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeFlags);
			await pipe.WaitForConnectionAsync(token);
			await input.WriteLineAsync("focus");
			try { await pipe.WriteAsync(new byte[] { 1 }, token); } catch (IOException) { /* opener exited */ }
		}
	}
	internal static async Task<int> RunAsync(string configPath, string key, string url)
	{
		var profile = new PortalProfile(configPath);
		try
		{
			if (!OperatingSystem.IsWindows()) PortalLauncher.DetachFromTerminal();
			var host = await profile.ContactAsync(false, default);
			if (host?.Url != url || PortalProfile.LocalOrigin(url) != url || host.State != "ready" || WindowKey(host) != key)
				throw new InvalidOperationException("The Portal changed during launch. Reopen Orchestra.");
			using var windowLock = profile.TryLock("window-" + key);
			if (windowLock is null) return 0;
			var start = Shell(profile, url);
			using var shell = Process.Start(start) ?? throw new InvalidOperationException("Could not start the native window.");
			// Bounded diagnostics; drain stderr even on systems whose WebKit emits runtime warnings.
			var errors = new StringBuilder();
			shell.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (errors) { if (errors.Length < 1500) errors.AppendLine(line[..Math.Min(500, line.Length)]); } };
			shell.BeginErrorReadLine();
			var input = TextWriter.Synchronized(shell.StandardInput); shell.StandardInput.AutoFlush = true;
			using var end = new CancellationTokenSource(); Task? focus = null;
			bool offeredStop = false;
			try
			{
				if (await shell.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) != "ready")
				{
					await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
					lock (errors) throw new InvalidOperationException("Desktop runtime did not start. " + errors.ToString().Trim());
				}
				focus = ServeFocusAsync(FocusPipe(profile, key), input, end.Token);
				while (await shell.StandardOutput.ReadLineAsync() is { } message)
				{
					if (message == "close")
					{
						var info = await profile.ContactAsync(false, end.Token);
						offeredStop = host.InstanceId != Guid.Empty && info?.InstanceId == host.InstanceId;
						await input.WriteLineAsync("prompt " + (offeredStop ? info!.RunningExecutions?.ToString() ?? "unknown" : "unavailable"));
					}
					else if (message == "cancel") offeredStop = false;
					else if (message == "disconnect") break;
					else if (message == "stop" && offeredStop)
					{
						offeredStop = false;
						try
						{
							using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(3));
							await profile.StopConnectedAsync(host.InstanceId, wait.Token);
							await input.WriteLineAsync("closed");
						}
						catch (OperationCanceledException) { await input.WriteLineAsync("error Timed out waiting for shutdown. You can disconnect while shutdown finishes."); }
						catch (InvalidOperationException ex) { await input.WriteLineAsync("error " + ex.Message); }
					}
				}
			}
			finally
			{
				await end.CancelAsync();
				// EOF tells a surviving renderer to disconnect. Never translate renderer exit/crash into a host stop.
				shell.StandardInput.Close();
				if (focus != null) try { await focus; } catch (OperationCanceledException) { } catch (IOException) { }
				if (focus == null && !shell.HasExited)
				{
					// A missing/unresponsive GUI runtime can hang before it ever reads stdin.
					// Reap only our just-launched GUI subprocess, not the Portal or services.
					try { await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
					catch (TimeoutException) { shell.Kill(entireProcessTree: true); await shell.WaitForExitAsync(); }
				}
			}
			return 0;
		}
		catch (Exception ex)
		{
			profile.EnsureDirectory(); await File.WriteAllTextAsync(Path.Combine(profile.DirectoryPath, "window-start-error.txt"), ex.Message);
			return 1;
		}
	}
	private static ProcessStartInfo Shell(PortalProfile profile, string url)
	{
		var desktop = Path.Combine(AppContext.BaseDirectory, "desktop");
		var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
			WorkingDirectory = profile.DirectoryPath, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
		if (OperatingSystem.IsWindows())
		{
			start.FileName = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
			start.ArgumentList.Add(Path.Combine(desktop, "windows", "Orchestra.Desktop.Windows.dll"));
		}
		else if (OperatingSystem.IsMacOS())
		{
			start.FileName = "/usr/bin/osascript"; start.ArgumentList.Add("-l"); start.ArgumentList.Add("JavaScript"); start.ArgumentList.Add(Path.Combine(desktop, "mac.js"));
		}
		else
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
				throw new InvalidOperationException("No graphical desktop session is available.");
			start.FileName = "/usr/bin/python3"; start.ArgumentList.Add("-I"); start.ArgumentList.Add(Path.Combine(desktop, "linux.py"));
		}
		start.ArgumentList.Add(url); start.ArgumentList.Add(Path.Combine(profile.DirectoryPath, "webview"));
		start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons", OperatingSystem.IsWindows() ? "orchestra.ico" : "orchestra-192.png"));
		return start;
	}
}
