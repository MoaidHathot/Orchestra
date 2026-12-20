using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Orchestra.Host.Mcp;

/// <summary>Optional out-of-process notifications independent of the protected MCP and the operator's browser.</summary>
internal sealed partial class InboxNotifications : BackgroundService
{
	private readonly AuthenticationInbox _inbox;
	private readonly ILogger<InboxNotifications> _logger;
	private readonly string? _destination;
	private readonly Func<HttpMessageHandler> _handler;
	public InboxNotifications(AuthenticationInbox inbox, ILogger<InboxNotifications> logger) : this(inbox, logger,
		Environment.GetEnvironmentVariable("ORCHESTRA_AUTH_INBOX_WEBHOOK"), () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }
	internal InboxNotifications(AuthenticationInbox inbox, ILogger<InboxNotifications> logger, string? destination, Func<HttpMessageHandler> handler)
	{ _inbox = inbox; _logger = logger; _destination = destination; _handler = handler; }
	private readonly Channel<InboxAlert> _queue = Channel.CreateBounded<InboxAlert>(128);
	// Subscribe synchronously: hosted triggers can run before a BackgroundService worker is scheduled.
	public override Task StartAsync(CancellationToken token)
	{
		if (!string.IsNullOrWhiteSpace(_destination)) _inbox.Notification += Enqueue;
		return base.StartAsync(token);
	}
	private void Enqueue(InboxAlert alert) { if (!_queue.Writer.TryWrite(alert)) LogDeliveryFailed(_logger, alert.RequestId); }
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(_destination)) return;
			if (!Uri.TryCreate(_destination, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
			{ LogInvalidDestination(_logger); return; }
			using var http = new HttpClient(_handler()) { Timeout = TimeSpan.FromSeconds(5) };
			await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
			{
				try
				{
					using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(alert) };
					using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stoppingToken);
					if (!response.IsSuccessStatusCode) LogDeliveryFailed(_logger, alert.RequestId);
				}
				catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !stoppingToken.IsCancellationRequested)
				{ LogDeliveryFailed(_logger, alert.RequestId); }
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
		finally { _inbox.Notification -= Enqueue; }
	}
	[LoggerMessage(6901, LogLevel.Warning, "Invalid authentication inbox webhook; configure an absolute HTTPS destination.")]
	private static partial void LogInvalidDestination(ILogger logger);
	[LoggerMessage(6902, LogLevel.Warning, "Could not deliver authentication inbox notification for {RequestId}; the local audit is retained.")]
	private static partial void LogDeliveryFailed(ILogger logger, string requestId);
}
