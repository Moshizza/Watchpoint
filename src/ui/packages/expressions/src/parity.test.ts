import { describe, expect, it } from 'vitest';
import { toAstJson } from './ast.ts';
import { compile } from './compile.ts';
import { ExpressionErrors } from './diagnostics.ts';
import { tokenize } from './lexer.ts';
import { parse } from './parser.ts';
import { damerauLevenshtein, findSuggestions } from './suggestions.ts';
import type { DeviceTypeInfo, ExpressionEnvironment } from './types.ts';

// The same cases as the C# T2.06 tests (EXP-U-001…030); the shared vectors (EXP-C-001) cover the rest.

const door: DeviceTypeInfo = {
  id: 'ac.door',
  capabilities: ['doorPosition'],
  properties: { 'doorPosition.position': { valueType: 'enum', enumValues: ['closed', 'open', 'forced'] } },
  attributes: {},
};
const area: DeviceTypeInfo = {
  id: 'ac.area',
  capabilities: ['occupancy', 'doorPosition'],
  properties: { 'occupancy.count': { valueType: 'integer' } },
  attributes: {},
};
const analog: DeviceTypeInfo = {
  id: 'bms.analog',
  capabilities: ['temperature'],
  properties: { 'temperature.value': { valueType: 'decimal' } },
  attributes: {},
};
const env = (...deviceTypes: DeviceTypeInfo[]): ExpressionEnvironment => ({ deviceTypes });

const astOf = (source: string): string => {
  const { ast, diagnostics } = parse(tokenize(source).tokens);
  expect(diagnostics).toEqual([]);
  if (ast === undefined) {
    throw new Error('no AST');
  }
  return toAstJson(ast);
};
const codes = (source: string, e: ExpressionEnvironment = env(), expected: 'bool' | 'any' = 'bool'): string[] =>
  compile(source, e, expected).diagnostics.map((d) => d.code);

