using Azure.Identity;
using Microsoft.Identity.Client;
using Mofta7;
using Mofta7.Entra;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

public sealed record InboxAccount(string Id, string Display);

public interface IInboxIdentity
{
	InboxAccount? SelectedAccount(RemoteMcp server);
	Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token);
	Task ConnectAsync(RemoteMcp server, CancellationToken token);
}

/// <summary>Compatibility for custom host identities whose token is owned by the transport.</summary>
internal sealed class HostIdentity(IInboxIdentity identity, RemoteMcp server) : IInteractiveProvider
{
	public string Partition { get; } = InboxMapping.Connection(server);
	public TokenTarget Target { get; } = new(server.Name, new(server.Endpoint), server.Auth!.Scopes);
	public ValueTask<Account?> GetAccountAsync(CancellationToken ct) => ValueTask.FromResult<Account?>(
		identity.SelectedAccount(server) is { } account ? new(account.Id, account.Display) : null);

	public async ValueTask<Account> SignInAsync(CancellationToken ct)
	{
		await identity.ConnectAsync(server, ct).ConfigureAwait(false);
		return await GetAccountAsync(ct).ConfigureAwait(false) ?? throw new Mofta7Exception(AuthError.InteractionRequired);
	}

	public async ValueTask<Account> VerifyAsync(Account expected, CancellationToken ct)
	{
		try
		{
			var verified = await identity.CheckSilentAsync(server, ct).ConfigureAwait(false);
			return new(verified.Id, verified.Display);
		}
		catch (Exception ex) when (ex is not Mofta7Exception && AuthFailure.RequiresInteraction(ex)) { throw new Mofta7Exception(AuthError.InteractionRequired); }
	}

	public ValueTask<BearerToken> AcquireSilentAsync(Account account, CancellationToken ct) =>
		throw new Mofta7Exception(AuthError.InteractionUnavailable);
}

/// <summary>Translate safe provider classifications to the established Portal and engine contract.</summary>
internal sealed class AuthFailure(string state, string? code = null, string? correlation = null, string? instruction = null)
	: McpAdmissionException(instruction ?? $"Managed MCP authentication: {state}{(code is null ? "" : $" ({code})")}.")
{
	internal string State { get; } = state;
	internal string? Code { get; } = code;
	internal string? Correlation { get; } = correlation;
	internal static bool IsIdentityFailure(Exception ex) => Chain(ex).Any(e => e is AuthFailure or Mofta7Exception or AuthenticationFailedException or MsalException);
	internal static bool RequiresInteraction(Exception ex) => IsIdentityFailure(ex) && From(ex).State == "SignInRequired";

	internal static string Label(AuthError error) => error switch
	{
		AuthError.InteractionRequired => "SignInRequired",
		AuthError.InteractionCancelled => "SignInCancelled",
		AuthError.Revoked => "AdmissionChanged",
		_ => error.ToString()
	};

	internal static AuthFailure From(Exception ex)
	{
		if (Chain(ex).OfType<AuthFailure>().FirstOrDefault() is { } known)
			return known;
		var failure = Chain(ex).OfType<Mofta7Exception>().FirstOrDefault() ?? EntraProvider.Classify(ex);
		return new(Label(failure.Error), failure.ProviderCode is { } n ? $"AADSTS{n}" : null, failure.CorrelationId?.ToString());
	}

	private static IEnumerable<Exception> Chain(Exception ex)
	{
		for (Exception? e = ex; e is not null; e = e.InnerException)
			yield return e;
	}
}
