using System.Text.Json;
using Mofta7.Coordination;
using Mofta7.Sqlite;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

public sealed record InboxRequest(string Id, DateTimeOffset Created, McpStepRequester Requester, string Server,
	string Endpoint, Guid Tenant, Guid Client, string[] Scopes, string[] Tools, string State = "Checking",
	string? Account = null, string? Decision = null, string? Group = null, string? Code = null, string? CorrelationId = null,
	string? ReviewedBy = null, string? GrantRequestId = null, string? Tool = null);
public sealed record InboxRule(string Id, DateTimeOffset Expires, InboxRequest Scope);
public sealed record InboxAudit(long Sequence, DateTimeOffset At, InboxRequest Request);

/// <summary>Adapts the workspace's existing journal and Portal projections to Mofta7's single-owner store.</summary>
internal sealed class AuthenticationJournal : IAuditSink, IDisposable
{
	internal SqliteJournal Store { get; }

	public AuthenticationJournal(string root)
	{
		try
		{
			Store = new(Path.Combine(root, "authentication-inbox"), "audit.db", TimeProvider.System)
			{
				ImportedScope = challenge => challenge.Context.Revision is null ? null : InboxMapping.Scope(challenge.Context)
			};
		}
		catch (IOException) { throw new McpAdmissionException("Cannot acquire the authentication journal lock. Use the running host or a separate dataPath."); }
		try
		{
			Store.ImportOnce("orchestra:0.19", Import);
		}
		catch
		{
			Store.Dispose();
			throw;
		}
	}

	private static void Import(SqliteJournal.ImportSession session)
	{
		bool Exists(string name)
		{
			using var query = session.Command("SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$name");
			query.Parameters.AddWithValue("$name", name);
			return query.ExecuteScalar() is not null;
		}
		static InboxRequest Read(string data) => JsonSerializer.Deserialize<InboxRequest>(data, JsonSerializerOptions.Web)
			?? throw new InvalidDataException("Invalid authentication journal entry.");

		if (Exists("events"))
		{
			using var query = session.Command("SELECT seq,at,data FROM events ORDER BY seq");
			using var reader = query.ExecuteReader();
			while (reader.Read())
				session.AddHistory(new(reader.GetInt64(0), InboxMapping.Archive(Read(reader.GetString(2)), reader.GetDateTimeOffset(1))));
		}
		if (Exists("rules"))
		{
			using var query = session.Command("""
				SELECT id,request,expires,(SELECT data FROM events WHERE id=rules.request ORDER BY seq DESC LIMIT 1)
				FROM rules
				""");
			using var reader = query.ExecuteReader();
			while (reader.Read())
			{
				var original = Read(reader.GetString(3));
				if (reader.GetString(1) != original.Id || !Guid.TryParseExact(original.Id, "N", out var id))
					throw new InvalidDataException("Invalid authentication rule reference.");
				// The old expiry was computed at approval, not when the request first arrived.
				var expires = reader.GetDateTimeOffset(2);
				var created = expires - InboxMapping.RuleLifetime;
				session.AddUnboundGrant(new(id, reader.GetString(0), InboxMapping.Archive(original, created).Context!,
					original.ReviewedBy ?? "local-operator", created, expires));
			}
		}
		if (Exists("approval_mode"))
		{
			using var query = session.Command("SELECT at,enabled,reviewer FROM approval_mode ORDER BY seq");
			using var reader = query.ExecuteReader();
			while (reader.Read())
				session.AddMode(reader.GetDateTimeOffset(0), reader.GetInt64(1) == 1, reader.GetString(2));
		}
		// Retain the source rows in the same transaction, out of reach of an older binary's approval lookups.
		foreach (var name in new[] { "events", "rules", "approval_mode" })
		{
			if (!Exists(name))
				continue;
			using var archive = session.Command($"ALTER TABLE {name} RENAME TO orchestra_019_{name}");
			archive.ExecuteNonQuery();
		}
	}

	// A custom identity or discovery callback may throw an Orchestra-specific failure. Keep the SDK's
	// request ID and timestamp while the calling operation translates the error, without logging raw exceptions.
	private sealed class Attempt { public AuditEvent? Failure; }
	private readonly AsyncLocal<Attempt?> _current = new();

	ValueTask IAuditSink.WriteAsync(AuditEvent entry, CancellationToken token)
	{
		if (entry.Context is null)
			return default; // Mode changes live in the store's separate modes history.
		if (entry.Stage == AccessStage.Failed && entry.ActivityId is null && _current.Value is { } attempt)
		{
			attempt.Failure = entry;
			if (entry.Error is null)
				return default; // ObserveAsync supplies the host classification.
		}
		return Store.WriteAsync(entry, token);
	}

	internal async Task<T> ObserveAsync<T>(Func<Task<T>> work, Action<InboxRequest> notify)
	{
		var attempt = _current.Value = new Attempt();
		try
		{
			return await work().ConfigureAwait(false);
		}
		catch (Exception ex) when (attempt.Failure is { } failed)
		{
			var error = AuthFailure.IsIdentityFailure(ex) ? AuthFailure.From(ex) :
				new AuthFailure(ex is McpAdmissionException ? "DiscoveryFailed" : "ConnectionFailed");
			if (failed.Error is null)
			{
				failed = InboxMapping.HostFailure(failed, error);
				await Store.WriteAsync(failed).ConfigureAwait(false);
			}
			notify(InboxMapping.Audit(failed));
			throw error;
		}
	}

	public void Append(InboxRequest entry) => Store.WriteAsync(InboxMapping.Archive(entry, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();

	public bool Revoke(string id, string actor)
	{
		var grant = Store.ListAsync().Result.SingleOrDefault(g => g.Context.RequestId.ToString("N") == id);
		return grant is not null && Store.RevokeWithAudit(grant.Id, actor);
	}

	public IReadOnlyList<InboxRule> Rules()
	{
		var now = DateTimeOffset.UtcNow;
		return Store.ListAsync().Result.Where(g => g.IsActive(now)).OrderByDescending(g => g.ExpiresAt).Select(InboxMapping.Rule).ToArray();
	}

	public IReadOnlyList<InboxAudit> History(long before, int limit) => Store.ReadAsync(before, limit).Result
		.Select(row => new InboxAudit(row.Sequence, row.Event.At, InboxMapping.Audit(row.Event))).ToArray();

	public void Dispose() => Store.Dispose();
}
