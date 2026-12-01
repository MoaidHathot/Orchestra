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

	public async Task<PortalInstanceInfo?> ContactAsync(bool stop, CancellationToken token)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(2));
		using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		try
		{
			await pipe.ConnectAsync(200, deadline.Token);
			await pipe.WriteAsync(new byte[] { stop ? (byte)2 : (byte)1 }, deadline.Token);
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

internal sealed record PortalInstanceInfo(int Pid, string State, string? Url, bool Background);

/// <summary>The OS releases both the ownership lock and pipe on exit, including a crash. No saved PID is trusted.</summary>
internal sealed class PortalInstance : IAsyncDisposable
{
	private readonly CancellationTokenSource _end = new();
	private FileStream? _owner;
	private Task? _server;
	private volatile PortalInstanceInfo _info = new(Environment.ProcessId, "starting", null, false);
	public void Claim(PortalProfile profile, bool background, IHostApplicationLifetime lifetime)
	{
		_owner = profile.TryLock("owner") ?? throw new InvalidOperationException("A Portal for this configuration is already running or starting. Use 'orchestra open' to reconnect.");
		_info = _info with { Background = background };
		_server = ServeAsync(NewPipe(profile.PipeName), profile.PipeName, lifetime);
	}
	public void Ready(IEnumerable<string> addresses)
	{
		var url = addresses.Select(PortalProfile.LocalOrigin).FirstOrDefault(u => u is not null);
		_info = _info with { State = "ready", Url = url };
	}
	private static NamedPipeServerStream NewPipe(string name) => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
	private async Task ServeAsync(NamedPipeServerStream firstPipe, string name, IHostApplicationLifetime lifetime)
	{
		NamedPipeServerStream? first = firstPipe;
		while (!_end.IsCancellationRequested)
		{
			using var pipe = first ?? NewPipe(name); first = null;
			try
			{
				await pipe.WaitForConnectionAsync(_end.Token);
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_end.Token); timeout.CancelAfter(TimeSpan.FromSeconds(2));
				var cmd = new byte[1]; await pipe.ReadExactlyAsync(cmd, timeout.Token);
				if (cmd[0] is not (1 or 2)) continue;
				var stop = cmd[0] == 2 && _info.Background;
				if (stop) _info = _info with { State = "stopping" };
				var payload = JsonSerializer.SerializeToUtf8Bytes(_info); var header = new byte[4];
				BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
				await pipe.WriteAsync(header, timeout.Token); await pipe.WriteAsync(payload, timeout.Token); await pipe.FlushAsync(timeout.Token);
				if (stop) lifetime.StopApplication();
			}
			catch (OperationCanceledException) { /* shutdown or abandoned client */ }
			catch (IOException) { /* a launcher can disappear without affecting workflows */ }
		}
	}
	public async ValueTask DisposeAsync()
	{
		await _end.CancelAsync();
		try { if (_server is not null) await _server; }
		finally { _owner?.Dispose(); _end.Dispose(); }
	}
}
