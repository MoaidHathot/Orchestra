namespace Orchestra.Engine;

/// <summary>Host-supplied attribution, captured before a Prompt agent has access to any tools.</summary>
public sealed record McpStepRequester(string Workflow, string Version, string RunId, string Step,
	string Trigger, string Purpose, string? SourcePath, string? DefinitionHash);

public interface IMcpStepAdmission
{
	bool RequiresToolIsolation(IReadOnlyList<Mcp> requested);
	Task<McpStepLease?> AdmitAsync(McpStepRequester requester, IReadOnlyList<Mcp> requested, CancellationToken token);
}

/// <summary>A capability valid only for this execution attempt. Binding happens after global route resolution.</summary>
public sealed class McpStepLease(IReadOnlyDictionary<string, int?> counts, string[]? availableTools = null,
	Func<Mcp, Mcp>? bind = null, Action? release = null, Func<string?>? failure = null) : IDisposable
{
	private Action? _release = release;
	public IReadOnlyDictionary<string, int?> ToolCounts { get; } = counts;
	public string[]? AvailableTools { get; } = availableTools;
	public string? Failure => failure?.Invoke();
	public Mcp Bind(Mcp route) => bind?.Invoke(route) ?? route;
	public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

public class McpAdmissionException(string message) : InvalidOperationException(message);
