import type { AstNode } from './ast.ts';

const NONE: ReadonlySet<string> = new Set();

/**
 * The properties (`cap.prop`) and capabilities (`cap`) that are there because of `has(...)` while a condition is not `excluded` (EXP §4.5), as C#
 * `Guards`. An unknown condition (§4.3) is neither true nor false, so the question is what holds while it is not false,
 * or not true.
 */
export function guardedUnless(condition: AstNode, excluded: boolean): ReadonlySet<string> {
  switch (condition.type) {
    case 'Call': {
      const property = condition.args[0];
      if (
        excluded ||
        condition.method !== undefined ||
        condition.target.type !== 'Identifier' ||
        condition.target.name !== 'has' ||
        condition.args.length !== 1 ||
        property?.type !== 'MemberAccess'
      ) {
        return NONE;
      }
      if (property.target.type === 'Identifier') {
        return property.target.name === 'device' ? new Set([property.member]) : NONE;
      }
      const capability = property.target;
      return capability.type === 'MemberAccess' &&
        capability.target.type === 'Identifier' &&
        capability.target.name === 'device'
        ? new Set([`${capability.member}.${property.member}`])
        : NONE;
    }
    case 'Unary':
      return condition.op === '!' ? guardedUnless(condition.operand, !excluded) : NONE;
    case 'Binary': {
      if (condition.op !== '&&' && condition.op !== '||') {
        return NONE;
      }
      const left = guardedUnless(condition.left, excluded);
      const right = guardedUnless(condition.right, excluded);
      // While `a && b` is not false neither side is; while it is not true one of them is not, and nobody knows which.
      return (condition.op === '&&') === excluded
        ? new Set([...left].filter((p) => right.has(p)))
        : new Set([...left, ...right]);
    }
    default:
      return NONE;
  }
}
