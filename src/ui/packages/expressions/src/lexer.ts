import { Decimal, Int64 } from './decimal.ts';
import { type Diagnostic, ExpressionErrors, MAX_SOURCE_LENGTH, error } from './diagnostics.ts';

export type TokenKind =
  | 'eof'
  | 'int'
  | 'decimal'
  | 'string'
  | 'true'
  | 'false'
  | 'null'
  | 'identifier'
  | 'in'
  | '?'
  | ':'
  | '||'
  | '&&'
  | '=='
  | '!='
  | '<'
  | '<='
  | '>'
  | '>='
  | '+'
  | '-'
  | '*'
  | '/'
  | '%'
  | '!'
  | '.'
  | '('
  | ')'
  | '['
  | ']'
  | ','
  | 'bad';

export interface Token {
  readonly kind: TokenKind;
  /** The source text of the token. */
  readonly text: string;
  readonly start: number;
  readonly length: number;
  /** The literal's value: bigint for int, Decimal, string, boolean. */
  readonly value?: bigint | Decimal | string | boolean | null;
}

/** .NET `char.IsWhiteSpace`. */
export function isWhiteSpace(ch: string): boolean {
  const c = ch.charCodeAt(0);
  return (
    (c >= 0x09 && c <= 0x0d) ||
    c === 0x20 ||
    c === 0x85 ||
    c === 0xa0 ||
    c === 0x1680 ||
    (c >= 0x2000 && c <= 0x200a) ||
    c === 0x2028 ||
    c === 0x2029 ||
    c === 0x202f ||
    c === 0x205f ||
    c === 0x3000
  );
}

function isDigit(ch: string | undefined): boolean {
  return ch !== undefined && ch >= '0' && ch <= '9';
}

function isIdentStart(ch: string): boolean {
  return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch === '_';
}

function isIdentPart(ch: string): boolean {
  return isIdentStart(ch) || isDigit(ch);
}

const SIMPLE: Readonly<Record<string, TokenKind>> = {
  '?': '?',
  ':': ':',
  '+': '+',
  '-': '-',
  '*': '*',
  '/': '/',
  '%': '%',
  '.': '.',
  '(': '(',
  ')': ')',
  '[': '[',
  ']': ']',
  ',': ',',
};

/** `int.TryParse(hex, NumberStyles.HexNumber)`: hex digits, white space around allowed. */
function parseHex(text: string): number | undefined {
  const trimmed = text.replace(/^[\t\n\v\f\r ]+|[\t\n\v\f\r ]+$/g, '');
  return /^[0-9a-fA-F]+$/.test(trimmed) ? parseInt(trimmed, 16) : undefined;
}

