using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Orchestra.Portal;

namespace Orchestra.Cli.Hosting;

internal static class PortalShortcut
{
	public static string Install(PortalProfile profile, string? destination)
	{
		var (exe, prefix) = PortalLauncher.Self();
		// A global/tool-path install has a stable shim beside .store; do not pin a shortcut to a versioned DLL.
		for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
			if (dir.Name == ".store" && dir.Parent is { } parent && File.Exists(Path.Combine(parent.FullName, OperatingSystem.IsWindows() ? "orchestra.exe" : "orchestra")))
			{ exe = Path.Combine(parent.FullName, OperatingSystem.IsWindows() ? "orchestra.exe" : "orchestra"); prefix = []; break; }
		string[] args = File.Exists(profile.ConfigPath) ? [.. prefix, "open", "--config", profile.ConfigPath] : [.. prefix, "open"];
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var root = Path.GetFullPath(destination ?? (OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Programs) :
			OperatingSystem.IsMacOS() ? Path.Combine(home, "Applications") : Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), "applications")));
		Directory.CreateDirectory(root);
		var cwd = Directory.GetCurrentDirectory();
		if (new[] { exe, cwd }.Concat(args).Any(s => s.Any(char.IsControl))) throw new ArgumentException("Shortcut paths cannot contain control characters.");
		var iconDir = Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons");
		if (OperatingSystem.IsWindows()) return InstallWindows(root, cwd, exe, args, CopyIcon(profile, iconDir, "orchestra.ico"));
		if (OperatingSystem.IsMacOS()) return InstallMac(root, cwd, exe, args, iconDir);
		var target = Path.Combine(root, "orchestra.desktop");
		var icon = CopyIcon(profile, iconDir, "orchestra-192.png");
		var exec = string.Join(' ', new[] { exe }.Concat(args).Select(DesktopArg));
		var desktop = $"[Desktop Entry]\nType=Application\nName=Orchestra\nComment=Open the Orchestra dashboard and companion apps\nTerminal=false\nExec={exec}\nPath={DesktopValue(cwd)}\nIcon={DesktopValue(icon)}\nCategories=Development;\n";
		using (var output = new StreamWriter(new FileStream(target, FileMode.CreateNew, FileAccess.Write))) output.Write(desktop);
		File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		return target;
	}
	private static string CopyIcon(PortalProfile profile, string iconDir, string name)
	{
		profile.EnsureDirectory();
		// Shells cache icons by path. A new drawing gets a new identity, independent of tool version.
		var source = Path.Combine(iconDir, name);
		var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)))[..12];
		var target = Path.Combine(profile.DirectoryPath, $"{Path.GetFileNameWithoutExtension(name)}-{fingerprint}{Path.GetExtension(name)}");
		File.Copy(source, target, true); return target;
	}
	private static string DesktopValue(string value) => value.Replace("\\", "\\\\");
	private static string DesktopArg(string value) => DesktopValue("\"" + value.Replace("%", "%%").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$") + "\"");

	[SupportedOSPlatform("windows")]
	private static string InstallWindows(string root, string cwd, string exe, string[] args, string icon)
	{
		var target = Path.Combine(root, "Orchestra.lnk"); var temp = Path.Combine(root, $".Orchestra-{Guid.NewGuid():N}.lnk");
		var shellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
		dynamic shell = Activator.CreateInstance(shellType)!;
		try
		{
			dynamic link = shell.CreateShortcut(temp);
			try
			{
				// These arguments are file paths and fixed tokens, not arbitrary command lines.
				link.TargetPath = exe; link.Arguments = string.Join(' ', args.Select(WindowsDetachedProcess.Quote));
				link.WorkingDirectory = cwd; link.Description = "Open Orchestra and its companion apps"; link.WindowStyle = 7;
				link.IconLocation = icon; link.Save();
			}
			finally { Marshal.FinalReleaseComObject(link); }
			File.Move(temp, target); return target;
		}
		finally { Marshal.FinalReleaseComObject(shell); File.Delete(temp); }
	}
	[SupportedOSPlatform("macos")]
	private static string InstallMac(string root, string cwd, string exe, string[] args, string iconDir)
	{
		var target = Path.Combine(root, "Orchestra.app"); var temp = Path.Combine(root, $".Orchestra-{Guid.NewGuid():N}.app");
		try
		{
			var bin = Directory.CreateDirectory(Path.Combine(temp, "Contents", "MacOS"));
			var resources = Directory.CreateDirectory(Path.Combine(temp, "Contents", "Resources"));
			File.Copy(Path.Combine(iconDir, "orchestra.icns"), Path.Combine(resources.FullName, "orchestra.icns"));
			File.WriteAllText(Path.Combine(temp, "Contents", "Info.plist"), """
				<?xml version="1.0" encoding="UTF-8"?>
				<plist version="1.0"><dict><key>CFBundleName</key><string>Orchestra</string><key>CFBundleIdentifier</key><string>app.orchestra.launcher</string><key>CFBundlePackageType</key><string>APPL</string><key>CFBundleExecutable</key><string>launch</string><key>CFBundleIconFile</key><string>orchestra.icns</string></dict></plist>
				""");
			static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
			var script = Path.Combine(bin.FullName, "launch");
			File.WriteAllText(script, "#!/bin/sh\ncd " + Quote(cwd) + " || exit 1\nexec " + string.Join(' ', new[] { exe }.Concat(args).Select(Quote)) + "\n");
			File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			Directory.Move(temp, target); return target;
		}
		finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
	}
}
