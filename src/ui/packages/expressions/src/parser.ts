import type { AstNode, LiteralNode } from './ast.ts';
import { type Diagnostic, type DiagnosticArg, ExpressionErrors, error } from './diagnostics.ts';
import type { Decimal } from './decimal.ts';
import type { Token, TokenKind } from './lexer.ts';

const MAX_NODES = 500;
const MAX_DEPTH = 32;
const MAX_LIST_ITEMS = 1000;

const RELATION_OPS: ReadonlySet<TokenKind> = new Set(['==', '!=', '<', '<=', '>', '>=', 'in']);

/** Parses tokens into an AST (spec EXP §4.2): the same nodes, spans and diagnostics as the C# parser. */
export function parse(tokens: readonly Token[]): { ast: AstNode | undefined; diagnostics: Diagnostic[] } {
  const diagnostics: Diagnostic[] = [];
  const last = tokens[tokens.length - 1];
  if (last === undefined) {
    return { ast: undefined, diagnostics };
  }
  let pos = 0;
  let nodeCount = 0;
  let depth = 0;

  const current = (): Token => tokens[pos] ?? last;
  const advance = (): Token => {
    const cur = current();
    if (pos < tokens.length - 1) {
      pos++;
    }
    return cur;
  };
  const match = (kind: TokenKind): boolean => {
    if (current().kind === kind) {
      advance();
      return true;
    }
    return false;
  };
  const previousEnd = (): number => {
    const prev = tokens[pos - 1];
    return prev === undefined ? 0 : prev.start + prev.length;
  };
  const report = (code: string, start: number, length: number, args: Record<string, DiagnosticArg>): void => {
    diagnostics.push(error(code, args, start, length));
  };
  const expected = (what: string): void => {
    const cur = current();
    report(ExpressionErrors.UnexpectedToken, cur.start, cur.length, { found: cur.text, expected: what });
  };
  const record = <T extends AstNode>(node: T): T => {
    nodeCount++;
    if (nodeCount > MAX_NODES && !diagnostics.some((d) => d.code === ExpressionErrors.TooComplex)) {
      report(ExpressionErrors.TooComplex, node.start, node.length, { max: MAX_NODES });
    }
    return node;
  };

  const parseExpression = (): AstNode | undefined => {
    depth++;
    if (depth > MAX_DEPTH && !diagnostics.some((d) => d.code === ExpressionErrors.TooDeep)) {
      const cur = current();
      report(ExpressionErrors.TooDeep, cur.start, cur.length, { max: MAX_DEPTH });
    }
    try {
      return parseConditional();
    } finally {
      depth--;
    }
  };

  const parseConditional = (): AstNode | undefined => {
    const condition = parseOr();
    if (condition === undefined) {
      return undefined;
    }
    if (!match('?')) {
      return condition;
    }
    const trueBranch = parseExpression();
    if (trueBranch === undefined) {
      expected('expression');
      return undefined;
    }
    if (!match(':')) {
      expected(':');
      return undefined;
    }
    const falseBranch = parseExpression();
    if (falseBranch === undefined) {
      expected('expression');
      return undefined;
    }
    const start = condition.start;
    return record({
      type: 'Conditional',
      condition,
      trueBranch,
      falseBranch,
      start,
      length: falseBranch.start + falseBranch.length - start,
    });
  };

  const binaryLoop = (next: () => AstNode | undefined, isOp: (kind: TokenKind) => boolean): AstNode | undefined => {
    let left: AstNode | undefined = next();
    if (left === undefined) {
      return undefined;
    }
    while (isOp(current().kind)) {
      const op = advance().text;
      const right = next();
      if (right === undefined) {
        expected('expression');
        return undefined;
      }
      const start: number = left.start;
      const node: AstNode = { type: 'Binary', op, left, right, start, length: right.start + right.length - start };
      left = record(node);
    }
    return left;
  };

  const parseOr = (): AstNode | undefined => binaryLoop(parseAnd, (k) => k === '||');
  const parseAnd = (): AstNode | undefined => binaryLoop(parseRelation, (k) => k === '&&');

  const parseRelation = (): AstNode | undefined => {
    const left = parseAddition();
    if (left === undefined) {
      return undefined;
    }
    if (!RELATION_OPS.has(current().kind)) {
      return left;
    }
    const op = advance().text;
    const right = parseAddition();
    if (right === undefined) {
      expected('expression');
      return undefined;
    }
    const start = left.start;
    const rel = record({ type: 'Binary', op, left, right, start, length: right.start + right.length - start } as const);
    // CEL relations are non-associative: a < b < c is a syntax error.
    if (RELATION_OPS.has(current().kind)) {
      const chained = current();
      report(ExpressionErrors.ChainedComparison, chained.start, chained.length, {});
      return undefined;
    }
    return rel;
  };

  const parseAddition = (): AstNode | undefined => binaryLoop(parseMultiplication, (k) => k === '+' || k === '-');
  const parseMultiplication = (): AstNode | undefined =>
    binaryLoop(parseUnary, (k) => k === '*' || k === '/' || k === '%');

  const parseUnary = (): AstNode | undefined => {
    const kind = current().kind;
    if (kind !== '!' && kind !== '-') {
      return parseMember();
    }
    const opToken = advance();
    const operand = parseUnary();
    if (operand === undefined) {
      expected('expression');
      return undefined;
    }
    const start = opToken.start;
    return record({
      type: 'Unary',
      op: opToken.text,
      operand,
      start,
      length: operand.start + operand.length - start,
    });
  };

  const parseArguments = (close: ')' | ']'): AstNode[] | undefined => {
    const list: AstNode[] = [];
    if (current().kind === close) {
      advance();
      return list;
    }
    for (;;) {
      const arg = parseExpression();
      if (arg === undefined) {
        expected('expression');
        return undefined;
      }
      list.push(arg);
      if (match(',')) {
        continue;
      }
      if (match(close)) {
        return list;
      }
      expected(close);
      return undefined;
    }
  };

  const parseMember = (): AstNode | undefined => {
    let target = parsePrimary();
    if (target === undefined) {
      return undefined;
    }
    for (;;) {
      if (match('.')) {
        if (current().kind !== 'identifier') {
          expected('identifier');
          return undefined;
        }
        const ident = advance();
        if (match('(')) {
          const args = parseArguments(')');
          if (args === undefined) {
            return undefined;
          }
          target = record({
            type: 'Call',
            target,
            method: ident.text,
            args,
            start: target.start,
            length: previousEnd() - target.start,
          });
        } else {
          target = record({
            type: 'MemberAccess',
            target,
            member: ident.text,
            start: target.start,
            length: ident.start + ident.length - target.start,
          });
        }
      } else if (match('[')) {
        const index = parseExpression();
        if (index === undefined) {
          expected('expression');
          return undefined;
        }
        if (!match(']')) {
          expected(']');
          return undefined;
        }
        target = record({
          type: 'IndexAccess',
          target,
          index,
          start: target.start,
          length: previousEnd() - target.start,
        });
      } else {
        return target;
      }
    }
  };

  const literal = (token: Token, node: Omit<LiteralNode, 'type' | 'start' | 'length'>): AstNode =>
    record({ type: 'Literal', ...node, start: token.start, length: token.length } as LiteralNode);

  const parsePrimary = (): AstNode | undefined => {
    const cur = current();
    switch (cur.kind) {
      case 'true':
      case 'false':
        advance();
        return literal(cur, { kind: 'bool', value: cur.kind === 'true' });
      case 'null':
        advance();
        return literal(cur, { kind: 'null', value: null });
      case 'int':
        advance();
        return literal(cur, { kind: 'int', value: cur.value as bigint });
      case 'decimal':
        advance();
        return literal(cur, { kind: 'decimal', value: cur.value as Decimal });
      case 'string':
        advance();
        return literal(cur, { kind: 'string', value: cur.value as string });
      case 'identifier': {
        const ident = advance();
        if (!match('(')) {
          return record({ type: 'Identifier', name: ident.text, start: ident.start, length: ident.length });
        }
        const target = record({ type: 'Identifier', name: ident.text, start: ident.start, length: ident.length });
        const args = parseArguments(')');
        if (args === undefined) {
          return undefined;
        }
        return record({ type: 'Call', target, args, start: ident.start, length: previousEnd() - ident.start });
      }
      case '(': {
        advance();
        const inner = parseExpression();
        if (inner === undefined) {
          expected('expression');
          return undefined;
        }
        if (!match(')')) {
          expected(')');
          return undefined;
        }
        return inner;
      }
      case '[': {
        const bracket = advance();
        const items = parseArguments(']');
        if (items === undefined) {
          return undefined;
        }
        if (items.length > MAX_LIST_ITEMS) {
          report(ExpressionErrors.ListTooLarge, bracket.start, previousEnd() - bracket.start, {
            count: items.length,
            max: MAX_LIST_ITEMS,
          });
          return undefined;
        }
        return record({ type: 'List', items, start: bracket.start, length: previousEnd() - bracket.start });
      }
      default:
        report(ExpressionErrors.UnexpectedToken, cur.start, cur.length > 0 ? cur.length : 1, {
          found: cur.text,
          expected: 'expression',
        });
        return undefined;
    }
  };

  if (current().kind === 'eof') {
    return { ast: undefined, diagnostics };
  }
  const ast = parseExpression();
  const cur = current();
  if (cur.kind !== 'eof' && diagnostics.every((d) => d.severity !== 'error')) {
    report(ExpressionErrors.UnexpectedToken, cur.start, cur.length, { found: cur.text, expected: 'end of expression' });
  }
  return { ast, diagnostics };
}
