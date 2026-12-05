import { describe, expect, it } from 'vitest';
import { layoutJson, splitOutput } from './outputJson';

describe('JSON output', () => {
  it('only changes insignificant whitespace, including for large IDs, duplicate/integer keys and escaped strings', () => {
    const raw = String.raw`{"2":9007199254740993,"1":-0,"2":1.20e+03,"s":"\\\"}][{\u0020","empty":[{},[]]}`;
    const layout = layoutJson(raw)!;
    expect(layout.text.replace(/\s/g, '')).toBe(raw);
    expect(JSON.parse(layout.text)).toEqual(JSON.parse(raw));
    expect(layout.text).toContain('\n    {},\n    []\n');
    expect(layout.colors.filter(c => c.kind === 'key').map(c => layout.text.slice(c.start, c.end)))
      .toEqual(['"2"', '"1"', '"2"', '"s"', '"empty"']);
  });

  it('frames adjacent and newline-delimited documents without mistaking quoted braces for boundaries', () => {
    const one = String.raw`{"message":"a }[ \\\" b"}`;
    const docs = [one, '[true, null]', '{\n  "more":{}\n}'];
    const open = '{"next":"still streaming';
    const stream = `${docs[0]}${docs[1]}\r\n${docs[2]}\n${open}`;
    expect(splitOutput(stream).map(b => [b.kind, b.text])).toEqual([
      ...docs.map(s => ['value', s]), ['literal', open],
    ]);
    expect(splitOutput(stream + '"}').map(b => b.kind)).toEqual(['value', 'value', 'value', 'value']);
    expect(splitOutput('\uFEFF\t  ' + one + '\r\n    ' + docs[1]).map(b => b.text)).toEqual([one, docs[1]]);
  });

  it('keeps malformed data legible and bounds work without truncating large/deep output', () => {
    expect(layoutJson('{"x": nope}')).toBeNull();
    const huge = '{"data":"' + 'x'.repeat(600_000) + '"}';
    expect(splitOutput(huge)).toEqual([{ kind: 'literal', text: huge, start: 0, limited: true }]);
    const deep = '['.repeat(1000) + ']'.repeat(1000);
    expect(layoutJson(deep)).toEqual({ text: deep, colors: [] });
  });
});
