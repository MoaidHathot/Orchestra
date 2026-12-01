using System.Security.Cryptography;
using System.Text;

namespace Orchestra.Host.Mcp;

/// <summary>One-use, origin-bound handoffs from the OS user's Portal launcher. Only hashes live in the host.</summary>
internal sealed class LocalInboxSessions(TimeProvider clock)
{
	private sealed record Entry(string Origin, DateTimeOffset At);
	private readonly Lock _sync = new();
	private readonly Dictionary<string, Entry> _tickets = [], _sessions = [];
	internal static readonly TimeSpan HandoffLifetime = TimeSpan.FromMinutes(2);
	private const int Limit = 256;
	private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
	private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
	private static bool Valid(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
	private static void MakeRoom(Dictionary<string, Entry> entries)
	{
		if (entries.Count >= Limit) entries.Remove(entries.MinBy(x => x.Value.At).Key);
	}
	public string Issue(string origin)
	{
		lock (_sync)
		{
			var now = clock.GetUtcNow();
			foreach (var key in _tickets.Where(x => now - x.Value.At >= HandoffLifetime).Select(x => x.Key).ToArray()) _tickets.Remove(key);
			MakeRoom(_tickets);
			var ticket = NewSecret(); _tickets.Add(Hash(ticket), new(origin, now)); return ticket;
		}
	}
	public string? Redeem(string? ticket, string origin)
	{
		if (!Valid(ticket)) return null;
		lock (_sync)
		{
			var key = Hash(ticket!); var now = clock.GetUtcNow();
			if (!_tickets.TryGetValue(key, out var item) || item.Origin != origin) return null;
			_tickets.Remove(key);
			if (now - item.At >= HandoffLifetime) return null;
			MakeRoom(_sessions);
			var session = NewSecret(); _sessions.Add(Hash(session), new(origin, now)); return session;
		}
	}
	public string? Reviewer(string? session, string origin)
	{
		if (!Valid(session)) return null;
		lock (_sync)
		{
			var key = Hash(session!);
			if (!_sessions.TryGetValue(key, out var item) || item.Origin != origin) return null;
			_sessions[key] = item with { At = clock.GetUtcNow() };
			return "local-session:" + key[..12]; // Audit label, never a usable credential or an Entra identity.
		}
	}
}
