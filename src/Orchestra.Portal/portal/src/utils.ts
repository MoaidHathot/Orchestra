import type { Profile, ProfileFilter } from './types';

export type PortalStepStatus =
  | 'pending'
  | 'running'
  | 'completed'
  | 'completed_restored'
  | 'completed_early'
  | 'failed'
  | 'cancelled'
  | 'skipped'
  | 'noaction';

export const stepStatusLabels: Record<string, string> = {
  failed: 'Failed', waiting_access: 'Waiting for access', running: 'Running', completed_restored: 'Reused', completed: 'Completed',
  completed_early: 'Completed early', pending: 'Pending', skipped: 'Skipped',
  cancelled: 'Cancelled', noaction: 'No action',
};

export function stepStatusLabel(status: string, finished = false): string {
  return finished && status === 'pending' ? 'Not run' : stepStatusLabels[status] ?? status;
}

export function buildRestoredStepStatusUpdates(stepsRestored: unknown): Record<string, PortalStepStatus> {
  if (!Array.isArray(stepsRestored)) return {};

  const updates: Record<string, PortalStepStatus> = {};
  for (const stepName of stepsRestored) {
    if (typeof stepName === 'string' && stepName.length > 0) {
      updates[stepName] = 'completed_restored';
    }
  }
  return updates;
}

/** A reused result is still Succeeded to the engine. Only provenance distinguishes it. */
export function resultStepStatus(status: string, restored: boolean): PortalStepStatus {
  switch (status) {
    case 'Succeeded': return restored ? 'completed_restored' : 'completed';
    case 'Failed': return 'failed';
    case 'Cancelled': return 'cancelled';
    case 'Skipped': return 'skipped';
    case 'Running': return 'running';
    case 'NoAction': return 'noaction';
    default: return 'pending';
  }
}

export function formatTimeAgo(dateStr: string | null | undefined): string {
  if (!dateStr) return 'Unknown';
  const date = new Date(dateStr);
  const now = new Date();
  const diffMs = now.getTime() - date.getTime();
  const diffSec = Math.floor(diffMs / 1000);
  if (diffSec < 60) return `${diffSec}s ago`;
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `${diffMin}m ago`;
  const diffHr = Math.floor(diffMin / 60);
  return `${diffHr}h ${diffMin % 60}m ago`;
}

export function formatTimeUntil(dateStr: string | null | undefined): string {
  if (!dateStr) return 'Unknown';
  const date = new Date(dateStr);
  const now = new Date();
  const diffMs = date.getTime() - now.getTime();
  if (diffMs <= 0) return 'Now';
  const diffSec = Math.floor(diffMs / 1000);
  if (diffSec < 60) return `in ${diffSec}s`;
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `in ${diffMin}m ${diffSec % 60}s`;
  const diffHr = Math.floor(diffMin / 60);
  return `in ${diffHr}h ${diffMin % 60}m`;
}

