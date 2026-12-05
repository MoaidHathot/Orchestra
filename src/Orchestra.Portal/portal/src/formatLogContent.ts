export interface LogEvent {
  type: string;
  actualModel?: string;
  stepType?: string;
  error?: string;
  toolName?: string;
  success?: boolean;
  inputTokens?: number;
  outputTokens?: number;
  chunk?: string;
  displayName?: string;
  agentName?: string;
  tools?: string[];
  warningType?: string;
  infoType?: string;
  message?: string;
  [key: string]: unknown;
}

export function formatLogContent(log: LogEvent): string {
  if (log.type === 'step-started') return 'Step started';
  if (log.type === 'step-mcp-access') return log.checking ? 'Checking managed MCP access before starting the agent.' : 'MCP access check ended.';
  if (log.type === 'step-process') {
    const pid = typeof log.processId === 'number' ? ` (pid ${log.processId})` : '';
    const fileName = typeof log.fileName === 'string' ? log.fileName : 'process';
    const args = typeof log.arguments === 'string' && log.arguments ? ` ${log.arguments}` : '';
    return `Process started${pid}: ${fileName}${args}`;
  }
  if (log.type === 'step-completed') {
    if (log.actualModel) return `Completed (${log.actualModel})`;
    if (log.stepType) return `Completed (${log.stepType})`;
    return 'Completed';
  }
  if (log.type === 'step-error') return log.error || '';
  if (log.type === 'step-skipped' || log.type === 'step-cancelled') return String(log.reason ?? log.error ?? (log.type === 'step-skipped' ? 'Skipped' : 'Cancelled'));
  if (log.type === 'saved-file') return `Saved file: ${String(log.filePath || '')}`;
  if (log.type === 'tool-started') return `Tool: ${log.toolName}`;
  if (log.type === 'tool-completed') return `Tool ${log.toolName}: ${log.success ? 'success' : 'failed'}`;
  if (log.type === 'usage') {
    const parts = [`Tokens: ${log.inputTokens || 0} in / ${log.outputTokens || 0} out`];
    if (typeof log.reasoningTokens === 'number' && log.reasoningTokens > 0) {
      parts.push(`reasoning: ${log.reasoningTokens}`);
    }
    if (typeof log.totalNanoAiu === 'number' && log.totalNanoAiu > 0) {
      parts.push(`nAIU: ${log.totalNanoAiu.toFixed(2)}`);
    }
    if (typeof log.timeToFirstTokenMs === 'number' && log.timeToFirstTokenMs > 0) {
      parts.push(`TTFT: ${Math.round(log.timeToFirstTokenMs)}ms`);
    }
    return parts.join(' • ');
  }
  if (log.type === 'content-delta') return (log.chunk?.substring(0, 100) ?? '') + ((log.chunk?.length ?? 0) > 100 ? '...' : '');
  if (log.type === 'subagent-selected') {
    const name = log.displayName || log.agentName || 'unknown';
    const tools = log.tools ? `(tools: ${log.tools.join(', ')})` : '(all tools)';
    return `Selected: ${name} ${tools}`;
  }
  if (log.type === 'subagent-started') {
    const name = log.displayName || log.agentName || 'unknown';
    return `Subagent started: ${name}`;
  }
  if (log.type === 'subagent-completed') {
    const name = log.displayName || log.agentName || 'unknown';
    return `Subagent completed: ${name}`;
  }
  if (log.type === 'subagent-failed') {
    const name = log.displayName || log.agentName || 'unknown';
    return `Subagent failed: ${name} - ${log.error || 'unknown error'}`;
  }
  if (log.type === 'subagent-deselected') return 'Returned to parent agent';
  if (log.type === 'session-warning') return `Warning [${log.warningType || 'unknown'}]: ${log.message || ''}`;
  if (log.type === 'session-info') return `Info [${log.infoType || 'unknown'}]: ${log.message || ''}`;
  if (log.type === 'mcp-servers-loaded') {
    const servers = (log.servers as Array<{ name: string; status: string; error?: string }>) || [];
    return `MCP servers loaded: ${servers.map(s => `${s.name}=${s.status}${s.error ? ` (${s.error})` : ''}`).join(', ')}`;
  }
  if (log.type === 'mcp-server-status-changed') {
    return `MCP '${log.serverName || 'unknown'}' -> ${log.status || 'unknown'}`;
  }
  if (log.type === 'hook-executed') {
    const name = String(log.hookName || 'hook');
    const status = String(log.status || 'unknown').toLowerCase();
    const step = log.stepName ? ` for ${String(log.stepName)}` : '';
    return `Hook ${name}${step}: ${status}`;
  }
  // SDK 0.3.0 telemetry events.
  if (log.type === 'auto-mode-switch-requested') {
    return `Auto-mode switch requested${log.errorCode ? ` (errorCode=${String(log.errorCode)})` : ''}${log.requestId ? ` [req=${String(log.requestId)}]` : ''}`;
  }
  if (log.type === 'auto-mode-switch-completed') {
    return `Auto-mode switch completed${log.response ? ` -> ${String(log.response)}` : ''}${log.requestId ? ` [req=${String(log.requestId)}]` : ''}`;
  }
  if (log.type === 'system-notification') {
    return `Notification [${String(log.kind || 'unknown')}]: ${String(log.message || '')}`;
  }
  if (log.type === 'quota-snapshot') {
    const snaps = (log.snapshots as Array<{ name: string; usedRequests: number; entitlementRequests: number; remainingPercentage: number; isUnlimitedEntitlement: boolean }>) || [];
    if (snaps.length === 0) return 'Quota snapshot (empty)';
    return `Quota: ${snaps.map(s => {
      if (s.isUnlimitedEntitlement) return `${s.name}=∞`;
      const pct = Math.round((s.remainingPercentage ?? 0) * 100);
      return `${s.name}=${s.usedRequests}/${s.entitlementRequests} (${pct}% left)`;
    }).join(', ')}`;
  }
  return JSON.stringify(log).substring(0, 200);
}
