using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

public sealed record InboxRequest(string Id, DateTimeOffset Created, McpStepRequester Requester, string Server,
	string Endpoint, Guid Tenant, Guid Client, string[] Scopes, string[] Tools, string State = "Checking",
	string? Account = null, string? Decision = null, string? Group = null, string? Code = null, string? CorrelationId = null,
	string? ReviewedBy = null, string? GrantRequestId = null, string? Tool = null);
public sealed record InboxRule(string Id, DateTimeOffset Expires, InboxRequest Scope);
public sealed record InboxAudit(long Sequence, DateTimeOffset At, InboxRequest Request);

/// <summary>Append-only request transitions and revocable rules. One live coordinator owns a journal;
/// never replay an approval response or resume an interrupted browser flow after restart.</summary>
internal sealed class AuthenticationJournal : IDisposable
{
	private readonly FileStream _owner;
	private readonly SqliteConnection _db;
	private readonly Lock _lock = new();
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
	// The inbox serializes approval decisions and mode changes. Null is manual review.
	internal string? AutoApproveReviewer { get; private set; }
	public AuthenticationJournal(string root)
	{
		var path = Path.Combine(root, "authentication-inbox");
		var dir = OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) : Directory.CreateDirectory(path,
			UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		try { _owner = new FileStream(Path.Combine(dir.FullName, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
		catch (IOException) { throw new McpAdmissionException("Cannot acquire the authentication journal lock. Use the running host or a separate dataPath."); }
		_db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "audit.db"), Pooling = false }.ToString());
		try
		{
			_db.Open();
			using var create = Command("""
				PRAGMA journal_mode=WAL;
				CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY, id TEXT NOT NULL, at TEXT NOT NULL, data TEXT NOT NULL);
				CREATE INDEX IF NOT EXISTS events_by_request ON events(id,seq);
				CREATE TABLE IF NOT EXISTS rules(id TEXT PRIMARY KEY, request TEXT NOT NULL, expires TEXT NOT NULL);
				CREATE TABLE IF NOT EXISTS approval_mode(seq INTEGER PRIMARY KEY, at TEXT NOT NULL, enabled INTEGER NOT NULL, reviewer TEXT NOT NULL);
				""");
			create.ExecuteNonQuery();
			using (var mode = Command("SELECT CASE WHEN enabled=1 THEN reviewer END FROM approval_mode ORDER BY seq DESC LIMIT 1"))
				AutoApproveReviewer = mode.ExecuteScalar() as string;
			var unfinished = new List<InboxRequest>();
			using (var query = Command("""
				SELECT data FROM events JOIN (SELECT max(seq) AS seq FROM events GROUP BY id) USING(seq)
				WHERE json_extract(data,'$.state') IN ('Checking','AwaitingApproval','AwaitingSignIn','SigningIn','Discovering','TokenRequested')
				"""))
			using (var reader = query.ExecuteReader())
				while (reader.Read()) unfinished.Add(JsonSerializer.Deserialize<InboxRequest>(reader.GetString(0), Json)!);
			foreach (var entry in unfinished) Append(entry with { State = "Interrupted", Group = null });
		}
		catch { _db.Dispose(); _owner.Dispose(); throw; }
	}

	private SqliteCommand Command(string sql, params (string Key, object Value)[] values)
	{
		var cmd = _db.CreateCommand(); cmd.CommandText = sql;
		foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value);
		return cmd;
	}

	internal void SetAutoApprove(bool enabled, string reviewer)
	{
		lock (_lock)
		{
			if (enabled == (AutoApproveReviewer is not null)) return;
			using var cmd = Command("INSERT INTO approval_mode(at,enabled,reviewer) VALUES($at,$enabled,$reviewer)",
				("$at", DateTimeOffset.UtcNow.ToString("O")), ("$enabled", enabled), ("$reviewer", reviewer));
			cmd.ExecuteNonQuery();
			AutoApproveReviewer = enabled ? reviewer : null;
		}
	}

	public void Append(InboxRequest entry, string? rememberScope = null)
	{
		lock (_lock)
		{
			using var tx = _db.BeginTransaction();
			using var cmd = Command("INSERT INTO events(id,at,data) VALUES($id,$at,$data)", ("$id", entry.Id),
				("$at", DateTimeOffset.UtcNow.ToString("O")), ("$data", JsonSerializer.Serialize(entry, Json)));
			cmd.Transaction = tx; cmd.ExecuteNonQuery();
			if (rememberScope is not null)
			{
				using var rule = Command("INSERT OR REPLACE INTO rules VALUES($id,$request,$expires)", ("$id", rememberScope),
					("$request", entry.Id), ("$expires", DateTimeOffset.UtcNow.AddDays(30).ToString("O")));
				rule.Transaction = tx; rule.ExecuteNonQuery();
			}
			tx.Commit();
		}
	}

	public string? ActiveGrant(string key)
	{
		lock (_lock)
		{
			using var cmd = Command("SELECT request FROM rules WHERE id=$id AND expires>$now", ("$id", key), ("$now", DateTimeOffset.UtcNow.ToString("O")));
			return cmd.ExecuteScalar() as string;
		}
	}
	public bool Revoke(string id, string actor)
	{
		lock (_lock)
		{
			using var tx = _db.BeginTransaction();
			using var cmd = Command("DELETE FROM rules WHERE request=$id", ("$id", id)); cmd.Transaction = tx;
			if (cmd.ExecuteNonQuery() != 1) return false;
			using var log = Command("""
				INSERT INTO events(id,at,data) SELECT id,$at,json_set(data,'$.state','RuleRevoked','$.decision','OperatorRevoked','$.reviewedBy',$actor)
				FROM events WHERE id=$id ORDER BY seq DESC LIMIT 1
				""", ("$id", id), ("$actor", actor), ("$at", DateTimeOffset.UtcNow.ToString("O")));
			log.Transaction = tx; log.ExecuteNonQuery(); tx.Commit(); return true;
		}
	}
	public IReadOnlyList<InboxRule> Rules()
	{
		lock (_lock)
		{
			using var cmd = Command("SELECT request,expires,(SELECT data FROM events WHERE id=rules.request ORDER BY seq DESC LIMIT 1) FROM rules WHERE expires>$now ORDER BY expires DESC", ("$now", DateTimeOffset.UtcNow.ToString("O")));
			using var reader = cmd.ExecuteReader(); var rows = new List<InboxRule>();
			while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetDateTimeOffset(1), JsonSerializer.Deserialize<InboxRequest>(reader.GetString(2), Json)!));
			return rows;
		}
	}
	public IReadOnlyList<InboxAudit> History(long before, int limit)
	{
		lock (_lock)
		{
			using var cmd = Command("SELECT seq,at,data FROM events WHERE seq<$before ORDER BY seq DESC LIMIT $limit",
				("$before", before), ("$limit", Math.Clamp(limit, 1, 200)));
			using var reader = cmd.ExecuteReader(); var rows = new List<InboxAudit>();
			while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetDateTimeOffset(1), JsonSerializer.Deserialize<InboxRequest>(reader.GetString(2), Json)!));
			return rows;
		}
	}
	public void Dispose() { lock (_lock) { _db.Dispose(); _owner.Dispose(); } }
}