export function formatTime(dateStr: string | null | undefined): string {
  if (!dateStr) return '';
  const d = new Date(dateStr);
  return d.toLocaleString([], {
    year: 'numeric',
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
}

/**
 * Formats a duration in seconds as a compact human-readable string.
 *
 * Examples: `0.4s`, `12s`, `2m 5s`, `1h 23m`. Negative or NaN inputs return
 * an empty string so callers can render unconditionally.
 */
export function formatDuration(seconds: number | null | undefined): string {
  if (seconds == null || Number.isNaN(seconds) || seconds < 0) return '';
  if (seconds < 1) return `${seconds.toFixed(1)}s`;
  if (seconds < 60) return `${Math.round(seconds)}s`;
  const totalMinutes = Math.floor(seconds / 60);
  const remSeconds = Math.round(seconds - totalMinutes * 60);
  if (totalMinutes < 60) {
    return remSeconds === 0 ? `${totalMinutes}m` : `${totalMinutes}m ${remSeconds}s`;
  }
  const hours = Math.floor(totalMinutes / 60);
  const remMinutes = totalMinutes - hours * 60;
  return remMinutes === 0 ? `${hours}h` : `${hours}h ${remMinutes}m`;
}

/**
 * Returns true if a history entry represents an incomplete/early-exit execution.
 * An execution is considered incomplete when:
 * - `isIncomplete` flag is true, OR
 * - it has a `completionReason` AND status is 'Succeeded' (early exit via orchestra_complete)
 */
export function isIncompleteExecution(exec: {
  isActive?: boolean;
  isIncomplete?: boolean;
  completionReason?: string;
  status?: string;
}): boolean {
  if (exec.isActive) return false;
  return !!(exec.isIncomplete || (exec.completionReason && exec.status === 'Succeeded'));
}

// ── Profile / tag filtering helpers ──────────────────────────────────────────

/**
 * Checks whether a profile filter matches an orchestration based on its filter rules.
 * Uses case-insensitive tag comparison to match the backend ProfileFilter.Matches() behavior.
 */
export function profileFilterMatchesOrchestration(
  filter: ProfileFilter,
  orchestrationId: string,
  orchestrationTags: string[] | undefined,
): boolean {
  // Excluded IDs always take precedence
  if (filter.excludeOrchestrationIds?.length > 0 && filter.excludeOrchestrationIds.includes(orchestrationId))
    return false;
  // Explicit ID inclusion
  if (filter.orchestrationIds?.length > 0 && filter.orchestrationIds.includes(orchestrationId))
    return true;
  // Wildcard matches everything
  if (filter.tags?.includes('*'))
    return true;
  // Tag intersection (case-insensitive, matching backend OrdinalIgnoreCase behavior)
  if (filter.tags?.length > 0 && orchestrationTags?.length) {
    return filter.tags.some(t => orchestrationTags.some(ot => ot.toLowerCase() === t.toLowerCase()));
  }
  return false;
}

/**
 * Returns all profiles whose filter matches the given orchestration.
 */
export function getMatchingProfiles(
  profiles: Profile[],
  orchestrationId: string,
  orchestrationTags: string[] | undefined,
): Profile[] {
  return profiles.filter(p => profileFilterMatchesOrchestration(p.filter, orchestrationId, orchestrationTags));
}

/**
 * Checks if an orchestration (by ID) matches any of the given selected profile IDs.
 * Returns true if no profile filter is applied (empty selection = show all).
 */
export function orchestrationMatchesProfileFilter(
  orchId: string,
  orchTags: string[] | undefined,
  selectedProfileIds: string[],
  profiles: Profile[],
): boolean {
  if (selectedProfileIds.length === 0) return true;
  const selectedProfiles = profiles.filter(p => selectedProfileIds.includes(p.id));
  return selectedProfiles.some(sp => profileFilterMatchesOrchestration(sp.filter, orchId, orchTags));
}

type SearchableMcp = string | { name?: string };
type SearchableSubagent = { name?: string; displayName?: string; description?: string };
type SearchableStep = string | {
  name?: string;
  model?: string;
  mcps?: SearchableMcp[];
  skillDirectories?: string[];
  subagents?: SearchableSubagent[];
};
type SearchableOrchestration = {
  name?: string;
  description?: string;
  triggerType?: string;
  trigger?: { type?: string };
  tags?: string[];
  steps?: SearchableStep[];
  mcps?: SearchableMcp[];
  models?: string[];
};
type SearchableActiveExecution = {
  executionId?: string;
  orchestrationName?: string;
  status?: string;
  triggeredBy?: string;
  currentStep?: string;
  webhookUrl?: string;
};

function normalizeSearchQuery(query: string): string {
  return query.trim().toLowerCase();
}

function fieldMatchesSearch(value: string | undefined, query: string): boolean {
  return !!value?.toLowerCase().includes(query);
}

function mcpMatchesSearch(mcp: SearchableMcp, query: string): boolean {
  const name = typeof mcp === 'string' ? mcp : mcp.name;
  return fieldMatchesSearch(name, query);
}

/**
 * Checks whether an orchestration matches a text search query.
 * Searches name, description, trigger type, tags, step names, MCPs, models, skills, and subagents.
 */
export function orchestrationMatchesSearch(
  orch: SearchableOrchestration,
  query: string,
): boolean {
  const q = normalizeSearchQuery(query);
  if (!q) return true;

  return !!(
    fieldMatchesSearch(orch.name, q) ||
    fieldMatchesSearch(orch.description, q) ||
    fieldMatchesSearch(orch.triggerType, q) ||
    fieldMatchesSearch(orch.trigger?.type, q) ||
    orch.tags?.some(tag => fieldMatchesSearch(tag, q)) ||
    orch.mcps?.some(mcp => mcpMatchesSearch(mcp, q)) ||
    orch.models?.some(model => fieldMatchesSearch(model, q)) ||
    orch.steps?.some(step => {
      if (typeof step === 'string') return fieldMatchesSearch(step, q);
      return !!(
        fieldMatchesSearch(step.name, q) ||
        fieldMatchesSearch(step.model, q) ||
        step.mcps?.some(mcp => mcpMatchesSearch(mcp, q)) ||
        step.skillDirectories?.some(dir => fieldMatchesSearch(dir, q)) ||
        step.subagents?.some(subagent =>
          fieldMatchesSearch(subagent.name, q) ||
          fieldMatchesSearch(subagent.displayName, q) ||
          fieldMatchesSearch(subagent.description, q)
        )
      );
    })
  );
}

/**
 * Checks whether an Active Orchestrations card matches a text search query.
 * Includes runtime-only fields such as execution ID and current step.
 */
export function activeOrchestrationMatchesSearch(
  execution: SearchableActiveExecution,
  orchestration: SearchableOrchestration | undefined,
  query: string,
): boolean {
  const q = normalizeSearchQuery(query);
  if (!q) return true;

  return !!(
    (orchestration && orchestrationMatchesSearch(orchestration, q)) ||
    fieldMatchesSearch(execution.orchestrationName, q) ||
    fieldMatchesSearch(execution.executionId, q) ||
    fieldMatchesSearch(execution.status, q) ||
    fieldMatchesSearch(execution.triggeredBy, q) ||
    fieldMatchesSearch(execution.currentStep, q) ||
    fieldMatchesSearch(execution.webhookUrl, q)
  );
}

/** Human-readable byte count: `512 B`, `1.5 KB`, `10.0 MB`. */
export function formatBytes(value: number | undefined | null): string | null {
  if (value == null) return null;
  if (value < 1024) return `${value} B`;
  if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`;
  return `${(value / (1024 * 1024)).toFixed(1)} MB`;
}

/** The engine's default cap on captured Command/Script/Http output (10 MiB). */
export const DEFAULT_MAX_OUTPUT_BYTES = 10 * 1024 * 1024;

/**
 * Describes a step's `maxOutputBytes`: absent means the engine default, `0` means no cap.
 * Returns null for step types that do not capture output.
 */
export function describeOutputCap(maxOutputBytes: number | null | undefined, capturesOutput: boolean): string | null {
  if (!capturesOutput) return null;
  if (maxOutputBytes == null) return `${formatBytes(DEFAULT_MAX_OUTPUT_BYTES)} (default)`;
  if (maxOutputBytes === 0) return 'unlimited';
  return formatBytes(maxOutputBytes);
}

/** Marker the engine appends to output that hit `maxOutputBytes`. */
export const OUTPUT_TRUNCATED_MARKER = '[output truncated:';

/** Whether a step's captured output carries the engine's truncation marker. */
export function isOutputTruncated(content: string | null | undefined): boolean {
  return typeof content === 'string' && content.includes(OUTPUT_TRUNCATED_MARKER);
}
