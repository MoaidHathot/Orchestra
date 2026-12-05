import React, { memo, useMemo } from 'react';
import ReactMarkdown, { type Components } from 'react-markdown';
import rehypeSanitize from 'rehype-sanitize';
import remarkBreaks from 'remark-breaks';
import remarkGfm from 'remark-gfm';
import type { Root } from 'mdast';
import type { Plugin } from 'unified';
import { layoutJson, looksLikeValue, MAX_SOURCE, splitOutput } from '../outputJson';

interface Props {
  markdown: string;
  compact?: boolean;
  className?: string;
}

const JsonCode = memo(function JsonCode({ source }: { source: string }) {
  const layout = useMemo(() => layoutJson(source), [source]);
  if (!layout) return <code>{source}</code>;
  const { text, colors } = layout;
  const children: React.ReactNode[] = [];
  let end = 0;
  for (const token of colors) {
    if (token.start > end) children.push(text.slice(end, token.start));
    children.push(<span key={token.start} className={`json-${token.kind}`}>{text.slice(token.start, token.end)}</span>);
    end = token.end;
  }
  children.push(text.slice(end));
  return <code className="language-json">{children}</code>;
});

const components: Components = {
  a({ node: _node, ...props }) { return <a target="_blank" rel="noreferrer noopener" {...props} />; },
  code({ node: _node, className, children, ...props }) {
    if (className?.split(/\s+/).some(c => c.toLowerCase() === 'language-json') && typeof children === 'string') {
      return <JsonCode source={children.replace(/\n$/, '')} />;
    }
    return <code className={className} {...props}>{children}</code>;
  },
};

// For mixed logs, use Markdown's *actual* paragraph boundaries, not fence regexes:
// lists and existing code blocks retain their semantics, and references on either
// side of a record still belong to one document. Reparse only when we found data.
const remarkOutputJson: Plugin<[], Root> = function () {
  return (tree, file) => {
    const source = String(file);
    let replaced = '', cursor = 0;
    const slots = new Map<number, { lang: string | null; value: string }>();
    for (const node of tree.children) {
      const start = node.position?.start.offset, end = node.position?.end.offset;
      if (node.type !== 'paragraph' || start == null || end == null) continue;
      for (const b of splitOutput(source.slice(start, end))) {
        if (b.kind === 'markdown') continue;
        const from = start + b.start;
        if (node.children.some(child => (child.type === 'link' || child.type === 'linkReference' || child.type === 'inlineCode') &&
          child.position?.start.offset != null && child.position.end.offset != null &&
          child.position.start.offset <= from && from < child.position.end.offset)) continue;
        replaced += source.slice(cursor, from) + '\n\n';
        slots.set(replaced.length, { lang: b.kind === 'value' ? 'json' : null, value: b.text });
        // Never interpolate output into Markdown syntax; restore its literal text on the code node.
        replaced += '```\n```\n\n';
        cursor = from + b.text.length;
      }
    }
    if (!slots.size) return;
    const next = this.parse(replaced + source.slice(cursor)) as Root;
    for (const node of next.children) {
      const slot = slots.get(node.position?.start.offset ?? -1);
      if (node.type === 'code' && slot) Object.assign(node, slot);
    }
    return next;
  };
};

export default memo(function MarkdownContent({ markdown, compact = false, className }: Props): React.JSX.Element {
  const blocks = useMemo(() => {
    if (markdown.length <= MAX_SOURCE && !looksLikeValue(markdown, markdown.search(/\S/))) return null;
    const parts = splitOutput(markdown);
    return parts.some(b => b.kind === 'markdown' && b.text.trim()) ? null : parts;
  }, [markdown]);
  return <div className={['markdown-content', compact && 'markdown-content--compact', className].filter(Boolean).join(' ')}>
    {blocks ? blocks.map(block => block.kind === 'value'
      ? <pre key={block.start} className="output-code"><JsonCode source={block.text} /></pre>
      : block.kind === 'literal'
        ? <React.Fragment key={block.start}>{block.limited && <small>Large output shown as plain text.</small>}
            <pre className="output-code"><code>{block.text}</code></pre></React.Fragment>
        : null) : <ReactMarkdown remarkPlugins={[remarkGfm, remarkOutputJson, remarkBreaks]} rehypePlugins={[rehypeSanitize]}
          skipHtml components={components}>{markdown}</ReactMarkdown>}
  </div>;
});
