using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orchestra.Host.Hosting;

namespace Orchestra.Portal;

/// <summary>Local rendezvous keyed by the effective config path, which also owns the services/PID sidecar.</summary>
internal sealed class PortalProfile
{
	public string ConfigPath { get; }
	public string DirectoryPath { get; }
	public string PipeName { get; }
	public string StartupLog => Path.Combine(DirectoryPath, "last-start.log");

	public PortalProfile(string configPath, string? stateRoot = null)
	{
		ConfigPath = Path.GetFullPath(configPath);
		var root = Path.GetFullPath(stateRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Orchestra", "portals"));
		var identity = root + "\n" + ConfigPath;
		if (OperatingSystem.IsWindows()) identity = identity.ToUpperInvariant();
		var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
		DirectoryPath = Path.Combine(root, hash);
		var socket = Path.Combine(DirectoryPath, "portal.sock");
		// Unix pipe names otherwise get a TMPDIR-dependent prefix; macOS sockaddr_un paths
		// can be only 103 bytes. A shortcut and a terminal need the same endpoint.
		PipeName = OperatingSystem.IsWindows() ? "orchestra-portal-" + hash :
			Encoding.UTF8.GetByteCount(socket) <= 100 ? socket : "/tmp/orchestra-portal-" + hash + ".sock";
	}
	public static PortalProfile Current() => new(OrchestraConfigLoader.ResolveConfigPath() ?? OrchestraConfigLoader.GetDefaultConfigPath());
	public void EnsureDirectory()
	{
		if (OperatingSystem.IsWindows()) Directory.CreateDirectory(DirectoryPath);
		else Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
	}
	public FileStream? TryLock(string name)
	{
		EnsureDirectory();
		// Do not unlink live locks: on Unix a replacement inode could have a second owner.
		try { return new FileStream(Path.Combine(DirectoryPath, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
		catch (IOException) { return null; }
	}

	public Task<PortalInstanceInfo?> ContactAsync(bool stop, CancellationToken token) =>
		ExchangeAsync([stop ? (byte)2 : (byte)1], token);

	internal async Task<string?> LaunchPageAsync(PortalInstanceInfo host, CancellationToken token)
	{
		if (!host.SupportsWindowSessions) return null; // older host: its ordinary dashboard still opens
		var reply = await ExchangeAsync([4, .. host.InstanceId.ToByteArray()], token);
		if (reply?.InstanceId != host.InstanceId || reply.Url != host.Url || reply.LaunchPage is not { } page || !InboxLaunchPages.IsLaunchPage(this, page))
			throw new InvalidOperationException("The local Portal could not start a window session. Reopen Orchestra.");
		return page;
	}

	// 0.16 understands only status and background stop, with no instance GUID on the wire.
	// Check the OS peer of THIS connected pipe before writing even one stop byte.
	internal Task<PortalInstanceInfo?> ContactPeerAsync(bool stop, int pid, Func<bool> stillOriginal, CancellationToken token) =>
		ExchangeAsync([stop ? (byte)2 : (byte)1], token, pipe => PortalPipePeer.ProcessId(pipe) == pid && stillOriginal());

	/// <summary>Requested only after a desktop user confirms. The server compares the identity, not just the profile/port.</summary>
	public async Task StopConnectedAsync(Guid instanceId, CancellationToken token)
	{
		if (instanceId == Guid.Empty) throw new InvalidOperationException("This Portal predates desktop shutdown. Stop it in its terminal.");
		var reply = await ExchangeAsync([3, .. instanceId.ToByteArray()], token);
		if (reply?.InstanceId != instanceId || reply.State != "stopping")
			throw new InvalidOperationException("The connected Portal is no longer available. Disconnect and reopen Orchestra to connect again.");

		// The lifetime owner releases this lock after host disposal (including afterStop hooks).
		// Another Portal may immediately replace it; never send a stop to that instance.
		while (true)
		{
			token.ThrowIfCancellationRequested();
			using (var released = TryLock("owner")) { if (released is not null) return; }
			var current = await ContactAsync(false, token);
			if (current is not null && current.InstanceId != instanceId) return;
			await Task.Delay(150, token);
		}
	}

	private async Task<PortalInstanceInfo?> ExchangeAsync(byte[] request, CancellationToken token, Func<NamedPipeClientStream, bool>? verifyPeer = null)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(2));
		using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		try
		{
			await pipe.ConnectAsync(200, deadline.Token);
			if (verifyPeer != null && !verifyPeer(pipe)) return null;
			await pipe.WriteAsync(request, deadline.Token);
			var header = new byte[4]; await pipe.ReadExactlyAsync(header, deadline.Token);
			var length = BinaryPrimitives.ReadInt32LittleEndian(header);
			if (length is < 1 or > 4096) throw new InvalidDataException("Invalid local Portal response.");
			var payload = new byte[length]; await pipe.ReadExactlyAsync(payload, deadline.Token);
			return JsonSerializer.Deserialize<PortalInstanceInfo>(payload) ?? throw new InvalidDataException("Missing Portal identity.");
		}
		catch (TimeoutException) { return null; }
		catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
		catch (IOException) { return null; }
	}

	public static string? LocalOrigin(string address)
	{
		// Kestrel may report the original wildcard notation rather than 0.0.0.0/[::].
		address = address.Replace("://*:", "://localhost:").Replace("://+:", "://localhost:");
		if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || !u.IsWellFormedOriginalString() || (u.Scheme != "http" && u.Scheme != "https") ||
			u.UserInfo.Length != 0 || u.AbsolutePath != "/" || u.Query.Length != 0 || u.Fragment.Length != 0 || u.Port == 0) return null;
		if (u.Host is "0.0.0.0" or "[::]") u = new UriBuilder(u) { Host = "localhost" }.Uri;
		return u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)
			? u.GetLeftPart(UriPartial.Authority) : null;
	}
}

