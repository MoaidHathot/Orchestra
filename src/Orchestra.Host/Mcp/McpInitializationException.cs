using ModelContextProtocol.Client;

namespace Orchestra.Host.Mcp;

/// <summary>
/// A global MCP backend could not be validated before the host started.
/// Retains the backend identity and original transport, authentication, or process failure.
/// </summary>
public sealed class McpInitializationException(string serverName, string target, Exception innerException)
	: Exception($"MCP server '{serverName}' failed startup validation ({target}): {Describe(innerException)}", innerException)
{
	public string ServerName { get; } = serverName;
	public string Target { get; } = target;

	private static string Describe(Exception error)
	{
		// A stdio child can close stdout before its exit is observed. The SDK still drains
		// stderr into completion details even when the exception message only reports EOF.
		if (error is ClientTransportClosedException { Details: StdioClientCompletionDetails { StandardErrorTail: { Count: > 0 } lines } })
		{
			var tail = string.Join(Environment.NewLine, lines);
			if (!error.Message.Contains(tail, StringComparison.Ordinal))
				return $"{error.Message}{Environment.NewLine}Server's stderr tail:{Environment.NewLine}{tail}";
		}
		return error.Message;
	}
}
