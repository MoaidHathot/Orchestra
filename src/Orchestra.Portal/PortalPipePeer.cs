using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Orchestra.Portal;

internal static class PortalPipePeer
{
	internal static int? ProcessId(NamedPipeClientStream pipe)
	{
		var handle = pipe.SafePipeHandle;
		if (OperatingSystem.IsWindows()) return GetNamedPipeServerProcessId(handle, out var pid) ? (int)pid : null;
		if (OperatingSystem.IsLinux())
		{
			uint length = 12; // struct ucred: pid, uid, gid
			return LinuxCredentials(handle, 1, 17, out var credentials, ref length) == 0 && length == 12 ? credentials.Pid : null;
		}
		if (OperatingSystem.IsMacOS())
		{
			uint length = sizeof(int); // SOL_LOCAL, LOCAL_PEERPID
			return MacPeerPid(handle, 0, 2, out var peer, ref length) == 0 && length == sizeof(int) ? peer : null;
		}
		return null;
	}
	[StructLayout(LayoutKind.Sequential)]
	private struct Credentials { public int Pid; public uint Uid, Gid; }
	[DllImport("kernel32.dll", ExactSpelling = true)]
	private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
	[DllImport("libc", EntryPoint = "getsockopt")]
	private static extern int LinuxCredentials(SafePipeHandle socket, int level, int option, out Credentials value, ref uint length);
	[DllImport("libc", EntryPoint = "getsockopt")]
	private static extern int MacPeerPid(SafePipeHandle socket, int level, int option, out int value, ref uint length);
}
