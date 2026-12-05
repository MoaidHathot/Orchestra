/** Frame objects/arrays before Markdown sees them (e.g. URLs in JSON must stay strings).
 * Offsets refer to the unmodified stream. A chunk boundary is never a document boundary. */
export interface OutputBlock {
  kind: 'markdown' | 'value' | 'literal';
  start: number;
  text: string;
  limited?: boolean;
}

export const MAX_SOURCE = 512 * 1024;
const MAX_BLOCKS = 256;
const space = (c: string) => c === ' ' || c === '\t' || c === '\n' || c === '\r';

export function looksLikeValue(s: string, start: number): boolean {
  const open = s[start];
  if (open !== '{' && open !== '[') return false;
  let i = start + 1;
  while (space(s[i])) i++;
  if (i === s.length || s[i] === '"') return true;
  if (open === '{') return s[i] === '}';
  return /[\[\]{}\d-]/.test(s[i]) || ['true', 'false', 'null'].some(v => s.startsWith(v, i));
}

function valueEnd(s: string, start: number): number {
  let depth = 0, quoted = false;
  for (let i = start; i < s.length; i++) {
    const c = s[i];
    if (quoted) {
      if (c === '\\') i++; // An escaped quote or bracket does not close anything.
      else if (c === '"') quoted = false;
    } else if (c === '"') quoted = true;
    else if (c === '{' || c === '[') depth++;
    else if ((c === '}' || c === ']') && --depth === 0) return i + 1;
  }
  return -1;
}

export function splitOutput(source: string): OutputBlock[] {
  const blocks: OutputBlock[] = [];
  const push = (kind: OutputBlock['kind'], start: number, end: number) => {
    if (end > start) blocks.push({ kind, start, text: source.slice(start, end) });
  };
  // Avoid running a Markdown parser or building a token DOM for an unbounded log.
  if (source.length > MAX_SOURCE) return [{ kind: 'literal', start: 0, text: source, limited: true }];
  let prose = 0, i = 0;
  const nextLine = (pos: number) => {
    const newline = source.indexOf('\n', pos);
    return newline < 0 ? source.length : newline + 1;
  };
  while (i < source.length) {
    if (blocks.length >= MAX_BLOCKS) { blocks.push({ kind: 'literal', start: prose, text: source.slice(prose), limited: true }); return blocks; }
    let start = i;
    while (source[start] === ' ' || source[start] === '\t' || (start === 0 && source[start] === '\uFEFF')) start++;
    if (!looksLikeValue(source, start)) { i = nextLine(start); continue; }
    const end = valueEnd(source, start);
    if (end < 0) {
      push('markdown', prose, i);
      push('literal', i, source.length); // An unfinished value remains visible, exactly as received.
      return blocks;
    }
    let after = end;
    while (source[after] === ' ' || source[after] === '\t' || source[after] === '\r') after++;
    // A standalone value, not inline prose or a Markdown link like [123](url).
    if (after < source.length && source[after] !== '\n' && !looksLikeValue(source, after)) {
      i = nextLine(end); continue;
    }
    push('markdown', prose, i);
    push('value', start, end);
    i = prose = source[after] === '\n' ? after + 1 : after;
  }
  push('markdown', prose, source.length);
  return blocks;
}

type TokenKind = 'key' | 'string' | 'number' | 'boolean' | 'null';
export interface JsonLayout { text: string; colors: { start: number; end: number; kind: TokenKind }[] }

/** Use the native parser for validation only. Formatting the original lexemes preserves
 * 64-bit IDs, decimal/exponent spelling, duplicate keys, key order and string escapes. */
export function layoutJson(source: string): JsonLayout | null {
  if (source.length > MAX_SOURCE) return null;
  try { JSON.parse(source); } catch { return null; }
  const tokens = source.match(/"(?:[^"\\]|\\[\s\S])*"|[{}\[\],:]|[^\s{}\[\],:"]+/g) ?? [];
  const colors: JsonLayout['colors'] = [];
  const parts: string[] = [];
  let length = 0, depth = 0;
  const add = (s: string) => { parts.push(s); length += s.length; };
  const newline = () => add('\n' + '  '.repeat(depth));
  for (let i = 0; i < tokens.length; i++) {
    const t = tokens[i];
    if (depth > 64 || length > 2 * MAX_SOURCE) return { text: source, colors: [] };
    switch (t) {
      case '{': case '[':
        add(t); depth++;
        if (tokens[i + 1] !== '}' && tokens[i + 1] !== ']') newline();
        break;
      case '}': case ']':
        depth--;
        if (tokens[i - 1] !== '{' && tokens[i - 1] !== '[') newline();
        add(t); break;
      case ',': add(t); newline(); break;
      case ':': add(': '); break;
      default: {
        const start = length;
        add(t);
        if (tokens.length <= 8_000) colors.push({ start, end: length, kind: t[0] === '"'
          ? tokens[i + 1] === ':' ? 'key' : 'string' : t === 'null' ? 'null' : t === 'true' || t === 'false' ? 'boolean' : 'number' });
      }
    }
  }
  return { text: parts.join(''), colors };
}
