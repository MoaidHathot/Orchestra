using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orchestra.Host.Mcp;

namespace Orchestra.Host.Api;

public static class AuthenticationInboxApi
{
	public sealed record Response(string Group, string Decision);

	public static void MapAuthenticationInbox(this IEndpointRouteBuilder endpoints)
	{
		var group = endpoints.MapGroup("/api/auth-inbox");
		group.AddEndpointFilter(async (invocation, next) =>
		{
			var http = invocation.HttpContext;
			http.Response.Headers.CacheControl = "no-store";
			var address = http.Connection.RemoteIpAddress;
			if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
			var host = http.Request.Host.Host.Trim('[', ']');
			var origin = http.Request.Headers.Origin;
			if (address is null || !IPAddress.IsLoopback(address) ||
				!(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)) ||
				(origin.Count > 0 && !string.Equals(origin.ToString(), $"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase)))
				return Results.StatusCode(StatusCodes.Status403Forbidden);
			return await next(invocation);
		});
		// Only anonymous, non-identifying notice metadata is published to the dashboard.
		group.MapGet("/notice", (AuthenticationInbox inbox, string? instance, long? after) => Results.Ok(new { inbox.Enabled, inbox.Instance, notices = inbox.NoticesSince(instance, after ?? 0) }));
		var control = group.MapGroup("");
		control.AddEndpointFilter(async (invocation, next) =>
		{
			var inbox = (AuthenticationInbox)invocation.HttpContext.RequestServices.GetService(typeof(AuthenticationInbox))!;
			return inbox.Verify(invocation.HttpContext.Request.Headers["X-Orchestra-Operator-Key"].ToString())
				? await next(invocation) : Results.Unauthorized();
		});
		control.MapGet("", (AuthenticationInbox inbox, long? before) => Results.Ok(inbox.Snapshot(before ?? long.MaxValue)));
		control.MapPost("/{id}/decision", async (string id, Response response, AuthenticationInbox inbox, CancellationToken token) =>
			await inbox.DecideAsync(id, response.Group, response.Decision, token) ? Results.NoContent() : Results.Conflict());
		control.MapDelete("/rules/{id}", (string id, AuthenticationInbox inbox) => inbox.Revoke(id) ? Results.NoContent() : Results.NotFound());
	}
}
