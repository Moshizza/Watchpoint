import type { AstNode, BinaryNode, MemberAccessNode } from './ast.ts';
import { rootVariable, variableMemberPath } from './ast.ts';
import { buildMemberPath } from './checker.ts';
import { Decimal, DecimalDivideByZeroError, Int64 } from './decimal.ts';
import { ExpressionErrors } from './diagnostics.ts';
import { compileRegex } from './regex.ts';
import { isKnownTimeZone, localParts, msToTicks, parseIsoTimestamp, parseXmlDuration, ticksToMs } from './time.ts';
import { FALSE, NULL, type Value, bool, strictEquals } from './values.ts';

/** An object of the evaluation context (C# `IExprObject`). */
export interface ExprObject {
  /** A member by its dotted path below the object (`doorPosition.position`); undefined when absent. */
  getMember(path: string): Value | undefined;
  /** Whether the member exists with a value (`has(...)`). */
  hasMember(path: string): boolean;
  /** A method such as `device.quality("cap.prop")`; undefined when the object has no such method. */
  callMethod(name: string, args: readonly Value[]): Value | undefined;
}

/** What an evaluation reads (C# `IEvaluationContext`). */
export interface EvaluationContext {
  /** Current instant, epoch milliseconds. */
  readonly now: number;
  /** IANA id of the site time zone. */
  readonly siteTimeZone: string;
  getVariable(name: string): ExprObject | undefined;
  inSchedule(calendarKey: string, at: number): boolean;
  callFunction?(name: string, args: readonly Value[]): Value | undefined;
}

/** The result of an evaluation: a value, or the error code that replaced it (C# `EvalResult`). */
export interface EvalResult {
  readonly value: Value;
  readonly errorCode?: string;
}

const MAX_STEPS = 10_000;

class LimitExceeded extends Error {}
/** Any failure the C# implementation gets as an exception (overflow, invalid cast…): `expr.eval.error`. */
class EvalFailure extends Error {}

const ok = (value: Value): EvalResult => ({ value });
const fail = (errorCode: string, value: Value = NULL): EvalResult => ({ value, errorCode });
const evalError = (): EvalResult => fail(ExpressionErrors.EvalError);

function toDecimal(value: Value): Decimal {
  if (value.k === 'dec') {
    return value.v;
  }
  if (value.k === 'int') {
    return Decimal.fromInt(value.v);
  }
  throw new EvalFailure('not a number');
}

const isNumber = (value: Value): boolean => value.k === 'int' || value.k === 'dec';

function checkedInt(value: bigint): bigint {
  if (value < Int64.min || value > Int64.max) {
    throw new EvalFailure('overflow');
  }
  return value;
}

/** .NET `(int)` cast of a long: keeps the low 32 bits. */
const toInt32 = (value: bigint): number => Number(BigInt.asIntN(32, value));

/** `ToLowerInvariant`/`ToUpperInvariant`: simple one-to-one case mapping per UTF-16 code unit. */
function mapCase(text: string, upper: boolean): string {
  let out = '';
  for (const ch of text) {
    if (ch.length > 1) {
      out += ch;
      continue;
    }
    const mapped = upper ? ch.toUpperCase() : ch.toLowerCase();
    out += mapped.length === 1 ? mapped : ch;
  }
  return out;
}

function equal(left: Value, right: Value): boolean {
  if (left.k === 'null' || right.k === 'null') {
    return left.k === right.k;
  }
  if (isNumber(left) && isNumber(right)) {
    return toDecimal(left).compare(toDecimal(right)) === 0;
  }
  if ((left.k === 'str' || left.k === 'enum') && (right.k === 'str' || right.k === 'enum')) {
    return left.v === right.v;
  }
  return strictEquals(left, right);
}