describe('lexer, parser and checker parity with C#', () => {
  it('EXP-U-041 lexer: literals, escapes, keywords, operators and token spans', () => {
    const literals = tokenize('42 3.14 9223372036854775808 "a\\"b" \'c\' "\\u0041\\n" true false null in').tokens;
    expect(literals.map((t) => t.kind)).toEqual([
      'int',
      'decimal',
      'decimal',
      'string',
      'string',
      'string',
      'true',
      'false',
      'null',
      'in',
      'eof',
    ]);
    expect(literals[0]?.value).toBe(42n);
    expect(literals[2]?.value?.toString()).toBe('9223372036854775808');
    expect(literals[3]?.value).toBe('a"b');
    expect(literals[5]?.value).toBe('A\n');
    const spans = tokenize('  abc   == 1').tokens;
    expect([spans[0]?.start, spans[0]?.length, spans[1]?.start, spans[1]?.length]).toEqual([2, 3, 8, 2]);
    expect(tokenize('== != <= >= && ||').tokens.map((t) => t.kind)).toEqual([
      '==',
      '!=',
      '<=',
      '>=',
      '&&',
      '||',
      'eof',
    ]);
    const bad = tokenize('#');
    expect(bad.tokens[0]?.kind).toBe('bad');
    expect(bad.diagnostics[0]).toMatchObject({
      code: ExpressionErrors.UnexpectedToken,
      args: { found: '#', expected: 'valid token' },
    });
  });

  it('EXP-U-042 lexer: length limit and unterminated strings', () => {
    const long = tokenize('1'.repeat(2001));
    expect(long.diagnostics).toEqual([
      { severity: 'error', code: ExpressionErrors.TooLong, args: { max: 2000, length: 2001 }, start: 0, length: 2001 },
    ]);
    expect(long.tokens.map((t) => t.kind)).toEqual(['eof']);
    expect(tokenize('"open').diagnostics).toEqual([
      { severity: 'error', code: ExpressionErrors.UnterminatedString, args: {}, start: 0, length: 5 },
    ]);
  });

  it('EXP-U-043 parser: precedence, unary chains, members, lists and conditionals', () => {
    expect(astOf('1 + 2 * 3')).toBe(
      '{"type":"Binary","op":"+","left":{"type":"Literal","kind":"int","value":1},"right":{"type":"Binary","op":"*","left":{"type":"Literal","kind":"int","value":2},"right":{"type":"Literal","kind":"int","value":3}}}',
    );
    expect(astOf('a || b && c')).toContain(
      '"op":"||","left":{"type":"Identifier","name":"a"},"right":{"type":"Binary","op":"&&"',
    );
    expect(astOf('!-x')).toBe(
      '{"type":"Unary","op":"!","operand":{"type":"Unary","op":"-","operand":{"type":"Identifier","name":"x"}}}',
    );
    expect(astOf('device.tags[0].size()')).toBe(
      '{"type":"Call","target":{"type":"IndexAccess","target":{"type":"MemberAccess","target":{"type":"Identifier","name":"device"},"member":"tags"},"index":{"type":"Literal","kind":"int","value":0}},"args":[],"method":"size"}',
    );
    expect(astOf('[1, 2, 3]')).toContain('"type":"List","items":[');
    expect(astOf('a ? b : c')).toBe(
      '{"type":"Conditional","condition":{"type":"Identifier","name":"a"},"trueBranch":{"type":"Identifier","name":"b"},"falseBranch":{"type":"Identifier","name":"c"}}',
    );
  });

  it('EXP-U-044 parser: chained comparison, depth, complexity and list limits; node spans end at the bracket', () => {
    expect(codes('1 < 2 < 3')).toEqual([ExpressionErrors.ChainedComparison]);
    expect(codes('('.repeat(35) + '1' + ')'.repeat(35))).toContain(ExpressionErrors.TooDeep);
    expect(codes(Array.from({ length: 300 }, (_, i) => String(i)).join(' + '))).toContain(ExpressionErrors.TooComplex);
    // 1001 items cannot fit in 2000 characters, so the list limit is checked on hand-built tokens.
    const [open] = tokenize('[').tokens;
    const [one, comma] = tokenize('1,').tokens;
    const [close, eof] = tokenize(']').tokens;
    if (!open || !one || !comma || !close || !eof) {
      throw new Error('tokens');
    }
    const items = Array.from({ length: 1001 }, () => [one, comma])
      .flat()
      .slice(0, -1);
    expect(parse([open, ...items, close, eof]).diagnostics.map((d) => d.code)).toContain(ExpressionErrors.ListTooLarge);
    // Spans of calls, index accesses and lists end at their closing bracket (fixed in both implementations).
    const result = compile('size(1)  > 1', env(), 'bool');
    expect(result.diagnostics[0]).toMatchObject({ code: ExpressionErrors.TypeMismatch, start: 5, length: 1 });
    const call = compile('"a".upper()  + 1', env(), 'any');
    expect(call.diagnostics[0]).toMatchObject({ start: 0, length: 16 });
    const { ast } = parse(tokenize('[1][0]   ').tokens);
    expect([ast?.start, ast?.length]).toEqual([0, 6]);
  });

  it('EXP-U-045 AST JSON is byte-for-byte the C# JSON, including its escaping', () => {
    expect(astOf('"emoji 😀"')).toBe('{"type":"Literal","kind":"string","value":"emoji \\uD83D\\uDE00"}');
    expect(astOf('"é \\u00A0 \\u2028 <&>\'"')).toBe(
      '{"type":"Literal","kind":"string","value":"é \\u00A0 \\u2028 <&>\'"}',
    );
    expect(astOf('"tab\\t\\u0001\\ud800"')).toBe('{"type":"Literal","kind":"string","value":"tab\\t\\u0001\\uFFFD"}');
    expect(astOf('1.50')).toBe('{"type":"Literal","kind":"decimal","value":"1.50"}');
    expect(astOf('9223372036854775807')).toBe('{"type":"Literal","kind":"int","value":9223372036854775807}');
    expect(astOf('null')).toBe('{"type":"Literal","kind":"null","value":null}');
    expect(astOf('f(x)')).toBe(
      '{"type":"Call","target":{"type":"Identifier","name":"f"},"args":[{"type":"Identifier","name":"x"}]}',
    );
    expect(compile('1 + 2', env(), 'any').expression?.toAstJson()).toContain('"type":"Binary"');
  });

  it('EXP-U-046 checker: members from model types, enum values, not-common members', () => {
    expect(codes('device.doorPosition.position == "closed"', env(door))).toEqual([]);
    expect(codes('device.doorPosition.position == "unknownValue"', env(door))).toEqual([
      ExpressionErrors.UnknownEnumValue,
    ]);
    const notCommon = compile('device.doorPosition.position == "open"', env(door, area), 'bool');
    expect(notCommon.diagnostics).toEqual([
      expect.objectContaining({
        code: ExpressionErrors.MemberNotCommon,
        args: { name: 'doorPosition.position', types: 'ac.area' },
      }),
    ]);
    expect(codes('has(device.doorPosition.position)', env(door, area))).toEqual([]);
  });

  it('EXP-U-047 checker: number mixing, null ordering warning, boolean result', () => {
    expect(codes('device.temperature.value > 20', env(analog))).toEqual([]);
    const warning = compile('device.temperature.value > null', env(analog), 'bool');
    expect(warning.success).toBe(true);
    expect(warning.diagnostics).toEqual([
      expect.objectContaining({
        severity: 'warning',
        code: ExpressionErrors.NullComparisonWarning,
        args: { name: 'value' },
      }),
    ]);
    expect(compile('1 + 2', env(), 'bool').diagnostics[0]).toMatchObject({
      code: ExpressionErrors.ResultNotBool,
      args: { actual: 'int' },
    });
    expect(codes('1 + 2', env(), 'any')).toEqual([]);
  });

  it('EXP-U-048 checker: function signatures, calendars and the portable regex subset', () => {
    expect(codes('size(1, 2) == 1')).toEqual([ExpressionErrors.FunctionArguments]);
    expect(codes('inSchedule("night")', { deviceTypes: [], knownCalendars: ['workHours'] })).toEqual([
      ExpressionErrors.UnknownCalendar,
    ]);
    expect(codes('inSchedule("night")')).toEqual([]);
    expect(compile('"a".matches("(?=a)")', env(), 'bool').diagnostics[0]?.args).toEqual({ feature: 'lookaround' });
    expect(compile('"a".matches("(a)\\\\1")', env(), 'bool').diagnostics[0]?.args).toEqual({
      feature: 'backreference',
    });
    expect(codes('"a".matches("[a-")')).toEqual([ExpressionErrors.UnsupportedRegex]);
    expect(codes('"a".matches("^[a-z]+\\\\d*$")')).toEqual([]);
  });

  it('EXP-U-049 checker suggestions: Damerau-Levenshtein distance up to 2, nearest first', () => {
    expect(damerauLevenshtein('positin', 'position')).toBe(1);
    expect(damerauLevenshtein('ab', 'ba')).toBe(1);
    expect(findSuggestions('sise', ['size', 'has', 'abs', 'string'])).toEqual(['size']);
    const typo = compile('device.doorPosition.positin == "open"', env(door), 'bool');
    expect(typo.diagnostics[0]?.args).toEqual({
      name: 'doorPosition.positin',
      on: 'device',
      suggestions: 'doorPosition.position',
    });
    expect(compile('nwo', env(), 'any').diagnostics[0]?.args).toMatchObject({ suggestions: 'now' });
  });

  it('EXP-U-050 compile result: referenced properties, refs, calendars and use of now', () => {
    const e: ExpressionEnvironment = { deviceTypes: [door], refs: { zone: [area] } };
    const result = compile(
      'device.doorPosition.position == "open" && refs.zone.occupancy.count > 0 && inSchedule("work") && ago(duration("PT1M")) < now',
      e,
      'bool',
    );
    expect(result.success).toBe(true);
    expect(result.expression).toMatchObject({
      referencedProperties: ['doorPosition.position', 'occupancy.count'],
      referencedRefs: ['zone'],
      referencedCalendars: ['work'],
      usesNow: true,
      resultType: { kind: 'bool' },
    });
    expect(compile('1 == 1', e, 'bool').expression?.usesNow).toBe(false);
  });
});
