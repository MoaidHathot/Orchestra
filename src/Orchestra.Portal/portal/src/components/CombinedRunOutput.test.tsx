import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, it, expect } from 'vitest';
import '@testing-library/jest-dom';
import type { ActorStream } from '../types';
import CombinedRunOutput from './CombinedRunOutput';

const main = (content: string): ActorStream => ({ key: 'main', actor: null, content, reasoning: '', events: [], startedAt: '2026-01-01T10:00:00Z' });

describe('combined run output', () => {
  it('keeps interleaved chunks with their source, including delegated actors; promotes a partial value when it closes', () => {
    const initial = '{"count":';
    const child = { ...main('[true]'), key: 'call-1', actor: { agentName: 'reader', depth: 1, toolCallId: 'call-1' } };
    const renderStream = (suffix: string) => <CombinedRunOutput raw={initial + '# Another step' + '[true]' + suffix}
      streams={{ lookup: { main: main(initial + suffix), subagents: [child] }, report: { main: main('# Another step'), subagents: [] } }} />;
    const { rerender } = render(renderStream(''));
    const lookup = screen.getByRole('region', { name: 'Output from lookup' });
    expect(lookup.querySelector('pre')?.textContent).toBe(initial);
    expect(lookup.querySelector('code.language-json')).toBeNull();
    rerender(renderStream('7}'));
    expect(lookup.querySelector('.json-number')).toHaveTextContent('7');
    expect(screen.getByRole('region', { name: 'Output from lookup / reader' }).querySelector('.json-boolean')).toHaveTextContent('true');
    expect(screen.getByRole('heading', { name: 'Another step' })).toBeVisible();
    fireEvent.click(within(lookup).getByRole('button'));
    expect(within(lookup).getByRole('button')).toHaveAttribute('aria-expanded', 'false');
    expect(lookup.querySelector('pre')).toBeNull();
  });

  it('keeps unattributed bytes when an older host provided incomplete source attribution', () => {
    render(<CombinedRunOutput raw={'unattributed note\n{"ok":true}'} streams={{ only: { main: main('{"ok":true}'), subagents: [] } }} />);
    expect(screen.getByText('unattributed note')).toBeVisible();
    expect(screen.getByText('true')).toHaveClass('json-boolean');
  });
});
