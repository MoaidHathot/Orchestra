using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Host.Mcp;

namespace Orchestra.Host.Api;

public static class AuthenticationInboxApi
{
	public sealed record Response(string Group, string Decision);
	public sealed record AlertPreference(bool Enabled);
	public sealed record PairingAnswer(string RequestId, string Code);
	public sealed class ApprovalPreference { public required bool Enabled { get; init; } }
	private static readonly object Reviewer = new();
	private static string Origin(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}";
	private static bool Local(HttpContext http)
	{
		var peer = http.Connection.RemoteIpAddress; if (peer?.IsIPv4MappedToIPv6 == true) peer = peer.MapToIPv4();
		var host = http.Request.Host.Host.Trim('[', ']');
		return peer != null && IPAddress.IsLoopback(peer) && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
	}

	public static void MapAuthenticationInbox(this IEndpointRouteBuilder endpoints)
	{
		// Top-level form POST from the user's private launch document. No secret in a URL,
		// redirect or cookie (localhost cookies would also be sent to companion ports).
		endpoints.MapPost("/_orchestra/window-session", async (HttpContext http, AuthenticationInbox inbox) =>
		{
			var headers = http.Response.Headers;
			headers.CacheControl = "no-store"; headers["Referrer-Policy"] = "no-referrer"; headers.XFrameOptions = "DENY";
			headers["Cross-Origin-Opener-Policy"] = "same-origin"; headers["X-Content-Type-Options"] = "nosniff";
			var origin = Origin(http); var from = http.Request.Headers.Origin;
			var dest = http.Request.Headers["Sec-Fetch-Dest"];
			if (!inbox.HasLocalLauncher || !Local(http) || (from.Count > 0 && from != "null" && from != origin) || (dest.Count > 0 && dest != "document")) return Results.StatusCode(StatusCodes.Status403Forbidden);
			if (http.Request.ContentLength is not (>= 1 and <= 256) || http.Request.ContentType?.Split(';')[0] != "application/x-www-form-urlencoded") return Results.BadRequest();
			var form = await http.Request.ReadFormAsync(http.RequestAborted);
			if (form["ticket"].Count != 1 || inbox.Sessions.Redeem(form["ticket"][0], origin) is not { } session)
				return Results.Content("This Orchestra launch has expired. Reopen Orchestra from its launcher.", "text/plain", statusCode: 401);
			// session is exactly 64 generated hex characters. Script and storage are scoped to this origin and tab.
			var nonce = Guid.NewGuid().ToString("N");
			headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'nonce-{nonce}'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
			return Results.Content($"<!doctype html><meta charset=utf-8><title>Orchestra</title><script nonce=\"{nonce}\">try{{sessionStorage.setItem('orchestra.inbox.session','{session}')}}finally{{location.replace('/')}}</script><a href='/'>Open Orchestra</a>", "text/html; charset=utf-8");
		});
		var group = endpoints.MapGroup("/api/auth-inbox");
		group.AddEndpointFilter(async (invocation, next) =>
		{
			var http = invocation.HttpContext;
			http.Response.Headers.CacheControl = "no-store";
			var origin = http.Request.Headers.Origin;
			if (!Local(http) || (origin.Count > 0 && !string.Equals(origin.ToString(), Origin(http), StringComparison.OrdinalIgnoreCase)))
				return Results.StatusCode(StatusCodes.Status403Forbidden);
			return await next(invocation);
		});
		// Only anonymous, non-identifying notice metadata is published to the dashboard.
		group.MapGet("/notice", (AuthenticationInbox inbox, string? instance, long? after) => Results.Ok(new { inbox.Enabled, inbox.Instance, terminalPairing = inbox.Sessions.CanPairInTerminal, notices = inbox.NoticesSince(instance, after ?? 0) }));
		var pairing = group.MapGroup("/pairing");
		pairing.AddEndpointFilter(async (invocation, next) =>
		{
			var http = invocation.HttpContext;
			if (http.Request.Headers.Origin.Count != 1 || http.Request.Headers.Origin != Origin(http)) return Results.StatusCode(StatusCodes.Status403Forbidden);
			if (!http.RequestServices.GetRequiredService<AuthenticationInbox>().Sessions.CanPairInTerminal) return Results.NotFound();
			return await next(invocation);
		});
		pairing.MapPost("", (HttpContext http, AuthenticationInbox inbox) =>
			inbox.Sessions.BeginPairing(Origin(http)) is { } id ? Results.Ok(new { requestId = id }) : Results.StatusCode(StatusCodes.Status429TooManyRequests));
		pairing.MapPost("/redeem", (PairingAnswer answer, HttpContext http, AuthenticationInbox inbox) =>
			inbox.Sessions.CompletePairing(answer.RequestId, answer.Code, Origin(http)) is { } session ? Results.Ok(new { session }) : Results.Unauthorized());
		var control = group.MapGroup("");
		control.AddEndpointFilter(async (invocation, next) =>
		{
			var http = invocation.HttpContext;
			var inbox = (AuthenticationInbox)http.RequestServices.GetService(typeof(AuthenticationInbox))!;
			var reviewer = inbox.Sessions.Reviewer(http.Request.Headers["X-Orchestra-Inbox-Session"], Origin(http)) ?? inbox.LegacyReviewer(http.Request.Headers["X-Orchestra-Operator-Key"].ToString());
			if (reviewer is null) return Results.Unauthorized();
			http.Items[Reviewer] = reviewer; return await next(invocation);
		});
		control.MapGet("", (AuthenticationInbox inbox, McpManager manager, long? before) => Results.Ok(inbox.Snapshot(before ?? long.MaxValue) with
		{
			ConnectionsOutsideInbox = manager.GlobalMcps.Where(m => m is not Engine.RemoteMcp { Auth.ApprovalInbox: true })
				.Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
		}));
		control.MapPut("/auto-approve", (ApprovalPreference preference, AuthenticationInbox inbox, HttpContext http) =>
		{
			inbox.SetAutoApprove(preference.Enabled, (string)http.Items[Reviewer]!);
			return Results.NoContent();
		});
		control.MapGet("/attention", (AuthenticationInbox inbox, string? instance, long? after) => Results.Ok(inbox.Attention(instance, after ?? 0)));
		control.MapGet("/runs/{runId}/pending", (string runId, AuthenticationInbox inbox) => Results.Ok(inbox.PendingForRun(runId)));
		control.MapGet("/notifications", (DesktopInboxAlerts alerts) => Results.Ok(alerts.Status));
		control.MapPost("/notifications", (AlertPreference preference, DesktopInboxAlerts alerts) => Results.Ok(alerts.Configure(preference.Enabled)));
		control.MapPost("/notifications/test", async (DesktopInboxAlerts alerts, CancellationToken token) => Results.Ok(await alerts.TestAsync(token)));
		control.MapPost("/{id}/decision", async (string id, Response response, AuthenticationInbox inbox, HttpContext http, CancellationToken token) =>
			await inbox.DecideAsync(id, response.Group, response.Decision, token, (string)http.Items[Reviewer]!) ? Results.NoContent() : Results.Conflict());
		control.MapDelete("/rules/{id}", (string id, AuthenticationInbox inbox, HttpContext http) => inbox.Revoke(id, (string)http.Items[Reviewer]!) ? Results.NoContent() : Results.NotFound());
	}
}
