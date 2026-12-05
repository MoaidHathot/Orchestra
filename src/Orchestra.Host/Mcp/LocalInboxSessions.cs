using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Orchestra.Host.Mcp;

/// <summary>One-use, origin-bound handoffs from the OS user's Portal launcher. Only hashes live in the host.</summary>
internal sealed class LocalInboxSessions(TimeProvider clock)
{
	private sealed record Entry(string Origin, DateTimeOffset At);
	private sealed record Pairing(string Origin, DateTimeOffset At, byte[] CodeHash)
	{
		public int AttemptsLeft { get; set; } = 5;
	}
	private readonly Lock _sync = new();
	private readonly Dictionary<string, Entry> _tickets = [], _sessions = [];
	private readonly Dictionary<string, Pairing> _pairings = [];
	private DateTimeOffset? _lastPairing;
	// Set only for a foreground Portal with an attached terminal. Codes must never enter the host log.
	internal Action<string, string>? ShowTerminalCode { private get; set; }
	internal bool CanPairInTerminal => ShowTerminalCode is not null;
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
			return NewSession(origin, now);
		}
	}

	// The browser gets the request ID; only the terminal gets its code. Neither alone grants access.
	public string? BeginPairing(string origin)
	{
		if (ShowTerminalCode is not { } show) return null;
		var now = clock.GetUtcNow();
		var id = NewSecret();
		var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
		lock (_sync)
		{
			foreach (var key in _pairings.Where(p => now - p.Value.At >= HandoffLifetime).Select(p => p.Key).ToArray()) _pairings.Remove(key);
			if (_pairings.Count >= 5 || (_lastPairing is { } last && now - last < TimeSpan.FromSeconds(5))) return null;
			_pairings.Add(id, new(origin, now, SHA256.HashData(Encoding.ASCII.GetBytes(code))));
			_lastPairing = now;
		}
		show(origin, code);
		return id;
	}

	public string? CompletePairing(string? id, string? code, string origin)
	{
		if (!CanPairInTerminal || !Valid(id) || code is not { Length: 8 } || !code.All(char.IsAsciiDigit)) return null;
		lock (_sync)
		{
			var now = clock.GetUtcNow();
			if (!_pairings.TryGetValue(id!, out var pairing) || pairing.Origin != origin) return null;
			if (now - pairing.At >= HandoffLifetime) { _pairings.Remove(id!); return null; }
			if (!CryptographicOperations.FixedTimeEquals(pairing.CodeHash, SHA256.HashData(Encoding.ASCII.GetBytes(code))))
			{
				if (--pairing.AttemptsLeft == 0) _pairings.Remove(id!);
				return null;
			}
			_pairings.Remove(id!);
			return NewSession(origin, now);
		}
	}

	// Called under _sync for both OS-user handoffs.
	private string NewSession(string origin, DateTimeOffset now)
	{
		MakeRoom(_sessions);
		var session = NewSecret(); _sessions.Add(Hash(session), new(origin, now)); return session;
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
