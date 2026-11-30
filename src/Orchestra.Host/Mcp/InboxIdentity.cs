using System.Text.Json;
using Azure.Identity;
using Microsoft.Identity.Client;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

public sealed record InboxAccount(string Id, string Display);

public interface IInboxIdentity
{
	InboxAccount? SelectedAccount(RemoteMcp server);
	Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token);
	Task ConnectAsync(RemoteMcp server, CancellationToken token);
}

/// <summary>Only these safe classifications cross the inbox boundary. Never persist an SDK response body or exception message.</summary>
internal sealed class AuthFailure(string state, string? code = null, string? correlation = null, string? instruction = null)
	: McpAdmissionException(instruction ?? $"Managed MCP authentication: {state}{(code is null ? "" : $" ({code})")}.")
{
	internal string State { get; } = state;
	internal string? Code { get; } = code;
	internal string? Correlation { get; } = correlation;
	internal static bool IsIdentityFailure(Exception ex) => Chain(ex).Any(e => e is AuthFailure or AuthenticationFailedException or MsalException);
	internal static AuthFailure From(Exception ex)
	{
		var chain = Chain(ex).ToArray();
		var msal = chain.OfType<MsalServiceException>().FirstOrDefault();
		var correlation = Guid.TryParse(msal?.CorrelationId, out var guid) ? guid.ToString() : null;
		if (msal?.ResponseBody is { Length: > 0 } body)
		{
			try
			{
				using var doc = JsonDocument.Parse(body);
				if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error_codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
					foreach (var code in codes.EnumerateArray())
						if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var n) && n is 53000 or 53001 or 53002 or 53003 or 53009 or 530084)
							return new("PolicyBlocked", $"AADSTS{n}", correlation);
			}
			catch (JsonException) { }
		}
		return chain.OfType<AuthFailure>().FirstOrDefault() ?? new(chain.Any(e => e is AuthenticationRequiredException) ? "SignInRequired" : "AuthenticationFailed", correlation: correlation);
	}
	private static IEnumerable<Exception> Chain(Exception ex)
	{
		for (Exception? e = ex; e is not null; e = e.InnerException) yield return e;
	}
}
