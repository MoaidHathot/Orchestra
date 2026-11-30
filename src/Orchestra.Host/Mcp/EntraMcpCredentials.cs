using System.Security.Cryptography;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

/// <summary>One protected SDK token cache per endpoint and delegated identity. Only Connect can open a browser.</summary>
public sealed class EntraMcpCredentials : IInboxIdentity
{
	private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, string Account), InteractiveBrowserCredential> _reviewed = new();
	private readonly string _directory;
	private readonly Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> _create;

	public EntraMcpCredentials() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"Orchestra", "mcp-auth"), options => new(options)) { }

	internal EntraMcpCredentials(string directory, Func<InteractiveBrowserCredentialOptions, InteractiveBrowserCredential> create)
	{
		_directory = directory;
		_create = create;
	}

	private (InteractiveBrowserCredentialOptions Options, string RecordPath) Settings(RemoteMcp server)
	{
		EntraMcpAuth.ValidateManagedConnection(server);
		var auth = server.Auth ?? throw new ArgumentException($"MCP '{server.Name}' has no Entra configuration.");
		var identity = JsonSerializer.SerializeToUtf8Bytes(new { Endpoint = new Uri(server.Endpoint).AbsoluteUri,
			auth.TenantId, auth.ClientId, auth.RedirectUri, Scopes = auth.Scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() });
		var key = "Orchestra-MCP-" + Convert.ToHexStringLower(SHA256.HashData(identity));
		return (new InteractiveBrowserCredentialOptions
		{
			TenantId = auth.TenantId.ToString(), ClientId = auth.ClientId.ToString(), RedirectUri = new Uri(auth.RedirectUri),
			DisableAutomaticAuthentication = true,
			TokenCachePersistenceOptions = new() { Name = key, UnsafeAllowUnencryptedStorage = false },
		}, Path.Combine(_directory, key + ".account.json"));
	}

	public async Task ConnectAsync(RemoteMcp server, CancellationToken token)
	{
		var (options, path) = Settings(server);
		var credential = _create(options);
		var account = await credential.AuthenticateAsync(new TokenRequestContext(server.Auth!.Scopes), token);
		// AuthenticationRecord is SDK account selection metadata, not a token. Tokens never go in this file.
		Directory.CreateDirectory(_directory);
		var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
			if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
			await using (var stream = new FileStream(temp, fileOptions)) await account.SerializeAsync(stream, token);
			File.Move(temp, path, overwrite: true);
			foreach (var key in _reviewed.Keys.Where(k => k.Path == path)) _reviewed.TryRemove(key, out _);
		}
		finally { File.Delete(temp); }
	}

	internal TokenCredential OpenSilent(RemoteMcp server)
		=> new SilentCredential(() => Restore(server), $"Sign in with 'orchestra mcp connect {server.Name}' and retry.");

	public InboxAccount? SelectedAccount(RemoteMcp server)
	{
		var (_, path) = Settings(server);
		try
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			var account = AuthenticationRecord.Deserialize(stream);
			return Guid.TryParse(account.TenantId, out var tenant) && tenant == server.Auth!.TenantId &&
				Guid.TryParse(account.ClientId, out var client) && client == server.Auth.ClientId && !string.IsNullOrEmpty(account.HomeAccountId)
				? new(account.HomeAccountId, account.Username ?? account.HomeAccountId) : null;
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidOperationException or FormatException) { return null; }
	}

	public async Task<InboxAccount> CheckSilentAsync(RemoteMcp server, CancellationToken token)
	{
		var account = SelectedAccount(server) ?? throw new AuthFailure("SignInRequired");
		await ForAccount(server, account.Id).GetTokenAsync(new TokenRequestContext(server.Auth!.Scopes), token);
		if (SelectedAccount(server)?.Id != account.Id) throw new AuthFailure("AccountChanged");
		return account;
	}
	private InteractiveBrowserCredential ForAccount(RemoteMcp server, string accountId) =>
		_reviewed.GetOrAdd((Settings(server).RecordPath, accountId), _ => Restore(server, accountId));

	internal TokenCredential OpenForProxy(RemoteMcp server, AuthenticationInbox? inbox)
	{
		if (inbox is null || server.Auth?.ApprovalInbox != true) return OpenSilent(server);
		return new ReviewedCredential((request, ct) => inbox.BackendTokenAsync(server, async (expected, token) =>
		{
			// Validate the record used to create THIS credential (not a previous cached client's account).
			var credential = ForAccount(server, expected);
			return await credential.GetTokenAsync(request, token).ConfigureAwait(false);
		}, ct));
	}
	private sealed class ReviewedCredential(Func<TokenRequestContext, CancellationToken, Task<AccessToken>> acquire) : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext request, CancellationToken token) => acquire(request, token).GetAwaiter().GetResult();
		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext request, CancellationToken token) => new(acquire(request, token));
	}

	private InteractiveBrowserCredential Restore(RemoteMcp server, string? expectedAccount = null)
	{
		var (options, path) = Settings(server);
		try
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			options.AuthenticationRecord = AuthenticationRecord.Deserialize(stream);
			if (!Guid.TryParse(options.AuthenticationRecord.ClientId, out var client) || client != server.Auth!.ClientId ||
				!Guid.TryParse(options.AuthenticationRecord.TenantId, out var tenant) || tenant != server.Auth.TenantId ||
				string.IsNullOrEmpty(options.AuthenticationRecord.HomeAccountId))
				throw new InvalidDataException("The selected account does not match this MCP connection.");
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidDataException or FormatException or InvalidOperationException)
		{
			throw new AuthFailure("SignInRequired", instruction: $"Sign in with 'orchestra mcp connect {server.Name}' and retry.");
		}
		if (expectedAccount is not null && options.AuthenticationRecord.HomeAccountId != expectedAccount) throw new AuthFailure("AccountChanged");
		return _create(options);
	}

	private sealed class SilentCredential(Func<TokenCredential> restore, string instruction) : TokenCredential
	{
		// PublicationOnly retries a failed restore: an explicit Connect can repair a missing record after host startup.
		private readonly Lazy<TokenCredential> _credential = new(restore, LazyThreadSafetyMode.PublicationOnly);

		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
		{
			try { return _credential.Value.GetToken(requestContext, cancellationToken); }
			catch (AuthenticationRequiredException ex) { throw Classify(ex); }
		}
		public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
		{
			try { return await _credential.Value.GetTokenAsync(requestContext, cancellationToken); }
			catch (AuthenticationRequiredException ex) { throw Classify(ex); }
		}
		private AuthFailure Classify(AuthenticationRequiredException ex) => AuthFailure.From(ex) is { State: "PolicyBlocked" } blocked
			? blocked : new("SignInRequired", instruction: instruction);
	}
}
