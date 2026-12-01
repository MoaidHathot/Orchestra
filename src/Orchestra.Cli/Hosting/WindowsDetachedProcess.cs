using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Orchestra.Cli.Hosting;

/// <summary>Start a desktop/background process without inheriting ANY of the launcher's handles.
/// ProcessStartInfo redirection on Windows also inherits unrelated inheritable handles, including
/// a parent's captured stdout. Those would keep the caller's pipe open for the entire Portal lifetime.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsDetachedProcess
{
	public static int Start(string executable, string[] args)
	{
		var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
		var command = new StringBuilder(string.Join(' ', new[] { executable }.Concat(args).Select(Quote)));
		if (!CreateProcessW(executable, command, 0, 0, false, 0x08000000 /* CREATE_NO_WINDOW */, 0, null, ref startup, out var child))
			throw new Win32Exception(Marshal.GetLastWin32Error());
		try { return child.Pid; }
		finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
	}
	// Standard Windows argv escaping; no cmd.exe, shell expansion or executable lookup.
	internal static string Quote(string value)
	{
		var b = new StringBuilder("\""); var slashes = 0;
		foreach (var c in value)
		{
			if (c == '\\') { slashes++; continue; }
			b.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c); slashes = 0;
		}
		return b.Append('\\', 2 * slashes).Append('"').ToString();
	}
	[StructLayout(LayoutKind.Sequential)]
	private struct StartupInfo
	{
		public int Size;
		public nint Reserved, Desktop, Title;
		public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
		public ushort ShowWindow, ReservedSize;
		public nint ReservedPtr, Input, Output, Error;
	}
	[StructLayout(LayoutKind.Sequential)]
	private struct ChildInfo { public nint Process, Thread; public int Pid, ThreadId; }
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
	private static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes, nint threadAttributes,
		bool inheritHandles, uint flags, nint environment, string? directory, ref StartupInfo startup, out ChildInfo child);
	[DllImport("kernel32.dll", ExactSpelling = true)]
	private static extern bool CloseHandle(nint handle);
}
