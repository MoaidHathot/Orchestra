import React, { useEffect, useState } from 'react';
import type { StepActorStreams, StepTiming } from '../types';
import { formatMs } from './StepTimingBadge';
import { stepStatusLabels, stepStatusLabel } from '../utils';

interface ProgressProps {
  names: string[];
  statuses: Record<string, string>;
  finished: boolean;
}

export function ExecutionLegend({ names, statuses, finished }: ProgressProps) {
  const counts = new Map<string, number>();
  for (const name of names) {
    const status = statuses[name] ?? 'pending';
    counts.set(status, (counts.get(status) ?? 0) + 1);
  }
  return <div className="execution-legend" aria-label="Step status counts">
    {Object.keys(stepStatusLabels).filter(status => counts.has(status)).map(status => (
      <span key={status} className={`step-status-badge ${status}`}>
        {counts.get(status)} {stepStatusLabel(status, finished).toLowerCase()}
      </span>
    ))}
  </div>;
}

interface TimelineProps extends ProgressProps {
  timings?: Record<string, StepTiming>;
  streams: Record<string, StepActorStreams>;
  selected: string | null;
  onSelect: (name: string) => void;
}

/** Time bars represent work in this attempt only. Untimed steps still have selectable rows. */
export function ExecutionTimeline({ names, statuses, finished, timings, streams, selected, onSelect }: TimelineProps) {
  const ticking = !finished && names.some(name => statuses[name] === 'running' || statuses[name] === 'waiting_access');
  const [, tick] = useState(0);
  useEffect(() => {
    if (!ticking) return;
    const timer = window.setInterval(() => tick(n => n + 1), 1000);
    return () => window.clearInterval(timer);
  }, [ticking]);

  const now = Date.now();
  const rows = names.map(name => {
    const status = statuses[name] ?? 'pending';
    const timing = timings?.[name] ?? streams[name]?.main;
    const start = Date.parse(timing?.startedAt ?? '');
    const end = !finished && (status === 'running' || status === 'waiting_access') ? now : Date.parse(timing?.completedAt ?? '');
    const timed = !['completed_restored', 'pending', 'skipped'].includes(status)
      && Number.isFinite(start) && Number.isFinite(end) && end >= start;
    return { name, status, range: timed ? { start, end } : null };
  });
  const ranges = rows.flatMap(row => row.range ? [row.range] : []);
  const min = Math.min(...ranges.map(range => range.start));
  const span = Math.max(1, Math.max(...ranges.map(range => range.end)) - min);
  return <div className="execution-timeline" aria-label="Step timeline">
    <p>Bars show time spent in this attempt. Select a step to inspect it.</p>
    {rows.map(({ name, status, range }) => (
      <button key={name} type="button" className="execution-timeline-row" aria-pressed={selected === name}
        aria-label={`${name}: ${stepStatusLabel(status, finished)}`} onClick={() => onSelect(name)}>
        <span className="timeline-step-name">{name}</span>
        <span className={`step-status-badge ${status}`}>{stepStatusLabel(status, finished)}</span>
        <span className="timeline-track">{range && <span className={`timeline-bar ${status}`} style={{
          left: `${100 * (range.start - min) / span}%`, width: `${100 * (range.end - range.start) / span}%`,
        }} />}</span>
        <span className="timeline-duration">{range ? formatMs(range.end - range.start) : '—'}</span>
      </button>
    ))}
  </div>;
}
