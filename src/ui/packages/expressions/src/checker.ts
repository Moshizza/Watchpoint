import type { AstNode, BinaryNode, CallNode, IndexAccessNode, ListNode, MemberAccessNode } from './ast.ts';
import { commonType, knownKeys, mapAttributeType, typeWord } from './attributes.ts';
import { type Diagnostic, type DiagnosticArg, ExpressionErrors, error, warning } from './diagnostics.ts';
import { guardedUnless } from './guards.ts';
import { unsupportedRegexFeature } from './regex.ts';
import { findSuggestions } from './suggestions.ts';
import {
  type DeviceTypeInfo,
  type ExprType,
  type ExpressionEnvironment,
  ExprTypes,
  type PropertyInfo,
  isEnum,
  isNumericWith,
} from './types.ts';

const CAPABILITY_ID = /^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)?\n?$/;
const MEMBER_ID = /^[a-z][a-zA-Z0-9]*\n?$/;

/** `CapabilityId.Parse` + `MemberId.Parse` (64 characters at most, .NET `$` also matches before a final newline). */
function makePropertyPath(capability: string, member: string): string | undefined {
  return capability.length <= 64 && member.length <= 64 && CAPABILITY_ID.test(capability) && MEMBER_ID.test(member)
    ? `${capability}.${member}`
    : undefined;
}

/** `PropertyPath.Parse`: split at the last dot. */
export function parsePropertyPath(text: string): string | undefined {
  const dot = text.lastIndexOf('.');
  return dot > 0 ? makePropertyPath(text.slice(0, dot), text.slice(dot + 1)) : undefined;
}

const DEVICE_MEMBERS = [
  'health',
  'overall',
  'attributes',
  'tags',
  'location',
  'type',
  'name',
  'maintenance',
  'enabled',
];
/** What every device has: `has(...)` may ask for it. */
const HAS_ALWAYS = new Set([
  ...DEVICE_MEMBERS.filter((m) => m !== 'health' && m !== 'attributes'),
  'health.connectivity',
  'health.faults',
]);
const FUNCTIONS = [
  'size',
  'has',
  'int',
  'decimal',
  'string',
  'duration',
  'timestamp',
  'ago',
  'inSchedule',
  'abs',
  'min',
  'max',
  'round',
];

export function mapPropertyType(prop: PropertyInfo): ExprType {
  switch (prop.valueType) {
    case 'boolean':
      return ExprTypes.bool;
    case 'integer':
      return ExprTypes.int;
    case 'decimal':
      return ExprTypes.decimal;
    case 'string':
      return ExprTypes.string;
    case 'enum':
      return ExprTypes.enumString(prop.enumValues ?? []);
    case 'timestamp':
      return ExprTypes.timestamp;
    case 'duration':
      return ExprTypes.duration;
    case 'list':
      return ExprTypes.listOf(mapItemType(prop.itemType));
    default:
      return ExprTypes.unknown;
  }
}

function mapItemType(itemType: string | null | undefined): ExprType {
  switch (itemType) {
    case 'boolean':
      return ExprTypes.bool;
    case 'integer':
      return ExprTypes.int;
    case 'decimal':
      return ExprTypes.decimal;
    default:
      return ExprTypes.string;
  }
}

function buildMemberPath(node: AstNode): string[] | undefined {
  if (node.type === 'Identifier') {
    return [node.name];
  }
  if (node.type === 'MemberAccess') {
    const path = buildMemberPath(node.target);
    if (path !== undefined) {
      path.push(node.member);
    }
    return path;
  }
  return undefined;
}

export { buildMemberPath };

export interface CheckResult {
  readonly type: ExprType;
  readonly diagnostics: Diagnostic[];
  readonly referencedProperties: string[];
  readonly referencedRefs: string[];
  readonly referencedCalendars: string[];
  readonly usesNow: boolean;
  /** The type of every checked node (for hover). */
  readonly nodeTypes: Map<AstNode, ExprType>;
}

