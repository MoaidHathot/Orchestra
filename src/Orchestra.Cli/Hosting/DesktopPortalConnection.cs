using System.ComponentModel;
using System.Diagnostics;
using Orchestra.Portal;

namespace Orchestra.Cli.Hosting;

/// <summary>Authority belonging to this native window. A listener, tracker, or self-reported PID alone is never a force-stop target.</summary>
internal sealed class DesktopPortalConnection(PortalProfile profile, PortalInstanceInfo original) : IDisposable
{
	private Process? _peer;
	private DateTime _started;
	private const string Changed = "This window cannot stop the original Portal. It exited or was replaced. Disconnect and reopen Orchestra from your launcher.";

	internal static async Task<DesktopPortalConnection> AttachAsync(PortalProfile profile, PortalInstanceInfo original, CancellationToken token)
	{
		var connection = new DesktopPortalConnection(profile, original);
		Process? candidate = null;
		try
		{
			candidate = Process.GetProcessById(original.Pid);
			if (OperatingSystem.IsWindows()) _ = candidate.SafeHandle; // Pin the process object (and therefore its PID) for the window's lifetime.
			connection._started = candidate.StartTime.ToUniversalTime();
			var reply = await profile.ContactPeerAsync(false, original.Pid, () => !candidate.HasExited, token);
			if (connection.Matches(reply)) { connection._peer = candidate; candidate = null; }
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { /* GUID-based graceful shutdown is still available. */ }
		finally { candidate?.Dispose(); }
		return connection;
	}
	private bool Matches(PortalInstanceInfo? info) => info != null && info.Pid == original.Pid && info.InstanceId == original.InstanceId && info.Url == original.Url && info.Background == original.Background;
	private bool OriginalIsAlive()
	{
		if (_peer == null) return false;
		try
		{
			if (_peer.HasExited) return false;
			if (OperatingSystem.IsWindows()) return true; // retained kernel process handle
			using var current = Process.GetProcessById(_peer.Id);
			return current.StartTime.ToUniversalTime() == _started;
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
	}

	internal async Task<DesktopCloseOptions> OptionsAsync(CancellationToken token)
	{
		var current = await profile.ContactAsync(false, token);
		var alive = OriginalIsAlive();
		if ((current != null && !Matches(current)) || (_peer != null && !alive))
			return new(false, false, Changed);
		if (current == null && !alive)
			return new(false, false, "The Portal is not responding and this window cannot verify its process. You can disconnect and reopen Orchestra from your launcher.");
		var legacy = original.InstanceId == Guid.Empty;
		var stop = current != null && (!legacy || (original.Background && alive));
		var force = OperatingSystem.IsWindows() && alive;
		var owner = original.Background ? "Started in the background by Orchestra open" : "Started as a foreground Portal";
		var detail = $"{owner} (PID {original.Pid}, {original.Url}). ";
		detail += current == null ? "Its control channel is not responding." :
			stop ? $"Stopping interrupts active workflows and shuts down its managed services for all windows. Running workflows: {current.RunningExecutions?.ToString() ?? "unknown"}." :
			legacy && !original.Background ? "This older foreground Portal does not support graceful shutdown from another window." :
			"This window could not verify the process managing this older Portal.";
		return new(stop, force, detail);
	}

	internal async Task StopAsync(CancellationToken token)
	{
		if (original.InstanceId != Guid.Empty) { await profile.StopConnectedAsync(original.InstanceId, token); return; }
		if (!original.Background || !OriginalIsAlive()) throw new InvalidOperationException(Changed);
		var reply = await profile.ContactPeerAsync(true, original.Pid, OriginalIsAlive, token);
		if (!Matches(reply) || reply!.State != "stopping") throw new InvalidOperationException("The original background Portal did not confirm shutdown.");
		await _peer!.WaitForExitAsync(token);
	}

	internal async Task ForceStopAsync(CancellationToken token)
	{
		if (!OperatingSystem.IsWindows() || !OriginalIsAlive()) throw new InvalidOperationException(Changed);
		var current = await profile.ContactAsync(false, token);
		if ((current != null && !Matches(current)) || !OriginalIsAlive()) throw new InvalidOperationException(Changed);
		// Only reachable after explicit native confirmation. Do not look up a process by port, name or PID here.
		_peer!.Kill(entireProcessTree: true);
		await _peer.WaitForExitAsync(token);
	}
	public void Dispose() => _peer?.Dispose();
}
