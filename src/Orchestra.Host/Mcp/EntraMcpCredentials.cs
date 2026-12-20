using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Mofta7;
using Mofta7.Entra;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

/// <summary>Maps named MCP connections to Mofta7. The CLI and host share the original protected SDK namespace.</summary>
public sealed class EntraMcpCredentials : IInboxIdentity
{
	private readonly ConcurrentDictionary<string, Connection> _connections = new(StringComparer.Ordinal);
	private readonly string _directory;
	private readonly Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> _create;
	private sealed record Connection(EntraProvider Provider, TokenSource Source);

	public EntraMcpCredentials() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"Orchestra", "mcp-auth"), options => new(options))
	{ }

	internal EntraMcpCredentials(string directory, Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> create)
	{
		_directory = directory;
		_create = create;
	}

	private Connection For(RemoteMcp server)
	{
		EntraMcpAuth.ValidateManagedConnection(server);
		var auth = server.Auth ?? throw new ArgumentException($"MCP '{server.Name}' has no Entra configuration.");
		return _connections.GetOrAdd(InboxMapping.Connection(server), _ =>
		{
			var target = new TokenTarget(server.Name, new Uri(server.Endpoint), auth.Scopes);
			var provider = new EntraProvider(target, new(auth.TenantId, auth.ClientId, "Orchestra")
			{
				RedirectUri = new Uri(auth.RedirectUri),
				ProtectedCacheDirectory = _directory,
				// 0.19.x used the normalized endpoint but the original spelling of the redirect.
				CacheNameFactory = c => "Orchestra-MCP-" + Convert.ToHexStringLower(SHA256.HashData(
					JsonSerializer.SerializeToUtf8Bytes(new
					{
						Endpoint = c.Target.Endpoint.AbsoluteUri,
						c.TenantId,
						c.ClientId,
						auth.RedirectUri,
						Scopes = c.Target.Scopes
					})))
			}, _create);
			return new(provider, new(provider));
		});
	}

	internal TokenSource Tokens(RemoteMcp server) => For(server).Source;

	public async Task ConnectAsync(RemoteMcp server, CancellationToken token)
	{
		try
		{ await Tokens(server).SignInAsync(token); }
		catch (Mofta7Exception ex) { throw AuthFailure.From(ex); }
	}

	public InboxAccount? SelectedAccount(RemoteMcp server) => For(server).Provider.SelectedAccount() is { } account
		? new(account.Id, account.DisplayName) : null;

	public async Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token)
	{
		var account = SelectedAccount(server) ?? throw new AuthFailure("SignInRequired");
		try
		{ await Tokens(server).GetTokenForAsync(account.Id, token); }
		catch (Mofta7Exception ex) { throw AuthFailure.From(ex); }
		return account;
	}

	internal TokenCredential OpenSilent(RemoteMcp server) => OpenForProxy(server, null);

	internal TokenCredential OpenForProxy(RemoteMcp server, AuthenticationInbox? inbox)
	{
		var source = Tokens(server);
		var bound = new BoundTokenCredential(source);
		return new ProxyCredential(async (request, ct) =>
		{
			try
			{
				if (inbox is null || server.Auth?.ApprovalInbox != true)
					return await bound.GetTokenAsync(request, ct).ConfigureAwait(false);
				return await inbox.BackendTokenAsync(server, (expected, token) =>
					new BoundTokenCredential(source, expected).GetTokenAsync(request, token).AsTask(), ct).ConfigureAwait(false);
			}
			catch (Mofta7Exception ex) when (ex.Error == AuthError.InteractionRequired ||
				(ex.Error == AuthError.TargetMismatch && SelectedAccount(server) is null))
			{ throw new AuthFailure("SignInRequired", instruction: $"Sign in with 'orchestra mcp connect {server.Name}' and retry."); }
			catch (Mofta7Exception ex) { throw AuthFailure.From(ex); }
		});
	}

	private sealed class ProxyCredential(Func<TokenRequestContext, CancellationToken, ValueTask<AccessToken>> acquire) : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext request, CancellationToken token) => acquire(request, token).AsTask().GetAwaiter().GetResult();
		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken token) => acquire(request, token);
	}
}