function compareOrdinal(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

function compare(left: Value, right: Value): number | undefined {
  if (isNumber(left) && isNumber(right)) {
    return toDecimal(left).compare(toDecimal(right));
  }
  if (left.k === 'ts' && right.k === 'ts') {
    return Math.sign(left.v - right.v);
  }
  if (left.k === 'dur' && right.k === 'dur') {
    return left.v < right.v ? -1 : left.v > right.v ? 1 : 0;
  }
  if (left.k === 'str' && right.k === 'str') {
    return compareOrdinal(left.v, right.v);
  }
  return undefined;
}

function timestamp(ticks: bigint): Value {
  const ms = ticksToMs(ticks);
  if (ms === undefined) {
    throw new EvalFailure('instant out of range');
  }
  return { k: 'ts', v: ms };
}

function arithmetic(op: string, l: Value, r: Value): EvalResult {
  if (op === '+' && l.k === 'str' && r.k === 'str') {
    return ok({ k: 'str', v: l.v + r.v });
  }
  if ((op === '+' || op === '-') && l.k === 'ts' && r.k === 'dur') {
    return ok(timestamp(msToTicks(l.v) + (op === '+' ? r.v : -r.v)));
  }
  if (op === '-' && l.k === 'ts' && r.k === 'ts') {
    return ok({ k: 'dur', v: msToTicks(l.v) - msToTicks(r.v) });
  }
  if (!isNumber(l) || !isNumber(r)) {
    return evalError();
  }
  if (l.k === 'dec' || r.k === 'dec') {
    const a = toDecimal(l);
    const b = toDecimal(r);
    try {
      switch (op) {
        case '+':
          return ok({ k: 'dec', v: a.add(b) });
        case '-':
          return ok({ k: 'dec', v: a.sub(b) });
        case '*':
          return ok({ k: 'dec', v: a.mul(b) });
        case '/':
          return ok({ k: 'dec', v: a.div(b) });
        default:
          return ok({ k: 'dec', v: a.mod(b) });
      }
    } catch (e) {
      if (e instanceof DecimalDivideByZeroError) {
        return fail(ExpressionErrors.EvalDivisionByZero);
      }
      throw e;
    }
  }
  const a = (l as { v: bigint }).v;
  const b = (r as { v: bigint }).v;
  switch (op) {
    case '+':
      return ok({ k: 'int', v: Int64.wrap(a + b) });
    case '-':
      return ok({ k: 'int', v: Int64.wrap(a - b) });
    case '*':
      return ok({ k: 'int', v: Int64.wrap(a * b) });
    default:
      if (b === 0n) {
        return fail(ExpressionErrors.EvalDivisionByZero);
      }
      if (a === Int64.min && b === -1n) {
        // long.MinValue / -1 and % -1 throw OverflowException in .NET.
        throw new EvalFailure('overflow');
      }
      return ok({ k: 'int', v: op === '/' ? a / b : a % b });
  }
}

/** Evaluates a checked AST (spec EXP §4.4): the same values and error codes as the C# `Evaluator`. */
export function evaluate(root: AstNode, context: EvaluationContext): EvalResult {
  let steps = 0;

  const ev = (node: AstNode): EvalResult => {
    steps++;
    if (steps > MAX_STEPS) {
      throw new LimitExceeded();
    }
    switch (node.type) {
      case 'Literal':
        switch (node.kind) {
          case 'bool':
            return ok(bool(node.value));
          case 'int':
            return ok({ k: 'int', v: node.value });
          case 'decimal':
            return ok({ k: 'dec', v: node.value });
          case 'string':
            return ok({ k: 'str', v: node.value });
          case 'null':
            return ok(NULL);
        }
        return ok(NULL);
      case 'Identifier':
        return ok(node.name === 'now' ? { k: 'ts', v: context.now } : NULL);
      case 'MemberAccess':
        return memberAccess(node);
      case 'IndexAccess': {
        const target = ev(node.target);
        if (target.errorCode !== undefined) {
          return target;
        }
        const index = ev(node.index);
        if (index.errorCode !== undefined) {
          return index;
        }
        if (target.value.k === 'list' && index.value.k === 'int') {
          const i = toInt32(index.value.v);
          const item = target.value.v[i];
          return i < 0 || item === undefined ? fail(ExpressionErrors.EvalIndexOutOfRange) : ok(item);
        }
        return evalError();
      }
      case 'Call':
        if (node.method !== undefined) {
          return methodCall(node.target, node.method, node.args);
        }
        return node.target.type === 'Identifier' ? functionCall(node.target.name, node.args) : evalError();
      case 'Unary': {
        const res = ev(node.operand);
        if (res.errorCode !== undefined) {
          return res;
        }
        const v = res.value;
        if (node.op === '!') {
          return v.k === 'bool' ? ok(bool(!v.v)) : evalError();
        }
        if (v.k === 'int') {
          return ok({ k: 'int', v: Int64.wrap(-v.v) });
        }
        return v.k === 'dec' ? ok({ k: 'dec', v: v.v.neg() }) : evalError();
      }
      case 'Binary':
        return binary(node);
      case 'Conditional': {
        const cond = ev(node.condition);
        if (cond.errorCode !== undefined) {
          return cond;
        }
        if (cond.value.k !== 'bool') {
          return evalError();
        }
        return cond.value.v ? ev(node.trueBranch) : ev(node.falseBranch);
      }
      case 'List': {
        const items: Value[] = [];
        for (const item of node.items) {
          const r = ev(item);
          if (r.errorCode !== undefined) {
            return r;
          }
          items.push(r.value);
        }
        return ok({ k: 'list', v: items });
      }
    }
  };

  const memberAccess = (node: MemberAccessNode): EvalResult => {
    const root = rootVariable(node);
    const path = variableMemberPath(node);
    if (root !== undefined && path !== undefined) {
      const obj = context.getVariable(root);
      if (obj !== undefined) {
        return ok(obj.getMember(path) ?? NULL);
      }
    }
    const target = ev(node.target);
    if (target.errorCode !== undefined) {
      return target;
    }
    if (target.value.k === 'ts') {
      return timestampMember(target.value.v, node.member, undefined);
    }
    return ok(NULL);
  };

  const timestampMember = (ms: number, member: string, tz: string | undefined): EvalResult => {
    const zone = tz !== undefined && tz !== '' && isKnownTimeZone(tz) ? tz : context.siteTimeZone;
    const parts = localParts(ms, zone);
    switch (member) {
      case 'hour':
        return ok({ k: 'int', v: BigInt(parts.hour) });
      case 'minute':
        return ok({ k: 'int', v: BigInt(parts.minute) });
      case 'dayOfWeek':
        return ok({ k: 'int', v: BigInt(parts.dayOfWeek) });
      default:
        return evalError();
    }
  };

  const evalArgs = (args: readonly AstNode[]): Value[] | EvalResult => {
    const values: Value[] = [];
    for (const arg of args) {
      const r = ev(arg);
      if (r.errorCode !== undefined) {
        return r;
      }
      values.push(r.value);
    }
    return values;
  };

  const methodCall = (target: AstNode, method: string, args: readonly AstNode[]): EvalResult => {
    if (target.type === 'Identifier' && target.name === 'device') {
      const device = context.getVariable('device');
      if (device !== undefined) {
        const values = evalArgs(args);
        if (!Array.isArray(values)) {
          return values;
        }
        const result = device.callMethod(method, values);
        if (result !== undefined) {
          return ok(result);
        }
      }
      return ok(NULL);
    }
    const targetRes = ev(target);
    if (targetRes.errorCode !== undefined) {
      return targetRes;
    }
    const t = targetRes.value;
    switch (method) {
      case 'size':
        if (t.k === 'str' || t.k === 'list') {
          return ok({ k: 'int', v: BigInt(t.v.length) });
        }
        return ok({ k: 'int', v: 0n });
      case 'contains':
      case 'startsWith':
      case 'endsWith': {
        const [arg] = args;
        if (args.length !== 1 || arg === undefined) {
          return evalError();
        }
        const sub = ev(arg);
        if (sub.errorCode !== undefined) {
          return sub;
        }
        if (t.k === 'str' && sub.value.k === 'str') {
          const s = sub.value.v;
          return ok(
            bool(
              method === 'contains' ? t.v.includes(s) : method === 'startsWith' ? t.v.startsWith(s) : t.v.endsWith(s),
            ),
          );
        }
        return ok(FALSE);
      }
      case 'lower':
      case 'upper':
        return t.k === 'str' ? ok({ k: 'str', v: mapCase(t.v, method === 'upper') }) : ok(NULL);
      case 'matches': {
        const [arg] = args;
        if (args.length !== 1 || arg === undefined) {
          return evalError();
        }
        const pattern = ev(arg);
        if (pattern.errorCode !== undefined) {
          return pattern;
        }
        if (t.k === 'str' && pattern.value.k === 'str') {
          try {
            return ok(bool(compileRegex(pattern.value.v).test(t.v)));
          } catch {
            return fail(ExpressionErrors.EvalError, FALSE);
          }
        }
        return ok(FALSE);
      }
      case 'hour':
      case 'dayOfWeek':
      case 'minute': {
        if (t.k !== 'ts') {
          return ok(NULL);
        }
        let tz: string | undefined;
        const [arg] = args;
        if (arg !== undefined) {
          const tzRes = ev(arg);
          if (tzRes.errorCode !== undefined) {
            return tzRes;
          }
          if (tzRes.value.k === 'str') {
            tz = tzRes.value.v;
          }
        }
        return timestampMember(t.v, method, tz);
      }
      default:
        return evalError();
    }
  };

  const functionCall = (name: string, args: readonly AstNode[]): EvalResult => {
    const [first, second] = args;
    const single = (): EvalResult | undefined => (args.length === 1 && first !== undefined ? ev(first) : undefined);
    switch (name) {
      case 'size':
        return args.length === 1 && first !== undefined ? methodCall(first, 'size', []) : evalError();
      case 'has': {
        if (args.length !== 1 || first === undefined) {
          return fail(ExpressionErrors.EvalError, FALSE);
        }
        const path = buildMemberPath(first);
        if (path !== undefined && path.length >= 2 && path[0] === 'device') {
          const device = context.getVariable('device');
          if (device !== undefined) {
            return ok(bool(device.hasMember(path.slice(1).join('.'))));
          }
        }
        return ok(FALSE);
      }
      case 'int': {
        const r = single();
        if (r === undefined) {
          return evalError();
        }
        if (r.errorCode !== undefined || r.value.k === 'int') {
          return r;
        }
        if (r.value.k === 'dec') {
          return ok({ k: 'int', v: checkedInt(r.value.v.truncate()) });
        }
        const parsed = r.value.k === 'str' ? Int64.tryParse(r.value.v) : undefined;
        return parsed === undefined ? evalError() : ok({ k: 'int', v: parsed });
      }
      case 'decimal': {
        const r = single();
        if (r === undefined) {
          return evalError();
        }
        if (r.errorCode !== undefined || r.value.k === 'dec') {
          return r;
        }
        if (r.value.k === 'int') {
          return ok({ k: 'dec', v: Decimal.fromInt(r.value.v) });
        }
        const parsed = r.value.k === 'str' ? Decimal.tryParse(r.value.v) : undefined;
        return parsed === undefined ? evalError() : ok({ k: 'dec', v: parsed });
      }
      case 'string': {
        const r = single();
        if (r === undefined) {
          return evalError();
        }
        if (r.errorCode !== undefined) {
          return r;
        }
        const v = r.value;
        switch (v.k) {
          case 'str':
          case 'enum':
            return ok({ k: 'str', v: v.v });
          case 'int':
          case 'dec':
            return ok({ k: 'str', v: v.v.toString() });
          case 'bool':
            return ok({ k: 'str', v: v.v ? 'true' : 'false' });
          default:
            return evalError();
        }
      }
      case 'duration': {
        if (args.length === 1 && first?.type === 'Literal' && first.kind === 'string') {
          const ticks = parseXmlDuration(first.value);
          return ticks === undefined ? evalError() : ok({ k: 'dur', v: ticks });
        }
        return evalError();
      }
      case 'timestamp': {
        if (args.length === 1 && first?.type === 'Literal' && first.kind === 'string') {
          const ms = parseIsoTimestamp(first.value);
          if (ms !== undefined) {
            return ok({ k: 'ts', v: ms });
          }
        }
        return evalError();
      }
      case 'ago': {
        const r = single();
        if (r === undefined) {
          return evalError();
        }
        if (r.errorCode !== undefined) {
          return r;
        }
        return r.value.k === 'dur' ? ok(timestamp(msToTicks(context.now) - r.value.v)) : evalError();
      }
      case 'inSchedule':
        if (args.length === 1 && first?.type === 'Literal' && first.kind === 'string') {
          return ok(bool(context.inSchedule(first.value, context.now)));
        }
        return ok(FALSE);
      case 'abs': {
        const r = single();
        if (r === undefined) {
          return evalError();
        }
        if (r.errorCode !== undefined) {
          return r;
        }
        if (r.value.k === 'int') {
          if (r.value.v === Int64.min) {
            throw new EvalFailure('overflow');
          }
          return ok({ k: 'int', v: r.value.v < 0n ? -r.value.v : r.value.v });
        }
        return r.value.k === 'dec' ? ok({ k: 'dec', v: r.value.v.abs() }) : evalError();
      }
      case 'min':
      case 'max': {
        if (args.length !== 2 || first === undefined || second === undefined) {
          return evalError();
        }
        const a1 = ev(first);
        if (a1.errorCode !== undefined) {
          return a1;
        }
        const a2 = ev(second);
        if (a2.errorCode !== undefined) {
          return a2;
        }
        const v1 = a1.value;
        const v2 = a2.value;
        if (v1.k === 'dec' || v2.k === 'dec') {
          const d1 = toDecimal(v1);
          const d2 = toDecimal(v2);
          const c = d1.compare(d2);
          // Math.Min returns d2 on a tie, Math.Max returns d1 (they can differ in scale).
          const res = name === 'min' ? (c < 0 ? d1 : d2) : c >= 0 ? d1 : d2;
          return ok({ k: 'dec', v: res });
        }
        if (v1.k === 'int' && v2.k === 'int') {
          const res = name === 'min' ? (v1.v < v2.v ? v1.v : v2.v) : v1.v > v2.v ? v1.v : v2.v;
          return ok({ k: 'int', v: res });
        }
        return evalError();
      }
      case 'round': {
        if ((args.length !== 1 && args.length !== 2) || first === undefined) {
          return evalError();
        }
        const r = ev(first);
        if (r.errorCode !== undefined) {
          return r;
        }
        let digits = 0;
        if (second !== undefined) {
          const d = ev(second);
          if (d.errorCode !== undefined) {
            return d;
          }
          if (d.value.k === 'int') {
            digits = toInt32(d.value.v);
          }
        }
        const value = toDecimal(r.value);
        return ok({ k: 'dec', v: value.roundAwayFromZero(digits) });
      }
      default: {
        const values = evalArgs(args);
        if (!Array.isArray(values)) {
          return values;
        }
        const result = context.callFunction?.(name, values);
        return result === undefined ? evalError() : ok(result);
      }
    }
  };

  const binary = (node: BinaryNode): EvalResult => {
    if (node.op === '&&' || node.op === '||') {
      const shortValue = node.op === '||';
      const isShort = (r: EvalResult): boolean =>
        r.errorCode === undefined && r.value.k === 'bool' && r.value.v === shortValue;
      const left = ev(node.left);
      if (isShort(left)) {
        return ok(bool(shortValue));
      }
      const right = ev(node.right);
      if (isShort(right)) {
        return ok(bool(shortValue));
      }
      if (left.errorCode !== undefined) {
        return left;
      }
      if (right.errorCode !== undefined) {
        return right;
      }
      if (left.value.k === 'bool' && right.value.k === 'bool') {
        return ok(bool(shortValue ? left.value.v || right.value.v : left.value.v && right.value.v));
      }
      return evalError();
    }
    const l = ev(node.left);
    if (l.errorCode !== undefined) {
      return l;
    }
    const r = ev(node.right);
    if (r.errorCode !== undefined) {
      return r;
    }
    switch (node.op) {
      case '==':
        return ok(bool(equal(l.value, r.value)));
      case '!=':
        return ok(bool(!equal(l.value, r.value)));
      case '<':
      case '<=':
      case '>':
      case '>=': {
        if (l.value.k === 'null' || r.value.k === 'null') {
          return ok(FALSE);
        }
        const c = compare(l.value, r.value);
        if (c === undefined) {
          return ok(FALSE);
        }
        const op = node.op;
        return ok(bool(op === '<' ? c < 0 : op === '<=' ? c <= 0 : op === '>' ? c > 0 : c >= 0));
      }
      case 'in':
        if (r.value.k === 'list') {
          return ok(bool(r.value.v.some((item) => equal(l.value, item))));
        }
        return ok(FALSE);
      default:
        return arithmetic(node.op, l.value, r.value);
    }
  };

  try {
    return ev(root);
  } catch (e) {
    if (e instanceof LimitExceeded) {
      return fail(ExpressionErrors.EvalLimitExceeded);
    }
    return evalError();
  }
}