/** Splits an expression into tokens (spec EXP §4.1); the same tokens and diagnostics as the C# lexer. */
export function tokenize(source: string): { tokens: Token[]; diagnostics: Diagnostic[] } {
  const tokens: Token[] = [];
  const diagnostics: Diagnostic[] = [];
  if (source.length > MAX_SOURCE_LENGTH) {
    diagnostics.push(
      error(ExpressionErrors.TooLong, { max: MAX_SOURCE_LENGTH, length: source.length }, 0, source.length),
    );
    tokens.push({ kind: 'eof', text: '', start: source.length, length: 0 });
    return { tokens, diagnostics };
  }

  let pos = 0;
  const peek = (offset: number): string | undefined => source[pos + offset];
  const unexpected = (found: string, start: number, length: number, expected: string): void => {
    diagnostics.push(error(ExpressionErrors.UnexpectedToken, { found, expected }, start, length));
  };
  const twoChar = (second: string, kind: TokenKind, single: TokenKind | undefined, expected: string): void => {
    const start = pos;
    const first = source[pos] ?? '';
    if (peek(1) === second) {
      pos += 2;
      tokens.push({ kind, text: first + second, start, length: 2 });
    } else {
      pos++;
      if (single === undefined) {
        unexpected(first, start, 1, expected);
        tokens.push({ kind: 'bad', text: first, start, length: 1 });
      } else {
        tokens.push({ kind: single, text: first, start, length: 1 });
      }
    }
  };

  const scanNumber = (start: number): Token => {
    let isDecimal = false;
    while (isDigit(source[pos])) {
      pos++;
    }
    if (source[pos] === '.' && isDigit(peek(1))) {
      isDecimal = true;
      pos++;
      while (isDigit(source[pos])) {
        pos++;
      }
    }
    const text = source.slice(start, pos);
    if (isDecimal) {
      const value = Decimal.tryParse(text);
      if (value !== undefined) {
        return { kind: 'decimal', text, start, length: text.length, value };
      }
      unexpected(text, start, text.length, 'decimal literal');
      return { kind: 'bad', text, start, length: text.length };
    }
    const intValue = Int64.tryParse(text);
    if (intValue !== undefined) {
      return { kind: 'int', text, start, length: text.length, value: intValue };
    }
    // Out of the 64-bit range: a decimal.
    const decimal = Decimal.tryParse(text, false);
    if (decimal !== undefined) {
      return { kind: 'decimal', text, start, length: text.length, value: decimal };
    }
    unexpected(text, start, text.length, 'integer literal');
    return { kind: 'bad', text, start, length: text.length };
  };

  const scanString = (quote: string, start: number): Token => {
    pos++;
    let value = '';
    let closed = false;
    while (pos < source.length) {
      const ch = source[pos] ?? '';
      if (ch === quote) {
        pos++;
        closed = true;
        break;
      }
      if (ch !== '\\') {
        value += ch;
        pos++;
        continue;
      }
      pos++;
      if (pos >= source.length) {
        break;
      }
      const esc = source[pos] ?? '';
      pos++;
      switch (esc) {
        case 'n':
          value += '\n';
          break;
        case 't':
          value += '\t';
          break;
        case 'r':
          value += '\r';
          break;
        case 'u':
          if (pos + 4 <= source.length) {
            const hex = source.slice(pos, pos + 4);
            const code = parseHex(hex);
            value += code === undefined ? `\\u${hex}` : String.fromCharCode(code);
            pos += 4;
          } else {
            value += '\\u';
          }
          break;
        default:
          // \" \' \\ and any other character: the character itself.
          value += esc;
          break;
      }
    }
    const length = pos - start;
    const text = source.slice(start, pos);
    if (!closed) {
      diagnostics.push(error(ExpressionErrors.UnterminatedString, {}, start, length));
      return { kind: 'bad', text, start, length };
    }
    return { kind: 'string', text, start, length, value };
  };

  while (pos < source.length) {
    const ch = source[pos] ?? '';
    if (isWhiteSpace(ch)) {
      pos++;
      continue;
    }
    const start = pos;
    const simple = SIMPLE[ch];
    if (simple !== undefined) {
      pos++;
      tokens.push({ kind: simple, text: ch, start, length: 1 });
      continue;
    }
    switch (ch) {
      case '|':
        twoChar('|', '||', undefined, '||');
        break;
      case '&':
        twoChar('&', '&&', undefined, '&&');
        break;
      case '=':
        twoChar('=', '==', undefined, '==');
        break;
      case '!':
        twoChar('=', '!=', '!', '');
        break;
      case '<':
        twoChar('=', '<=', '<', '');
        break;
      case '>':
        twoChar('=', '>=', '>', '');
        break;
      case '"':
      case "'":
        tokens.push(scanString(ch, start));
        break;
      default:
        if (isDigit(ch)) {
          tokens.push(scanNumber(start));
        } else if (isIdentStart(ch)) {
          while (pos < source.length && isIdentPart(source[pos] ?? '')) {
            pos++;
          }
          const text = source.slice(start, pos);
          switch (text) {
            case 'true':
              tokens.push({ kind: 'true', text, start, length: text.length, value: true });
              break;
            case 'false':
              tokens.push({ kind: 'false', text, start, length: text.length, value: false });
              break;
            case 'null':
              tokens.push({ kind: 'null', text, start, length: text.length, value: null });
              break;
            case 'in':
              tokens.push({ kind: 'in', text, start, length: text.length });
              break;
            default:
              tokens.push({ kind: 'identifier', text, start, length: text.length });
          }
        } else {
          pos++;
          unexpected(ch, start, 1, 'valid token');
          tokens.push({ kind: 'bad', text: ch, start, length: 1 });
        }
    }
  }
  tokens.push({ kind: 'eof', text: '', start: source.length, length: 0 });
  return { tokens, diagnostics };
}
