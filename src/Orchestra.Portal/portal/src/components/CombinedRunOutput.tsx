import { memo, useState } from 'react';
import type { StepActorStreams } from '../types';
import MarkdownContent from './MarkdownContent';

interface Source { step: string; key: string; actor?: string; text: string }

const SourceOutput = memo(function SourceOutput({ step, actor, text }: Omit<Source, 'key'>) {
  const [expanded, setExpanded] = useState(true);
  const name = actor ? `${step} / ${actor}` : step;
  return <section className="run-output-source" aria-label={`Output from ${name}`}>
    <button type="button" className="run-output-source-title" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
      <span aria-hidden="true">{expanded ? '▾' : '▸'}</span> {name}
    </button>
    {expanded && <MarkdownContent markdown={text} />}
  </section>;
});

/** Use the existing per-actor content buffers, not individual SSE chunks: two steps
 * can emit pieces of two different JSON documents at the same time. Raw remains the
 * chronological stream used by Copy and Download. */
export default function CombinedRunOutput({ raw, streams }: { raw: string; streams: Record<string, StepActorStreams> }) {
  const sources: Source[] = [];
  let length = 0;
  for (const [step, bucket] of Object.entries(streams)) {
    for (const stream of [bucket.main, ...bucket.subagents]) {
      if (!stream.content) continue;
      sources.push({ step, key: JSON.stringify([step, stream.actor?.agentName, stream.key]), actor: stream.actor?.displayName || stream.actor?.agentName, text: stream.content });
      length += stream.content.length;
    }
  }
  // An older host may send unattributed output. Never drop those bytes to produce a grouped view.
  if (!sources.length || length !== raw.length) return <MarkdownContent markdown={raw} />;
  return <>
    <div className="run-output-caption">Grouped by step · Raw shows arrival order</div>
    {sources.map(({ key, ...source }) => <SourceOutput key={key} {...source} />)}
  </>;
}
