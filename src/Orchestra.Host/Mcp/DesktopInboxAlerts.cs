using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orchestra.Host.Hosting;

namespace Orchestra.Host.Mcp;

internal sealed record DesktopAlertStatus(bool Available, bool Enabled, string? Problem);
internal interface IInboxDesktopSender
{
	bool Available { get; }
	Task<string?> SendAsync(string kind, CancellationToken token);
}

internal sealed class WindowsInboxSender : IInboxDesktopSender
{
	private readonly string _helper = Path.Combine(AppContext.BaseDirectory, "desktop", "windows", "Orchestra.Desktop.Windows.dll");
	private readonly string _config = Path.GetFullPath(OrchestraConfigLoader.ResolveConfigPath() ?? OrchestraConfigLoader.GetDefaultConfigPath());
	public bool Available => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && Environment.UserInteractive && File.Exists(_helper);
	public async Task<string?> SendAsync(string kind, CancellationToken token)
	{
		var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
		var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true };
		foreach (var arg in new[] { _helper, "--inbox-notification", _config, kind }) start.ArgumentList.Add(arg);
		using var child = Process.Start(start) ?? throw new InvalidOperationException("Notification helper did not start.");
		using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromSeconds(10));
		try { await child.WaitForExitAsync(limit.Token); }
		catch (OperationCanceledException) { if (!child.HasExited) child.Kill(); throw; }
		return child.ExitCode switch { 0 => null, 2 => "blocked", _ => "delivery" };
	}
}

/// <summary>Profile-local, opt-in host delivery. An inbox event never waits for the shell or for a dashboard poll.</summary>
internal sealed partial class DesktopInboxAlerts(AuthenticationInbox inbox, OrchestrationHostOptions options, IInboxDesktopSender sender, ILogger<DesktopInboxAlerts> logger) : BackgroundService
{
	private readonly string _marker = Path.Combine(options.DataPath, "authentication-inbox", "desktop-alerts.enabled");
	private readonly Channel<(int Revision, string Kind)> _queue = Channel.CreateBounded<(int, string)>(128);
	private readonly Lock _gate = new();
	private bool _enabled;
	private int _revision;
	private string? _problem;
	internal DesktopAlertStatus Status { get { lock (_gate) return new(sender.Available, _enabled, _problem); } }
	public override Task StartAsync(CancellationToken token)
	{
		lock (_gate) _enabled = sender.Available && File.Exists(_marker);
		inbox.Notification += Enqueue;
		return base.StartAsync(token);
	}
	private void Enqueue(InboxAlert alert)
	{
		lock (_gate)
		{
			if (!_enabled) return;
			var kind = alert.State switch { "AwaitingApproval" => "approval", "AwaitingSignIn" => "sign-in", _ => "failure" };
			if (!_queue.Writer.TryWrite((_revision, kind))) { _problem = "delivery"; LogFailed(logger, "queue full"); }
		}
	}
	internal DesktopAlertStatus Configure(bool enabled)
	{
		lock (_gate)
		{
			if (!sender.Available) return Status;
			try
			{
				if (enabled) { Directory.CreateDirectory(Path.GetDirectoryName(_marker)!); using var f = File.Create(_marker); }
				else if (File.Exists(_marker)) File.Delete(_marker);
				_enabled = enabled; _revision++; _problem = null;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _problem = "preference"; LogFailed(logger, "save preference"); }
			return Status;
		}
	}
	internal async Task<DesktopAlertStatus> TestAsync(CancellationToken token)
	{
		int revision;
		lock (_gate) { if (!_enabled || !sender.Available) return Status; revision = _revision; }
		await DeliverAsync(revision, "test", token); return Status;
	}
	private async Task DeliverAsync(int revision, string kind, CancellationToken token)
	{
		lock (_gate) { if (!_enabled || revision != _revision) return; }
		string? issue;
		try { issue = await sender.SendAsync(kind, token); }
		catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException) { issue = "delivery"; }
		lock (_gate) { if (revision == _revision) _problem = issue; }
		if (issue != null) LogFailed(logger, issue);
	}
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		try { await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken)) await DeliverAsync(item.Revision, item.Kind, stoppingToken); }
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
		finally { inbox.Notification -= Enqueue; }
	}
	[LoggerMessage(6903, LogLevel.Warning, "Authentication inbox desktop notification: {Reason}. The inbox retains the request.")]
	private static partial void LogFailed(ILogger logger, string reason);
}
