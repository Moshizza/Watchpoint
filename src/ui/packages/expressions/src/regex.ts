/**
 * The portable regular-expression subset of `matches` (spec EXP §4.4): .NET syntax and semantics
 * (`RegexOptions.NonBacktracking`, no options) translated to a JavaScript `RegExp` with the `v` flag.
 *
 * Translated: literals, `.`, `^`, `$`, `\A`, `\z`, `\Z`, classes with ranges and negation, `\d \D
 * \w \W \s \S \b \B` with their Unicode .NET meaning, `\p{..}`/`\P{..}` general categories, the
 * escapes `\t \n \r \f \v \e \a \xHH \uHHHH \cX`, groups `(...)`, `(?:...)`, `(?<name>...)`,
 * `(?'name'...)`, comments `(?#...)`, a leading `(?i)`, alternation and all quantifiers (greedy and lazy).
 * Rejected in both implementations: lookaround and backreferences. Rejected here only (the C#
 * engine accepts them, so vectors avoid them): other inline options, `\G`, class subtraction,
 * Unicode block names (`\p{IsGreek}`) and named backreferences.
 */

const WORD = '\\p{L}\\p{Mn}\\p{Nd}\\p{Pc}';
const SPACE = '\\f\\n\\r\\t\\v\\u{85}\\p{Z}';
const CATEGORIES = new Set([
  'L',
  'Lu',
  'Ll',
  'Lt',
  'Lm',
  'Lo',
  'M',
  'Mn',
  'Mc',
  'Me',
  'N',
  'Nd',
  'Nl',
  'No',
  'P',
  'Pc',
  'Pd',
  'Ps',
  'Pe',
  'Pi',
  'Pf',
  'Po',
  'S',
  'Sm',
  'Sc',
  'Sk',
  'So',
  'Z',
  'Zs',
  'Zl',
  'Zp',
  'C',
  'Cc',
  'Cf',
  'Cs',
  'Co',
  'Cn',
]);

export class UnsupportedRegexError extends Error {}

function literal(code: number): string {
  const ch = String.fromCharCode(code);
  return /[A-Za-z0-9]/.test(ch) ? ch : `\\u{${code.toString(16)}}`;
}

function isHex(text: string): boolean {
  return /^[0-9A-Fa-f]+$/.test(text);
}

