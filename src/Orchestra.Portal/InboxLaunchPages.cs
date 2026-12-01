using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using Orchestra.Host.Mcp;

namespace Orchestra.Portal;

/// <summary>Private OS-user handoff. The browser opens a local file, not a credential-bearing URL.
/// Its form POST redeems a one-time ticket. Spent/expired tickets cannot authorize API calls.</summary>
internal sealed class InboxLaunchPages(PortalProfile profile, AuthenticationInbox inbox) : IDisposable
{
	private readonly object _gate = new();
	private Timer? _timer;
	private bool _disposed;
	internal static string DirectoryFor(PortalProfile p) => Path.Combine(p.DirectoryPath, "window-sessions");
	internal static bool IsLaunchPage(PortalProfile p, string file) => Path.IsPathFullyQualified(file) &&
		string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), DirectoryFor(p), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
		Path.GetExtension(file) == ".html" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _);

	internal string Create(string address)
	{
		var origin = PortalProfile.LocalOrigin(address) ?? throw new InvalidOperationException("A local UI session needs a loopback Portal.");
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			var directory = DirectoryFor(profile);
			if (_timer == null)
			{
				MakePrivate(directory); Sweep(all: true); // also remove any unusable pages left by a crashed previous instance
				_timer = new Timer(_ => { lock (_gate) { if (!_disposed) Sweep(all: false); } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
			}
			var file = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".html");
			var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
			if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
			using var writer = new StreamWriter(new FileStream(file, opts), new UTF8Encoding(false));
			writer.Write(Form(origin, inbox.Sessions.Issue(origin)));
			return file;
		}
	}
	internal static string Form(string origin, string ticket)
	{
		var action = HtmlEncoder.Default.Encode(origin + "/_orchestra/window-session");
		return $"<!doctype html><meta charset=utf-8><meta name=referrer content=no-referrer><title>Opening Orchestra</title><form method=post action=\"{action}\"><input type=hidden name=ticket value=\"{HtmlEncoder.Default.Encode(ticket)}\"><noscript><button>Open Orchestra</button></noscript></form><script>document.forms[0].submit()</script>";
	}
	private static void MakePrivate(string path)
	{
		const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		var dir = new DirectoryInfo(path);
		if (OperatingSystem.IsWindows())
		{
			using var user = WindowsIdentity.GetCurrent();
			var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
			acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
			if (!dir.Exists) { dir.Create(acl); dir.Refresh(); }
			if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Invalid local window-session directory.");
			dir.SetAccessControl(acl);
		}
		else
		{
			Directory.CreateDirectory(path, mode);
			if (dir.LinkTarget != null) throw new IOException("Invalid local window-session directory.");
			File.SetUnixFileMode(path, mode);
		}
	}
	private void Sweep(bool all)
	{
		try
		{
			foreach (var file in Directory.EnumerateFiles(DirectoryFor(profile), "*.html"))
				if (IsLaunchPage(profile, file) && (all || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= LocalInboxSessions.HandoffLifetime)) File.Delete(file);
		}
		catch (IOException) { /* A browser may still be opening its page. The ticket expires independently. */ }
		catch (UnauthorizedAccessException) { }
	}
	public void Dispose()
	{
		lock (_gate) { _disposed = true; if (_timer != null) { _timer.Dispose(); Sweep(all: true); } }
	}
}