internal sealed record PortalInstanceInfo(int Pid, string State, string? Url, bool Background, Guid InstanceId = default, int? RunningExecutions = null, bool SupportsWindowSessions = false, string? LaunchPage = null);

/// <summary>The OS releases both the ownership lock and pipe on exit, including a crash. No saved PID is trusted.</summary>
internal sealed class PortalInstance : IAsyncDisposable
{
	private readonly CancellationTokenSource _end = new();
	private FileStream? _owner;
	private Task? _server;
	private InboxLaunchPages? _windows;
	private volatile PortalInstanceInfo _info = new(Environment.ProcessId, "starting", null, false, Guid.NewGuid());
	public void Claim(PortalProfile profile, bool background, IHostApplicationLifetime lifetime, Func<int> runningExecutions, Orchestra.Host.Mcp.AuthenticationInbox inbox, Action<string, string>? showTerminalCode = null)
	{
		_owner = profile.TryLock("owner") ?? throw new InvalidOperationException("A Portal for this configuration is already running or starting. Use 'orchestra open' to reconnect.");
		_windows = new(profile, inbox);
		inbox.HasLocalLauncher = true;
		inbox.Sessions.ShowTerminalCode = background ? null : showTerminalCode;
		_info = _info with { Background = background, SupportsWindowSessions = true };
		_server = ServeAsync(NewPipe(profile.PipeName), profile.PipeName, lifetime, runningExecutions);
	}
	public void Ready(IEnumerable<string> addresses)
	{
		var url = addresses.Select(PortalProfile.LocalOrigin).FirstOrDefault(u => u is not null);
		var starting = _info;
		if (starting.State == "starting") Interlocked.CompareExchange(ref _info, starting with { State = "ready", Url = url }, starting);
	}
	private static NamedPipeServerStream NewPipe(string name) => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
	private async Task ServeAsync(NamedPipeServerStream firstPipe, string name, IHostApplicationLifetime lifetime, Func<int> runningExecutions)
	{
		// On Unix Disconnect drops only the accepted connection. Disposing the last instance
		// between requests would unlink the socket and drop clients already in the accept queue.
		using var unixListener = OperatingSystem.IsWindows() ? null : firstPipe;
		NamedPipeServerStream? first = firstPipe;
		while (!_end.IsCancellationRequested)
		{
			using var windowsPipe = OperatingSystem.IsWindows() ? first ?? NewPipe(name) : null;
			var pipe = unixListener ?? windowsPipe!;
			first = null;
			var connected = false;
			try
			{
				await pipe.WaitForConnectionAsync(_end.Token);
				connected = true;
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_end.Token); timeout.CancelAfter(TimeSpan.FromSeconds(2));
				var cmd = new byte[1]; await pipe.ReadExactlyAsync(cmd, timeout.Token);
				if (cmd[0] is not (1 or 2 or 3 or 4)) continue;
				var stop = cmd[0] == 2 && _info.Background;
				string? page = null;
				if (cmd[0] is 3 or 4)
				{
					var id = new byte[16]; await pipe.ReadExactlyAsync(id, timeout.Token);
					var matches = new Guid(id) == _info.InstanceId;
					stop = cmd[0] == 3 && matches;
					if (cmd[0] == 4 && matches && _info is { State: "ready", Url: { } url }) page = _windows!.Create(url);
				}
				if (stop) _info = _info with { State = "stopping" };
				try
				{
					var payload = JsonSerializer.SerializeToUtf8Bytes(_info with { RunningExecutions = runningExecutions(), LaunchPage = page }); var header = new byte[4];
					BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
					await pipe.WriteAsync(header, timeout.Token); await pipe.WriteAsync(payload, timeout.Token); await pipe.FlushAsync(timeout.Token);
				}
				finally { if (stop) lifetime.StopApplication(); }
			}
			catch (OperationCanceledException) { /* shutdown or abandoned client */ }
			catch (IOException) { /* a launcher can disappear without affecting workflows */ }
			catch (UnauthorizedAccessException) { /* private handoff unavailable; never bypass access checks */ }
			finally { if (unixListener is not null && connected) unixListener.Disconnect(); }
		}
	}
	public async ValueTask DisposeAsync()
	{
		await _end.CancelAsync();
		try { if (_server is not null) await _server; }
		finally { _windows?.Dispose(); _owner?.Dispose(); _end.Dispose(); }
	}
}