/** Translates a .NET pattern to a JavaScript `v`-flag RegExp source and flags; throws outside the subset. */
export function translateRegex(pattern: string): { source: string; flags: string } {
  // A leading (?i) becomes the `i` flag; other inline options are not supported.
  const ignoreCase = pattern.startsWith('(?i)');
  let pos = ignoreCase ? 4 : 0;
  let out = '';
  const fail = (message: string): never => {
    throw new UnsupportedRegexError(message);
  };

  /** Reads an escape after `\\`: one code unit, or a class fragment (valid inside a `v`-flag class). */
  const readEscape = (): { code: number } | { fragment: string } => {
    const ch = pattern[pos++];
    if (ch === undefined) {
      return fail('Illegal \\ at end of pattern.');
    }
    switch (ch) {
      case 'd':
        return { fragment: '\\p{Nd}' };
      case 'D':
        return { fragment: '\\P{Nd}' };
      case 'w':
        return { fragment: WORD };
      case 'W':
        return { fragment: `[^${WORD}]` };
      case 's':
        return { fragment: SPACE };
      case 'S':
        return { fragment: `[^${SPACE}]` };
      case 'b':
        // Inside a class only (outside it is a word boundary): backspace.
        return { code: 8 };
      case 't':
        return { code: 9 };
      case 'n':
        return { code: 10 };
      case 'r':
        return { code: 13 };
      case 'f':
        return { code: 12 };
      case 'v':
        return { code: 11 };
      case 'e':
        return { code: 27 };
      case 'a':
        return { code: 7 };
      case 'x': {
        const hex = pattern.slice(pos, pos + 2);
        if (hex.length < 2 || !isHex(hex)) {
          return fail('Insufficient hexadecimal digits.');
        }
        pos += 2;
        return { code: parseInt(hex, 16) };
      }
      case 'u': {
        const hex = pattern.slice(pos, pos + 4);
        if (hex.length < 4 || !isHex(hex)) {
          return fail('Insufficient hexadecimal digits.');
        }
        pos += 4;
        return { code: parseInt(hex, 16) };
      }
      case 'c': {
        const letter = pattern[pos++];
        if (letter === undefined || !/[A-Za-z]/.test(letter)) {
          return fail('Missing control character.');
        }
        return { code: letter.toUpperCase().charCodeAt(0) - 64 };
      }
      case 'p':
      case 'P': {
        const match = /^\{([^}]*)\}/.exec(pattern.slice(pos));
        if (match === null) {
          return fail('Incomplete \\p{X} character escape.');
        }
        const name = match[1] ?? '';
        if (!CATEGORIES.has(name)) {
          return fail(`Unsupported Unicode category {${name}}.`);
        }
        pos += match[0].length;
        return { fragment: `\\${ch}{${name}}` };
      }
      case '0': {
        // Octal: up to two more digits.
        const octal = /^[0-7]{0,2}/.exec(pattern.slice(pos))?.[0] ?? '';
        pos += octal.length;
        return { code: parseInt(`0${octal}`, 8) };
      }
      default:
        if (/[A-Za-z0-9_]/.test(ch)) {
          return fail(`Unrecognized escape sequence \\${ch}.`);
        }
        return { code: ch.charCodeAt(0) };
    }
  };

  const readClass = (): string => {
    // After '['.
    let negated = false;
    if (pattern[pos] === '^') {
      negated = true;
      pos++;
    }
    let body = '';
    let first = true;
    let previous: number | undefined;
    for (;;) {
      const ch = pattern[pos];
      if (ch === undefined) {
        return fail('Unterminated [] set.');
      }
      if (ch === ']' && !first) {
        pos++;
        break;
      }
      first = false;
      pos++;
      let code: number | undefined;
      if (ch === '\\') {
        const escape = readEscape();
        if ('fragment' in escape) {
          body += escape.fragment;
          previous = undefined;
          continue;
        }
        code = escape.code;
      } else if (ch === '-' && previous !== undefined && pattern[pos] !== ']' && pattern[pos] !== undefined) {
        if (pattern[pos] === '[') {
          return fail('Character class subtraction is not supported.');
        }
        // A range: previous-next.
        let next: number;
        const nextCh = pattern[pos++] ?? '';
        if (nextCh === '\\') {
          const escape = readEscape();
          if ('fragment' in escape) {
            return fail('A subtraction must be the last element in a character class.');
          }
          next = escape.code;
        } else {
          next = nextCh.charCodeAt(0);
        }
        if (next < previous) {
          return fail('[x-y] range in reverse order.');
        }
        body += `-${literal(next)}`;
        previous = undefined;
        continue;
      } else {
        code = ch.charCodeAt(0);
      }
      body += literal(code);
      previous = code;
    }
    return negated ? `[^${body}]` : `[${body}]`;
  };

  let groupDepth = 0;
  while (pos < pattern.length) {
    const ch = pattern[pos++] ?? '';
    switch (ch) {
      case '\\': {
        const next = pattern[pos];
        if (next === 'A') {
          pos++;
          out += '^';
          break;
        }
        if (next === 'z') {
          pos++;
          out += '$';
          break;
        }
        if (next === 'Z') {
          pos++;
          out += '(?=\\n?$)';
          break;
        }
        if (next === 'b' || next === 'B') {
          pos++;
          const w = `[${WORD}]`;
          const boundary = `(?:(?<=${w})(?!${w})|(?<!${w})(?=${w}))`;
          out += next === 'b' ? boundary : `(?!${boundary})`;
          break;
        }
        if (next === 'G' || next === 'k') {
          fail(`\\${next} is not supported.`);
        }
        const escape = readEscape();
        out += 'fragment' in escape ? `[${escape.fragment}]` : literal(escape.code);
        break;
      }
      case '.':
        out += '[^\\n]';
        break;
      case '^':
        out += '^';
        break;
      case '$':
        out += '(?=\\n?$)';
        break;
      case '[':
        out += readClass();
        break;
      case '(': {
        if (pattern[pos] !== '?') {
          groupDepth++;
          out += '(';
          break;
        }
        const rest = pattern.slice(pos + 1);
        if (rest.startsWith(':')) {
          pos += 2;
          groupDepth++;
          out += '(?:';
        } else if (rest.startsWith('#')) {
          const end = pattern.indexOf(')', pos);
          if (end < 0) {
            fail('Unterminated (?#...) comment.');
          }
          pos = end + 1;
        } else {
          const named = /^(?:<([A-Za-z_][A-Za-z0-9_]*)>|'([A-Za-z_][A-Za-z0-9_]*)')/.exec(rest);
          if (named === null) {
            fail('This group construct is not supported.');
          } else {
            pos += 1 + named[0].length;
            groupDepth++;
            out += `(?<${named[1] ?? named[2] ?? ''}>`;
          }
        }
        break;
      }
      case ')':
        if (groupDepth === 0) {
          fail('Too many )s.');
        }
        groupDepth--;
        out += ')';
        break;
      case '|':
      case '*':
      case '+':
      case '?':
        out += ch;
        break;
      case '{': {
        const quantifier = /^\d+(?:,\d*)?\}/.exec(pattern.slice(pos));
        if (quantifier === null) {
          out += literal(ch.charCodeAt(0));
        } else {
          out += `{${quantifier[0]}`;
          pos += quantifier[0].length;
        }
        break;
      }
      default:
        out += literal(ch.charCodeAt(0));
    }
  }
  if (groupDepth > 0) {
    fail('Not enough )s.');
  }
  return { source: out, flags: ignoreCase ? 'iv' : 'v' };
}

const LOOKAROUND = /\(\?<?[=!]/;
const BACKREFERENCE = /\\[1-9]/;

/** The `expr.regex.unsupported` feature of a pattern, or undefined when the pattern is accepted. */
export function unsupportedRegexFeature(pattern: string): string | undefined {
  if (LOOKAROUND.test(pattern)) {
    return 'lookaround';
  }
  if (BACKREFERENCE.test(pattern)) {
    return 'backreference';
  }
  try {
    const { source, flags } = translateRegex(pattern);
    new RegExp(source, flags);
    return undefined;
  } catch (e) {
    return e instanceof Error ? e.message : String(e);
  }
}

const cache = new Map<string, RegExp>();

/** The compiled JavaScript RegExp of a .NET pattern (cached); throws when the pattern is unsupported. */
export function compileRegex(pattern: string): RegExp {
  let regex = cache.get(pattern);
  if (regex === undefined) {
    const { source, flags } = translateRegex(pattern);
    regex = new RegExp(source, flags);
    if (cache.size > 256) {
      cache.clear();
    }
    cache.set(pattern, regex);
  }
  return regex;
}
