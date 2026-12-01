using System.Diagnostics;
using Orchestra.Portal;

namespace Orchestra.Cli.Hosting;

internal static class AppWindow
{
	public static bool TryOpen(string url)
	{
		if (PortalProfile.LocalOrigin(url) is null) return false;
		foreach (var executable in Candidates().Where(File.Exists))
		{
			try
			{
				if (OperatingSystem.IsWindows()) { WindowsDetachedProcess.Start(executable, ["--app=" + url]); return true; }
				// Use positional arguments, not shell interpolation. The browser may outlive an invoking script's pipes.
				var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
				foreach (var arg in new[] { "-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "orchestra-open", executable, "--app=" + url }) start.ArgumentList.Add(arg);
				using var process = Process.Start(start); if (process is not null) return true;
			}
			catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
		}
		return false;
	}
	private static IEnumerable<string> Candidates()
	{
		if (OperatingSystem.IsWindows())
		{
			foreach (var browser in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" })
				foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
					yield return Path.Combine(Environment.GetFolderPath(root), browser);
		}
		else if (OperatingSystem.IsMacOS())
		{
			foreach (var root in new[] { "/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications") })
				foreach (var name in new[] { "Google Chrome", "Microsoft Edge", "Chromium" })
					yield return Path.Combine(root, name + ".app", "Contents", "MacOS", name);
		}
		else if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
		{
			foreach (var name in new[] { "google-chrome", "chromium", "chromium-browser", "microsoft-edge" })
				foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(Path.IsPathFullyQualified))
					yield return Path.Combine(dir, name);
		}
	}
}
