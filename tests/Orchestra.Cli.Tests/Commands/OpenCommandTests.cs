using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Orchestra.Portal;
using Xunit;

namespace Orchestra.Cli.Tests.Commands;

public sealed class OpenCommandTests : IAsyncLifetime
{
	private readonly string _dir = Directory.CreateTempSubdirectory("orchestra open test ").FullName;
	private string Config => Path.Combine(_dir, "orchestra.json");
	private string _url = "";
	public Task InitializeAsync()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
		_url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
		WriteConfig(); return Task.CompletedTask;
	}
	private void WriteConfig() => File.WriteAllText(Config, JsonSerializer.Serialize(new { urls = _url, dataPath = Path.Combine(_dir, "data"), logLevel = "Warning" }));
	private void WithService(bool slow = false)
	{
		var script = Path.Combine(_dir, "server.cjs");
		File.WriteAllText(script, "require('node:fs').appendFileSync('starts.txt',process.pid+'\\n');setTimeout(()=>console.log('service-ready')," + (slow ? "2000" : "1") + ");setInterval(()=>{},10000);");
		File.WriteAllText(Path.Combine(_dir, "orchestra.services.json"), JsonSerializer.Serialize(new { services = new[] { new {
			name = "board", type = "process", command = "node", arguments = new[] { script }, workingDirectory = _dir, required = true, forceKill = true,
			readiness = new { stdoutPattern = "^service-ready$", timeoutSeconds = 12 }, ui = new { url = "http://localhost:5180", title = "Board" } } } }));
	}
	private Process Spawn(params string[] args)
	{
		var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var k in start.Environment.Keys.Where(k => k.StartsWith("ORCHESTRA_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(k);
		start.Environment["ORCHESTRA_CONFIG_PATH"] = Config;
		start.Environment["XDG_CONFIG_HOME"] = _dir;
		start.Environment["DOTNET_ENVIRONMENT"] = "Production"; start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
		start.Environment.Remove("ASPNETCORE_URLS"); start.Environment.Remove("DOTNET_URLS");
		start.ArgumentList.Add(typeof(Program).Assembly.Location);
		foreach (var arg in args) start.ArgumentList.Add(arg);
		return Process.Start(start)!;
	}
	private async Task<(int Exit, string Text)> Run(params string[] args)
	{
		using var p = Spawn(args); var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
		try { await Task.WhenAll(p.WaitForExitAsync(), stdout, stderr).WaitAsync(TimeSpan.FromSeconds(35)); }
		finally { if (!p.HasExited) { p.Kill(true); await p.WaitForExitAsync(); } }
		return (p.ExitCode, (await stdout + await stderr).Trim());
	}

	[Fact]
	public async Task ConcurrentColdStartsAndReopenShareOneHostAndOneService()
	{
		WithService(slow: true);
		var launches = await Task.WhenAll(Run("open", "--print-url", "--timeout", "25"), Run("open", "--print-url", "--timeout", "25"));
		launches.Should().AllSatisfy(r => { r.Exit.Should().Be(0, r.Text); r.Text.Should().Be(_url); });
		var profile = new PortalProfile(Config); var instance = await profile.ContactAsync(false, default);
		instance.Should().NotBeNull(); instance!.Background.Should().BeTrue();
		using var client = new HttpClient(); (await client.GetStringAsync(_url + "/api/portal/companions")).Should().Contain("\"state\":\"ready\"");
		(await Run("open", "--print-url")).Should().Be((0, _url));
		(await profile.ContactAsync(false, default))!.Pid.Should().Be(instance.Pid);
		var children = File.ReadAllLines(Path.Combine(_dir, "starts.txt")); children.Should().ContainSingle();
		using var service = Process.GetProcessById(int.Parse(children[0]));
		(await Run("open", "--stop")).Exit.Should().Be(0); await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
		(await profile.ContactAsync(false, default)).Should().BeNull();
	}

	[Fact]
	public async Task UnixPortalAcceptsAQueuedStatusRequestAfterAnAbandonedConnection()
	{
		// Unix queues connections on one shared listener; Windows named-pipe instances do not.
		if (OperatingSystem.IsWindows()) return;
		(await Run("open", "--print-url")).Should().Be((0, _url));
		var profile = new PortalProfile(Config);
		NamedPipeClientStream Connect() => new(".", profile.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		using var queued = Connect();
		using (var abandoned = Connect())
		{
			await abandoned.ConnectAsync(timeout.Token);
			await queued.ConnectAsync(timeout.Token);
			await queued.WriteAsync(new byte[] { 1 }, timeout.Token); // status; no request on the first connection
		}
		var header = new byte[4];
		await queued.ReadExactlyAsync(header, timeout.Token);
		var size = BinaryPrimitives.ReadInt32LittleEndian(header);
		size.Should().BeInRange(1, 4096);
		var payload = new byte[size];
		await queued.ReadExactlyAsync(payload, timeout.Token);
		JsonSerializer.Deserialize<PortalInstanceInfo>(payload)!.Url.Should().Be(_url);
	}

	[Fact]
	public async Task ShortcutIsOptInAndNeverOverwritesAnExistingShortcut()
	{
		var dest = Path.Combine(_dir, "My Applications");
		var first = await Run("open", "--install-shortcut", "--shortcut-dir", dest, "--config", Config);
		first.Exit.Should().Be(0, first.Text); Path.GetDirectoryName(first.Text).Should().Be(dest);
		(File.Exists(first.Text) || Directory.Exists(first.Text)).Should().BeTrue();
		var profile = new PortalProfile(Config);
		if (!OperatingSystem.IsMacOS())
		{
			var asset = OperatingSystem.IsWindows() ? "orchestra.ico" : "orchestra-192.png";
			var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons", asset));
			var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
			var cached = Path.Combine(profile.DirectoryPath, $"{Path.GetFileNameWithoutExtension(asset)}-{hash}{Path.GetExtension(asset)}");
			(await File.ReadAllBytesAsync(cached)).Should().Equal(bytes, "the shortcut must reference a stable copy of this artwork across tool updates");
		}
		(await Run("open", "--install-shortcut", "--shortcut-dir", dest)).Exit.Should().Be(1);
		(await profile.ContactAsync(false, default)).Should().BeNull("installing a shortcut must not start a host");
	}

	[Fact]
	public async Task RequiredServiceFailureDoesNotOpenAWindowOrLeaveAnOwner()
	{
		File.WriteAllText(Path.Combine(_dir, "orchestra.services.json"), """{"services":[{"type":"process","name":"missing-board","command":"orchestra-fixture-not-installed","required":true}]}""");
		var result = await Run("open", "--print-url", "--timeout", "10");
		result.Exit.Should().Be(1);
		var profile = new PortalProfile(Config);
		// Spectre wraps long paths to the terminal width, including when output is redirected in CI.
		result.Text.ReplaceLineEndings("").Should().Contain(profile.StartupLog);
		File.ReadAllText(profile.StartupLog).Should().Contain("missing-board");
		(await profile.ContactAsync(false, default)).Should().BeNull();
	}

	[Fact]
	public async Task ColdLauncherDoesNotAdoptLiveChildrenOfAnOlderHostOnADifferentPort()
	{
		var start = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true };
		start.ArgumentList.Add("-e"); start.ArgumentList.Add("setInterval(()=>{},10000)");
		using var service = Process.Start(start)!;
		try
		{
			File.WriteAllText(Path.Combine(_dir, ".orchestra.pids.json"), JsonSerializer.Serialize(new { processes = new { board = new { processId = service.Id, startTimeUtc = service.StartTime.ToUniversalTime() } } }));
			var result = await Run("open", "--print-url"); result.Exit.Should().Be(1); result.Text.Should().Contain("unidentified host");
			service.HasExited.Should().BeFalse();
		}
		finally { if (!service.HasExited) { service.Kill(true); await service.WaitForExitAsync(); } }
	}

	[Fact]
	public async Task AForeignListenerIsNotReusedAndNoServiceIsStarted()
	{
		using var occupied = new TcpListener(IPAddress.Loopback, 0); occupied.Start();
		_url = $"http://127.0.0.1:{((IPEndPoint)occupied.LocalEndpoint).Port}"; WriteConfig(); WithService();
		var result = await Run("open", "--print-url"); result.Exit.Should().Be(1); result.Text.Should().Contain("already in use");
		File.Exists(Path.Combine(_dir, "starts.txt")).Should().BeFalse();
	}

	[Fact]
	public async Task AttachesToForegroundHostButDoesNotOwnItsShutdown()
	{
		using var portal = Spawn("portal", "--urls", "http://127.0.0.1:0");
		var stdout = portal.StandardOutput.ReadToEndAsync(); var stderr = portal.StandardError.ReadToEndAsync();
		try
		{
			var profile = new PortalProfile(Config);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); PortalInstanceInfo? instance;
			do { instance = await profile.ContactAsync(false, timeout.Token); if (instance?.State != "ready") await Task.Delay(50, timeout.Token); } while (instance?.State != "ready");
			(await Run("open", "--print-url")).Should().Be((0, instance.Url!));
			(await Run("open", "--stop")).Exit.Should().Be(1); portal.HasExited.Should().BeFalse();
		}
		finally { if (!portal.HasExited) portal.Kill(true); await portal.WaitForExitAsync(); await Task.WhenAll(stdout, stderr); }
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ConfirmedDesktopStopTargetsExactlyTheConnectedHostAndRunsItsShutdownHooks(bool background)
	{
		var marker = Path.Combine(_dir, "stopped");
		var hook = Path.Combine(_dir, "after-stop.cjs");
		File.WriteAllText(hook, "require('node:fs').writeFileSync(process.argv[2], 'graceful');");
		File.WriteAllText(Path.Combine(_dir, "orchestra.services.json"), JsonSerializer.Serialize(new { services = new[] { new {
			name = "shutdown-marker", type = "command", command = "node", arguments = new[] { hook, marker }, runAt = "afterStop" } } }));
		using var foreground = background ? null : Spawn("portal");
		var stdout = foreground?.StandardOutput.ReadToEndAsync(); var stderr = foreground?.StandardError.ReadToEndAsync();
		try
		{
			if (background) (await Run("open", "--print-url")).Exit.Should().Be(0);
			var profile = new PortalProfile(Config);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); PortalInstanceInfo? instance;
			do { instance = await profile.ContactAsync(false, timeout.Token); if (instance?.State != "ready") await Task.Delay(50, timeout.Token); } while (instance?.State != "ready");
			instance.InstanceId.Should().NotBeEmpty(); instance.RunningExecutions.Should().Be(0);
			Func<Task> staleWindow = () => profile.StopConnectedAsync(Guid.NewGuid(), timeout.Token);
			await staleWindow.Should().ThrowAsync<InvalidOperationException>();
			(await profile.ContactAsync(false, timeout.Token))!.State.Should().Be("ready");
			await profile.StopConnectedAsync(instance.InstanceId, timeout.Token);
			File.ReadAllText(marker).Should().Be("graceful");
			(await profile.ContactAsync(false, timeout.Token)).Should().BeNull();
			if (foreground is not null) { await foreground.WaitForExitAsync(timeout.Token); foreground.ExitCode.Should().Be(0); }
		}
		finally
		{
			if (foreground is not null) { if (!foreground.HasExited) foreground.Kill(true); await foreground.WaitForExitAsync(); await Task.WhenAll(stdout!, stderr!); }
		}
	}

	public async Task DisposeAsync()
	{
		var profile = new PortalProfile(Config);
		try { await Run("open", "--stop", "--timeout", "10"); }
		finally
		{
			Directory.Delete(_dir, true);
			if (Directory.Exists(profile.DirectoryPath)) Directory.Delete(profile.DirectoryPath, true);
		}
	}
}
