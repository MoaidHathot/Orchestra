using System.Text.Json.Nodes;
using Orchestra.Watchers.Models;

namespace Orchestra.Watchers.Runtime;

/// <summary>Host-only integration. The standalone watcher tester has no authority to open a channel.</summary>
public interface IWatcherMcpBroker
{
	WatcherMcpChannel Open(WatcherEntry entry, CancellationToken lifetime);
}

/// <summary>Private capability for one connection and one running fetch. Only sent over the child's stdin.</summary>
public sealed class WatcherMcpChannel(string name, Uri url, string key, Action release) : IDisposable
{
	private Action? _release = release;
	internal JsonObject Binding() => new() { ["name"] = name, ["url"] = url.AbsoluteUri, ["key"] = key };
	internal string Redact(string text) => text.Replace(key, "[redacted]", StringComparison.Ordinal);
	public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