/** Type-checks an AST (spec EXP §4.3): the same types and diagnostics as the C# `TypeChecker`. */
export function check(root: AstNode, env: ExpressionEnvironment, expected: 'bool' | 'any'): CheckResult {
  const diagnostics: Diagnostic[] = [];
  const referencedProperties: string[] = [];
  const referencedRefs: string[] = [];
  const referencedCalendars: string[] = [];
  const nodeTypes = new Map<AstNode, ExprType>();
  let usesNow = false;
  /** The properties and capabilities `has(...)` found before the part being checked. */
  let guarded: ReadonlySet<string> = new Set();
  const variables = env.variables ?? {};
  const refs = env.refs ?? {};
  const knownCalendars = env.knownCalendars ?? [];
  const functions = env.functions ?? {};

  const report = (code: string, args: Record<string, DiagnosticArg>, start: number, length: number): void => {
    diagnostics.push(error(code, args, start, length));
  };
  const mismatch = (op: string, expectedKind: string, actual: string, start: number, length: number): void => {
    report(ExpressionErrors.TypeMismatch, { op, left: expectedKind, right: actual }, start, length);
  };
  const argCount = (name: string, count: number, start: number, length: number): void => {
    report(ExpressionErrors.FunctionArguments, { name, expected: count }, start, length);
  };
  const unknownMember = (
    name: string,
    on: string,
    candidates: Iterable<string>,
    start: number,
    length: number,
  ): void => {
    report(
      ExpressionErrors.UnknownMember,
      { name, on, suggestions: findSuggestions(name, candidates).join(', ') },
      start,
      length,
    );
  };

  const checkNode = (node: AstNode): ExprType => {
    const type = checkNodeCore(node);
    nodeTypes.set(node, type);
    return type;
  };

  /** Checks a part that counts only when a condition before it let it: with the properties that are there then. */
  const checkGuarded = (node: AstNode, properties: ReadonlySet<string>): ExprType => {
    const before = guarded;
    guarded = new Set([...before, ...properties]);
    const type = checkNode(node);
    guarded = before;
    return type;
  };

  const checkNodeCore = (node: AstNode): ExprType => {
    switch (node.type) {
      case 'Literal':
        return node.kind === 'bool'
          ? ExprTypes.bool
          : node.kind === 'int'
            ? ExprTypes.int
            : node.kind === 'decimal'
              ? ExprTypes.decimal
              : node.kind === 'string'
                ? ExprTypes.string
                : ExprTypes.null;
      case 'Identifier':
        return checkIdentifier(node.name, node.start, node.length);
      case 'MemberAccess':
        return checkMemberAccess(node);
      case 'IndexAccess':
        return checkIndexAccess(node);
      case 'Call':
        return checkCall(node);
      case 'Unary':
        return checkUnary(node.op, checkNode(node.operand), node.start, node.length);
      case 'Binary':
        return checkBinary(node);
      case 'Conditional': {
        const cond = checkNode(node.condition);
        if (cond.kind !== 'bool' && cond.kind !== 'unknown') {
          mismatch('?:', 'bool', cond.kind, node.condition.start, node.condition.length);
        }
        const t = checkGuarded(node.trueBranch, guardedUnless(node.condition, false));
        const f = checkGuarded(node.falseBranch, guardedUnless(node.condition, true));
        if (isNumericWith(t, f)) {
          return t.kind === 'decimal' || f.kind === 'decimal' ? ExprTypes.decimal : ExprTypes.int;
        }
        return t;
      }
      case 'List':
        return checkList(node);
    }
  };

  const checkIdentifier = (name: string, start: number, length: number): ExprType => {
    switch (name) {
      case 'now':
        usesNow = true;
        return ExprTypes.timestamp;
      case 'device':
        isUnavailable('device', start, length);
        return ExprTypes.object;
      case 'event':
      case 'refs':
        return ExprTypes.object;
      default: {
        const type = variables[name];
        if (type !== undefined && Object.hasOwn(variables, name)) {
          return type;
        }
        unknownMember(
          name,
          'environment',
          ['now', 'device', 'event', 'refs', ...Object.keys(variables)],
          start,
          length,
        );
        return ExprTypes.unknown;
      }
    }
  };

  const checkMemberAccess = (member: MemberAccessNode): ExprType => {
    const target = member.target;
    if (target.type === 'Identifier') {
      if (target.name === 'device') {
        return checkDeviceMember(member.member, member.start, member.length);
      }
      if (target.name === 'event') {
        if (isUnavailable('event', member.start, member.length)) {
          return ExprTypes.unknown;
        }
        return checkEventMember(member.member);
      }
      if (target.name === 'refs') {
        referencedRefs.push(member.member);
        if (Object.hasOwn(refs, member.member)) {
          return ExprTypes.object;
        }
        unknownMember(member.member, 'refs', Object.keys(refs), member.start, member.length);
        return ExprTypes.unknown;
      }
    } else if (target.type === 'MemberAccess') {
      const path = buildMemberPath(member);
      if (path !== undefined) {
        return checkPathAccess(path, member.start, member.length);
      }
    }
    const targetType = checkNode(target);
    if (targetType.kind === 'timestamp' && ['hour', 'dayOfWeek', 'minute'].includes(member.member)) {
      return ExprTypes.int;
    }
    return ExprTypes.unknown;
  };

  const checkPathAccess = (path: string[], start: number, length: number): ExprType => {
    if (path.length < 2) {
      return ExprTypes.unknown;
    }
    if (path[0] === 'device') {
      return checkDevicePath(path.slice(1), start, length);
    }
    if (path[0] === 'refs') {
      const refName = path[1] ?? '';
      referencedRefs.push(refName);
      const refTypes = Object.hasOwn(refs, refName) ? refs[refName] : undefined;
      if (refTypes !== undefined) {
        return checkDeviceTypesPath(refTypes, path.slice(2), start, length, `refs.${refName}`);
      }
      // A reference the environment does not declare is an error, however long the path after it.
      unknownMember(refName, 'refs', Object.keys(refs), start, length);
      return ExprTypes.unknown;
    }
    if (path[0] === 'event') {
      if (isUnavailable('event', start, length)) {
        return ExprTypes.unknown;
      }
      return path.length === 3 && path[1] === 'payload' ? ExprTypes.string : ExprTypes.unknown;
    }
    return ExprTypes.unknown;
  };

  const isUnavailable = (name: string, start: number, length: number): boolean => {
    if (env.unavailable?.includes(name) !== true) {
      return false;
    }
    report(ExpressionErrors.MemberUnavailable, { name }, start, length);
    return true;
  };

  const checkDeviceMember = (member: string, start: number, length: number): ExprType => {
    if (isUnavailable('device', start, length) || isUnavailable(member, start, length)) {
      return ExprTypes.unknown;
    }
    switch (member) {
      case 'health':
      case 'attributes':
        return ExprTypes.object;
      case 'overall':
      case 'type':
      case 'name':
        return ExprTypes.string;
      case 'tags':
      case 'location':
        return ExprTypes.listOf(ExprTypes.string);
      case 'maintenance':
      case 'enabled':
        return ExprTypes.bool;
      default: {
        const exists = env.deviceTypes.some(
          (t) =>
            t.capabilities.includes(member) ||
            Object.keys(t.properties).some((p) => p.slice(0, p.lastIndexOf('.')) === member),
        );
        if (exists) {
          return ExprTypes.object;
        }
        const candidates = new Set(DEVICE_MEMBERS);
        for (const t of env.deviceTypes) {
          for (const c of t.capabilities) {
            candidates.add(c);
          }
        }
        unknownMember(member, 'device', candidates, start, length);
        return ExprTypes.unknown;
      }
    }
  };

  const checkDevicePath = (path: string[], start: number, length: number): ExprType => {
    if (isUnavailable('device', start, length) || isUnavailable(path[0] ?? '', start, length)) {
      return ExprTypes.unknown;
    }
    if (path.length === 2 && path[0] === 'health') {
      if (path[1] === 'connectivity') {
        return ExprTypes.string;
      }
      if (path[1] === 'faults') {
        return ExprTypes.listOf(ExprTypes.string);
      }
    }
    if (path.length >= 2 && path[0] === 'attributes') {
      return env.attributesUnchecked === true
        ? ExprTypes.unknown
        : checkAttribute(path.slice(1).join('.'), start, length);
    }
    return checkDeviceTypesPath(env.deviceTypes, path, start, length, 'device');
  };

  /** The type the device types declare (EXP §4.5); an attribute only some of them declare is null on the others. */
  const checkAttribute = (key: string, start: number, length: number): ExprType => {
    if (env.deviceTypes.length === 0) {
      return ExprTypes.unknown;
    }
    const declared = env.deviceTypes.flatMap((t) => {
      const info = Object.hasOwn(t.attributes, key) ? t.attributes[key] : undefined;
      return info === undefined ? [] : [{ id: t.id, type: mapAttributeType(info) }];
    });
    const [first, ...others] = declared;
    if (first === undefined) {
      const keys = new Set(env.deviceTypes.flatMap((t) => Object.keys(t.attributes)));
      report(
        ExpressionErrors.AttributeUnknown,
        { name: key, known: knownKeys(keys), suggestions: findSuggestions(key, keys).join(', ') },
        start,
        length,
      );
      return ExprTypes.unknown;
    }
    let common = first.type;
    for (const other of others) {
      const both = commonType(common, other.type);
      if (both === undefined) {
        const types = declared.map((d) => `${d.id}: ${typeWord(d.type)}`).join(', ');
        report(ExpressionErrors.AttributeTypesDiffer, { name: key, types }, start, length);
        return ExprTypes.unknown;
      }
      common = both;
    }
    return common;
  };

  /** `has(...)` asked for the property, or for its capability and every type with that has the property. */
  const isGuarded = (capability: string, property: string): boolean =>
    guarded.has(property) ||
    (guarded.has(capability) &&
      env.deviceTypes.every((t) => !t.capabilities.includes(capability) || Object.hasOwn(t.properties, property)));

  const checkDeviceTypesPath = (
    types: readonly DeviceTypeInfo[],
    path: string[],
    start: number,
    length: number,
    targetName: string,
  ): ExprType => {
    if (types.length === 0) {
      return ExprTypes.unknown;
    }
    if (path.length !== 2) {
      return ExprTypes.object;
    }
    const propPath = makePropertyPath(path[0] ?? '', path[1] ?? '');
    if (propPath === undefined) {
      return ExprTypes.unknown;
    }
    referencedProperties.push(propPath);
    let sample: PropertyInfo | undefined;
    const without: DeviceTypeInfo[] = [];
    for (const t of types) {
      const prop = Object.hasOwn(t.properties, propPath) ? t.properties[propPath] : undefined;
      if (prop === undefined) {
        without.push(t);
      } else {
        sample ??= prop;
      }
    }
    if (sample === undefined) {
      const candidates = new Set(types.flatMap((t) => Object.keys(t.properties)));
      unknownMember(propPath, targetName, candidates, start, length);
      return ExprTypes.unknown;
    }
    if (without.length > 0 && !(targetName === 'device' && isGuarded(path[0] ?? '', propPath))) {
      report(
        ExpressionErrors.MemberNotCommon,
        { name: propPath, types: without.map((t) => t.id).join(', ') },
        start,
        length,
      );
    }
    return mapPropertyType(sample);
  };

  const checkEventMember = (member: string): ExprType => {
    switch (member) {
      case 'kind':
      case 'severity':
        return ExprTypes.string;
      case 'sourceTime':
        return ExprTypes.timestamp;
      case 'payload':
        return ExprTypes.object;
      default:
        return ExprTypes.unknown;
    }
  };

  const checkIndexAccess = (node: IndexAccessNode): ExprType => {
    const target = checkNode(node.target);
    const index = checkNode(node.index);
    if (index.kind !== 'int' && index.kind !== 'unknown') {
      report(
        ExpressionErrors.TypeMismatch,
        { op: '[]', left: target.kind, right: index.kind },
        node.index.start,
        node.index.length,
      );
    }
    return target.kind === 'list' ? (target.itemType ?? ExprTypes.unknown) : ExprTypes.unknown;
  };

  const checkHas = (arg: AstNode): void => {
    const path = buildMemberPath(arg);
    const first = path?.[1];
    if (path === undefined || path[0] !== 'device' || first === undefined) {
      // Anything else is never "there": the condition would silently be false.
      if (env.attributesUnchecked !== true) {
        const expected = 'device.capability or device.capability.property';
        report(ExpressionErrors.FunctionArguments, { name: 'has', expected }, arg.start, arg.length);
      }
      return;
    }
    const propPath = path.length === 3 ? makePropertyPath(first, path[2] ?? '') : undefined;
    if (propPath !== undefined) {
      referencedProperties.push(propPath);
    }
    if (!isUnavailable('device', arg.start, arg.length) && !isUnavailable(first, arg.start, arg.length)) {
      checkHasName(first, path.slice(1).join('.'), arg);
    }
  };

  /** The property `quality` and `changedAgo` name must be one that a type has; otherwise they are always null. */
  const checkPropertyName = (method: string, arg: AstNode): void => {
    if (!isStringLiteral(arg)) {
      if (env.attributesUnchecked !== true) {
        report(
          ExpressionErrors.FunctionArguments,
          { name: method, expected: 'capability.property' },
          arg.start,
          arg.length,
        );
      }
      return;
    }
    const path = parsePropertyPath(arg.value);
    if (path !== undefined) {
      referencedProperties.push(path);
    }
    const known = env.deviceTypes.flatMap((t) => Object.keys(t.properties));
    if (env.attributesUnchecked !== true && env.deviceTypes.length > 0 && !known.includes(arg.value)) {
      unknownMember(arg.value, 'device', known, arg.start, arg.length);
    }
  };

  /** What `has(...)` asks for must be something one of the types can have; otherwise it is always false. */
  const checkHasName = (first: string, name: string, arg: AstNode): void => {
    if (env.attributesUnchecked === true || env.deviceTypes.length === 0 || HAS_ALWAYS.has(name)) {
      return;
    }
    const known = new Set(
      first === 'attributes'
        ? env.deviceTypes.flatMap((t) => Object.keys(t.attributes).map((key) => `attributes.${key}`))
        : name.includes('.')
          ? env.deviceTypes.flatMap((t) => Object.keys(t.properties))
          : [],
    );
    const capabilities = new Set(env.deviceTypes.flatMap((t) => t.capabilities));
    if (known.has(name) || capabilities.has(name)) {
      return;
    }
    // The properties of the capability it names; without one, the capabilities.
    const near = new Set([...known].filter((k) => k.startsWith(`${first}.`)));
    report(
      ExpressionErrors.HasUnknown,
      {
        name,
        known: knownKeys(near.size > 0 || first === 'attributes' ? near : capabilities),
        suggestions: findSuggestions(name, new Set([...known, ...capabilities])).join(', '),
      },
      arg.start,
      arg.length,
    );
  };

  const isStringLiteral = (node: AstNode | undefined): node is AstNode & { kind: 'string'; value: string } =>
    node !== undefined && node.type === 'Literal' && node.kind === 'string';

  const checkCall = (call: CallNode): ExprType => {
    if (call.method !== undefined) {
      return checkMethodCall(call.target, call.method, call.args, call.start, call.length);
    }
    if (call.target.type === 'Identifier') {
      return checkFunctionCall(call.target.name, call.args, call.start, call.length);
    }
    return ExprTypes.unknown;
  };

  const checkMethodCall = (
    target: AstNode,
    method: string,
    args: readonly AstNode[],
    start: number,
    length: number,
  ): ExprType => {
    const targetType = checkNode(target);
    const isDevice = target.type === 'Identifier' && target.name === 'device';
    switch (method) {
      case 'size':
        if (args.length !== 0) {
          argCount(method, 0, start, length);
        }
        if (targetType.kind !== 'string' && targetType.kind !== 'list' && targetType.kind !== 'unknown') {
          mismatch(method, 'string or list', targetType.kind, start, length);
        }
        return ExprTypes.int;
      case 'contains':
      case 'startsWith':
      case 'endsWith': {
        const arg = args[0];
        if (args.length !== 1 || arg === undefined) {
          argCount(method, 1, start, length);
        } else {
          const argType = checkNode(arg);
          if (argType.kind !== 'string' && argType.kind !== 'unknown') {
            mismatch(method, 'string', argType.kind, arg.start, arg.length);
          }
        }
        return ExprTypes.bool;
      }
      case 'lower':
      case 'upper':
        if (args.length !== 0) {
          argCount(method, 0, start, length);
        }
        return ExprTypes.string;
      case 'matches': {
        const arg = args[0];
        if (args.length !== 1 || arg === undefined) {
          argCount(method, 1, start, length);
        } else if (!isStringLiteral(arg)) {
          report(
            ExpressionErrors.FunctionArguments,
            { name: 'matches', expected: 'string literal pattern' },
            arg.start,
            arg.length,
          );
        } else {
          const feature = unsupportedRegexFeature(arg.value);
          if (feature !== undefined) {
            report(ExpressionErrors.UnsupportedRegex, { feature }, arg.start, arg.length);
          }
        }
        return ExprTypes.bool;
      }
      case 'hour':
      case 'dayOfWeek':
      case 'minute':
        if (args.length > 1) {
          argCount(method, 1, start, length);
        }
        return ExprTypes.int;
      case 'quality':
      case 'changedAgo': {
        if (!isDevice) {
          return ExprTypes.unknown;
        }
        const arg = args[0];
        if (args.length !== 1) {
          argCount(method, 1, start, length);
        } else if (arg?.type === 'Literal') {
          checkPropertyName(method, arg);
        }
        return method === 'quality' ? ExprTypes.string : ExprTypes.duration;
      }
      case 'isA':
        if (!isDevice) {
          return ExprTypes.unknown;
        }
        if (args.length !== 1) {
          argCount(method, 1, start, length);
        }
        return ExprTypes.bool;
      default:
        report(ExpressionErrors.UnknownFunction, { name: method, suggestions: '' }, start, length);
        return ExprTypes.unknown;
    }
  };

  const checkFunctionCall = (name: string, args: readonly AstNode[], start: number, length: number): ExprType => {
    const [first, second] = args;
    switch (name) {
      case 'size': {
        if (args.length !== 1 || first === undefined) {
          argCount(name, 1, start, length);
          return ExprTypes.int;
        }
        const t = checkNode(first);
        if (t.kind !== 'string' && t.kind !== 'list' && t.kind !== 'unknown') {
          mismatch(name, 'string or list', t.kind, first.start, first.length);
        }
        return ExprTypes.int;
      }
      case 'has':
        if (args.length !== 1 || first === undefined) {
          argCount('has', 1, start, length);
          return ExprTypes.bool;
        }
        checkHas(first);
        return ExprTypes.bool;
      case 'int':
      case 'decimal':
      case 'string':
        if (args.length !== 1 || first === undefined) {
          argCount(name, 1, start, length);
        } else {
          checkNode(first);
        }
        return name === 'int' ? ExprTypes.int : name === 'decimal' ? ExprTypes.decimal : ExprTypes.string;
      case 'duration':
      case 'timestamp':
        if (args.length !== 1 || !isStringLiteral(first)) {
          report(ExpressionErrors.FunctionArguments, { name, expected: 'string literal' }, start, length);
        }
        return name === 'duration' ? ExprTypes.duration : ExprTypes.timestamp;
      case 'ago':
        usesNow = true;
        if (args.length !== 1 || first === undefined) {
          argCount(name, 1, start, length);
        } else {
          const t = checkNode(first);
          if (t.kind !== 'duration' && t.kind !== 'unknown') {
            mismatch(name, 'duration', t.kind, first.start, first.length);
          }
        }
        return ExprTypes.timestamp;
      case 'inSchedule': {
        if (isUnavailable(name, start, length)) {
          return ExprTypes.bool;
        }
        if (args.length !== 1 || !isStringLiteral(first)) {
          report(ExpressionErrors.FunctionArguments, { name, expected: 'calendar key string literal' }, start, length);
          return ExprTypes.bool;
        }
        const key = first.value;
        referencedCalendars.push(key);
        if (knownCalendars.length > 0 && !knownCalendars.includes(key)) {
          report(ExpressionErrors.UnknownCalendar, { key }, first.start, first.length);
        }
        return ExprTypes.bool;
      }
      case 'abs':
        if (args.length !== 1 || first === undefined) {
          argCount(name, 1, start, length);
          return ExprTypes.unknown;
        }
        return checkNode(first).kind === 'int' ? ExprTypes.int : ExprTypes.decimal;
      case 'min':
      case 'max': {
        if (args.length !== 2 || first === undefined || second === undefined) {
          argCount(name, 2, start, length);
          return ExprTypes.unknown;
        }
        const t1 = checkNode(first);
        const t2 = checkNode(second);
        return t1.kind === 'decimal' || t2.kind === 'decimal' ? ExprTypes.decimal : ExprTypes.int;
      }
      case 'round':
        if ((args.length !== 1 && args.length !== 2) || first === undefined) {
          argCount(name, 2, start, length);
          return ExprTypes.decimal;
        }
        checkNode(first);
        if (second !== undefined) {
          checkNode(second);
        }
        return ExprTypes.decimal;
      default: {
        const custom = Object.hasOwn(functions, name) ? functions[name] : undefined;
        if (custom !== undefined) {
          if (args.length !== custom.argumentCount) {
            argCount(name, custom.argumentCount, start, length);
          }
          for (const arg of args) {
            checkNode(arg);
          }
          return custom.result;
        }
        report(
          ExpressionErrors.UnknownFunction,
          { name, suggestions: findSuggestions(name, FUNCTIONS).join(', ') },
          start,
          length,
        );
        return ExprTypes.unknown;
      }
    }
  };

  const checkUnary = (op: string, operand: ExprType, start: number, length: number): ExprType => {
    if (op === '!') {
      if (operand.kind !== 'bool' && operand.kind !== 'unknown') {
        mismatch('!', 'bool', operand.kind, start, length);
      }
      return ExprTypes.bool;
    }
    if (operand.kind !== 'int' && operand.kind !== 'decimal' && operand.kind !== 'unknown') {
      mismatch('-', 'number', operand.kind, start, length);
    }
    return operand;
  };

  const checkEnumLiteral = (enumType: ExprType, literal: AstNode): void => {
    if (!isStringLiteral(literal)) {
      return;
    }
    const allowed = enumType.enumValues ?? [];
    if (!allowed.includes(literal.value)) {
      report(
        ExpressionErrors.UnknownEnumValue,
        { value: literal.value, allowed: allowed.join(', ') },
        literal.start,
        literal.length,
      );
    }
  };

  const checkBinary = (node: BinaryNode): ExprType => {
    const left = checkNode(node.left);
    const op = node.op;
    const right =
      op === '&&' || op === '||'
        ? checkGuarded(node.right, guardedUnless(node.left, op === '||'))
        : checkNode(node.right);
    switch (op) {
      case '||':
      case '&&':
        if (left.kind !== 'bool' && left.kind !== 'unknown') {
          mismatch(op, 'bool', left.kind, node.left.start, node.left.length);
        }
        if (right.kind !== 'bool' && right.kind !== 'unknown') {
          mismatch(op, 'bool', right.kind, node.right.start, node.right.length);
        }
        return ExprTypes.bool;
      case '==':
      case '!=':
        if (left.kind === 'null' || right.kind === 'null' || left.kind === 'unknown' || right.kind === 'unknown') {
          return ExprTypes.bool;
        }
        if (isEnum(left) && isStringLiteral(node.right)) {
          checkEnumLiteral(left, node.right);
        } else if (isEnum(right) && isStringLiteral(node.left)) {
          checkEnumLiteral(right, node.left);
        }
        if (!isNumericWith(left, right) && left.kind !== right.kind) {
          mismatch(op, left.kind, right.kind, node.start, node.length);
        }
        return ExprTypes.bool;
      case '<':
      case '<=':
      case '>':
      case '>=':
        if (left.kind === 'null' || right.kind === 'null') {
          diagnostics.push(
            warning(
              ExpressionErrors.NullComparisonWarning,
              { name: node.left.type === 'MemberAccess' ? node.left.member : 'value' },
              node.start,
              node.length,
            ),
          );
          return ExprTypes.bool;
        }
        if (
          isNumericWith(left, right) ||
          (left.kind === right.kind &&
            (left.kind === 'timestamp' || left.kind === 'duration' || left.kind === 'string'))
        ) {
          return ExprTypes.bool;
        }
        if (left.kind !== 'unknown' && right.kind !== 'unknown') {
          mismatch(op, left.kind, right.kind, node.start, node.length);
        }
        return ExprTypes.bool;
      case 'in':
        if (right.kind !== 'list' && right.kind !== 'unknown') {
          mismatch('in', 'list', right.kind, node.right.start, node.right.length);
        }
        return ExprTypes.bool;
      default:
        return checkArithmetic(op, left, right, node);
    }
  };

  const checkArithmetic = (op: string, left: ExprType, right: ExprType, node: BinaryNode): ExprType => {
    if (op === '+' && left.kind === 'string' && right.kind === 'string') {
      return ExprTypes.string;
    }
    if ((op === '+' || op === '-') && left.kind === 'timestamp' && right.kind === 'duration') {
      return ExprTypes.timestamp;
    }
    if (op === '-' && left.kind === 'timestamp' && right.kind === 'timestamp') {
      return ExprTypes.duration;
    }
    if (isNumericWith(left, right)) {
      return left.kind === 'decimal' || right.kind === 'decimal' ? ExprTypes.decimal : ExprTypes.int;
    }
    if (left.kind !== 'unknown' && right.kind !== 'unknown') {
      mismatch(op, left.kind, right.kind, node.start, node.length);
    }
    return ExprTypes.unknown;
  };

  const checkList = (node: ListNode): ExprType => {
    let itemType: ExprType = ExprTypes.unknown;
    for (const item of node.items) {
      const t = checkNode(item);
      if (itemType.kind === 'unknown') {
        itemType = t;
      }
    }
    return ExprTypes.listOf(itemType);
  };

  const type = checkNode(root);
  if (expected === 'bool' && type.kind !== 'bool' && type.kind !== 'unknown') {
    report(ExpressionErrors.ResultNotBool, { actual: type.kind }, root.start, root.length);
  }
  return { type, diagnostics, referencedProperties, referencedRefs, referencedCalendars, usesNow, nodeTypes };
}
