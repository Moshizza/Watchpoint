import type { AstNode } from './ast.ts';
import { mapAttributeType } from './attributes.ts';
import { buildMemberPath, check, mapPropertyType } from './checker.ts';
import type { CompiledExpression } from './compile.ts';
import { type Token, tokenize } from './lexer.ts';
import { parse } from './parser.ts';
import { formatDuration, parseXmlDuration } from './time.ts';
import { type DeviceTypeInfo, type ExprType, type ExpressionEnvironment, ExprTypes } from './types.ts';

/** A translation function (i18next `t` with ICU arguments); keys carry their namespace (`types:`, `app:`). */
export type TFunction = (key: string, args?: Record<string, unknown>) => string;

export type CompletionKind =
  'variable' | 'member' | 'property' | 'enumValue' | 'function' | 'method' | 'calendar' | 'keyword';

/** A completion proposal (spec EXP §8); maps onto a Monaco `CompletionItem`. */
export interface CompletionItem {
  /** What is inserted, e.g. `doorPosition`, `"open"`, `size(`. */
  readonly insertText: string;
  /** The identifier or code shown in the list. */
  readonly label: string;
  readonly kind: CompletionKind;
  /** Translated name (`Door position`, `Open`) or function description. */
  readonly documentation: string;
  /** Translated type or function signature. */
  readonly detail: string;
  /** Source span the proposal replaces (the partly typed word or text value). */
  readonly replaceStart: number;
  readonly replaceLength: number;
}

/** Hover information for the element under the cursor. */
export interface HoverInfo {
  readonly start: number;
  readonly length: number;
  /** Translated name of the element (`Door position`), or its source text. */
  readonly title: string;
  /** Translated type (`text`, `number`…). */
  readonly type: string;
  /** Description of a function, method or root identifier, when there is one. */
  readonly description?: string;
}

const DEVICE_MEMBERS: readonly [string, ExprType][] = [
  ['health', ExprTypes.object],
  ['overall', ExprTypes.string],
  ['attributes', ExprTypes.object],
  ['tags', ExprTypes.listOf(ExprTypes.string)],
  ['location', ExprTypes.listOf(ExprTypes.string)],
  ['type', ExprTypes.string],
  ['name', ExprTypes.string],
  ['maintenance', ExprTypes.bool],
  ['enabled', ExprTypes.bool],
];
const HEALTH_MEMBERS: readonly [string, ExprType][] = [
  ['connectivity', ExprTypes.string],
  ['faults', ExprTypes.listOf(ExprTypes.string)],
];
const EVENT_MEMBERS: readonly [string, ExprType][] = [
  ['kind', ExprTypes.string],
  ['severity', ExprTypes.string],
  ['sourceTime', ExprTypes.timestamp],
  ['payload', ExprTypes.object],
];
/** Built-in functions with their signatures (spec EXP §4.4). */
const FUNCTIONS: readonly [string, string][] = [
  ['size', 'size(text | list) → int'],
  ['has', 'has(device.capability.property) → bool'],
  ['int', 'int(value) → int'],
  ['decimal', 'decimal(value) → decimal'],
  ['string', 'string(value) → string'],
  ['duration', 'duration("PT5M") → duration'],
  ['timestamp', 'timestamp("2026-01-01T00:00:00Z") → timestamp'],
  ['ago', 'ago(duration) → timestamp'],
  ['inSchedule', 'inSchedule("calendar") → bool'],
  ['abs', 'abs(number) → number'],
  ['min', 'min(number, number) → number'],
  ['max', 'max(number, number) → number'],
  ['round', 'round(number, digits?) → decimal'],
];
const STRING_METHODS: readonly [string, string][] = [
  ['size', 'size() → int'],
  ['contains', 'contains(text) → bool'],
  ['startsWith', 'startsWith(text) → bool'],
  ['endsWith', 'endsWith(text) → bool'],
  ['lower', 'lower() → string'],
  ['upper', 'upper() → string'],
  ['matches', 'matches("regex") → bool'],
];
const TIMESTAMP_METHODS: readonly [string, string][] = [
  ['hour', 'hour(timeZone?) → int'],
  ['minute', 'minute(timeZone?) → int'],
  ['dayOfWeek', 'dayOfWeek(timeZone?) → int'],
];
const DEVICE_METHODS: readonly [string, string][] = [
  ['quality', 'quality("capability.property") → string'],
  ['changedAgo', 'changedAgo("capability.property") → duration'],
  ['isA', 'isA("type") → bool'],
];

/** A translation, or the fallback when the key is missing (i18next returns the key or a `⟦…⟧` marker). */
function tr(t: TFunction, key: string, fallback: string, args?: Record<string, unknown>): string {
  const text = t(key, args);
  const bare = key.slice(key.indexOf(':') + 1);
  return text === '' || text === key || text === bare || text.startsWith('⟦') ? fallback : text;
}

const kindName = (t: TFunction, type: ExprType): string => tr(t, `app:expressions.kinds.${type.kind}`, type.kind);
const capabilityLabel = (t: TFunction, cap: string): string => tr(t, `types:capabilities.${cap}.name`, cap);
const propertyLabel = (t: TFunction, cap: string, prop: string): string =>
  tr(t, `types:capabilities.${cap}.properties.${prop}.name`, prop);
const enumLabel = (t: TFunction, cap: string, prop: string, code: string): string =>
  tr(t, `types:capabilities.${cap}.properties.${prop}.values.${code}`, code);

/** The name of an attribute from the first type that declares it, as the forms show it (SCM §3.2). */
function attributeLabel(t: TFunction, types: readonly DeviceTypeInfo[], key: string): string {
  const type = types.find((candidate) => Object.hasOwn(candidate.attributes, key));
  return type === undefined ? key : tr(t, `types:types.${type.id}.attributes.${key}.name`, key);
}

/** Lower case without diacritics, for matching typed text against translated labels. */
function fold(text: string): string {
  return text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();
}

function capabilitiesOf(types: readonly DeviceTypeInfo[]): string[] {
  const caps = new Set<string>();
  for (const type of types) {
    for (const cap of type.capabilities) {
      caps.add(cap);
    }
  }
  return [...caps];
}

function propertiesOf(types: readonly DeviceTypeInfo[], cap: string): [string, ExprType][] {
  const props = new Map<string, ExprType>();
  for (const type of types) {
    for (const [path, info] of Object.entries(type.properties)) {
      const dot = path.lastIndexOf('.');
      if (path.slice(0, dot) === cap && !props.has(path.slice(dot + 1))) {
        props.set(path.slice(dot + 1), mapPropertyType(info));
      }
    }
  }
  return [...props];
}

/** Device types a member chain starts from: `device…` or `refs.<name>…`, with the remaining path. */
function typesOfChain(
  env: ExpressionEnvironment,
  chain: readonly string[],
): { types: readonly DeviceTypeInfo[]; rest: string[] } | undefined {
  if (chain[0] === 'device') {
    return { types: env.deviceTypes, rest: chain.slice(1) };
  }
  if (chain[0] === 'refs' && chain.length >= 2) {
    const refs = env.refs ?? {};
    const name = chain[1] ?? '';
    const types = Object.hasOwn(refs, name) ? refs[name] : undefined;
    return types === undefined ? undefined : { types, rest: chain.slice(2) };
  }
  return undefined;
}

/** The identifiers of a member chain ending just before token index `end` (exclusive), or undefined. */
function chainBefore(tokens: readonly Token[], end: number): { chain: string[]; start: number } | undefined {
  const chain: string[] = [];
  let i = end - 1;
  for (;;) {
    const token = tokens[i];
    if (token?.kind !== 'identifier') {
      return undefined;
    }
    chain.unshift(token.text);
    if (tokens[i - 1]?.kind !== '.') {
      return { chain, start: token.start };
    }
    i -= 2;
  }
}

/** Completion proposals at `offset` (spec EXP §8): members with labels and types, enum values, functions, calendars. */
export function complete(source: string, offset: number, env: ExpressionEnvironment, t: TFunction): CompletionItem[] {
  const tokens = tokenize(source.slice(0, offset)).tokens.filter((token) => token.kind !== 'eof');
  let prefix = '';
  let replaceStart = offset;
  let inString = false;
  const last = tokens[tokens.length - 1];
  if (last !== undefined && last.start + last.length === offset) {
    if (['identifier', 'true', 'false', 'null', 'in'].includes(last.kind)) {
      prefix = last.text;
      replaceStart = last.start;
      tokens.pop();
    } else if (last.kind === 'bad' && (last.text.startsWith('"') || last.text.startsWith("'"))) {
      prefix = last.text.slice(1);
      replaceStart = last.start;
      inString = true;
      tokens.pop();
    }
  }
  const replaceLength = offset - replaceStart;
  const items: CompletionItem[] = [];
  const add = (item: Omit<CompletionItem, 'replaceStart' | 'replaceLength'>): void => {
    const p = fold(prefix);
    if (p === '' || fold(item.label).startsWith(p) || fold(item.documentation).includes(p)) {
      items.push({ ...item, replaceStart, replaceLength });
    }
  };
  const quote = (text: string): string => JSON.stringify(text);
  const prev = tokens[tokens.length - 1];

  // Text values: enum codes after == / != / in [...], calendar keys in inSchedule(.
  const valueContext = (): CompletionItem[] | undefined => {
    let i = tokens.length - 1;
    if (tokens[i]?.kind === '(' && tokens[i - 1]?.kind === 'identifier' && tokens[i - 1]?.text === 'inSchedule') {
      for (const key of env.knownCalendars ?? []) {
        add({
          insertText: quote(key),
          label: key,
          kind: 'calendar',
          documentation: key,
          detail: kindName(t, ExprTypes.string),
        });
      }
      return items;
    }
    // Skip the items already written in a list: [ "a", "b", |
    while (tokens[i]?.kind === ',' && tokens[i - 1]?.kind === 'string') {
      i -= 2;
    }
    if (tokens[i]?.kind === '[' && tokens[i - 1]?.kind === 'in') {
      i -= 1;
    } else if (tokens[i]?.kind !== '==' && tokens[i]?.kind !== '!=') {
      return undefined;
    }
    const lhs = chainBefore(tokens, i);
    const from = lhs === undefined ? undefined : typesOfChain(env, lhs.chain);
    const [cap, prop] = from?.rest ?? [];
    if (from === undefined || cap === undefined || prop === undefined || from.rest.length !== 2) {
      return undefined;
    }
    const path = `${cap}.${prop}`;
    const isAttribute = lhs?.chain[0] === 'device' && cap === 'attributes';
    const codes: string[] = [];
    for (const type of from.types) {
      const info = isAttribute ? type.attributes[prop] : type.properties[path];
      for (const code of info?.enumValues ?? []) {
        if (!codes.includes(code)) {
          codes.push(code);
        }
      }
    }
    for (const code of codes) {
      add({
        insertText: quote(code),
        label: code,
        kind: 'enumValue',
        documentation: isAttribute ? code : enumLabel(t, cap, prop, code),
        detail: isAttribute ? attributeLabel(t, from.types, prop) : propertyLabel(t, cap, prop),
      });
    }
    return items;
  };

  const values = valueContext();
  if (values !== undefined || inString) {
    return values ?? [];
  }

  if (prev?.kind === '.') {
    const target = chainBefore(tokens, tokens.length - 1);
    const methods = (list: readonly [string, string][]): void => {
      for (const [name, signature] of list) {
        add({
          insertText: `${name}(`,
          label: name,
          kind: 'method',
          documentation: tr(t, `app:expressions.functions.${name}`, name),
          detail: signature,
        });
      }
    };
    const members = (list: readonly [string, ExprType][], group: string): void => {
      for (const [name, type] of list) {
        add({
          insertText: name,
          label: name,
          kind: 'member',
          documentation: tr(t, `app:expressions.${group}.${name}`, name),
          detail: kindName(t, type),
        });
      }
    };
    const chain = target?.chain;
    if (chain?.length === 1 && chain[0] === 'device') {
      members(DEVICE_MEMBERS, 'deviceMembers');
      for (const cap of capabilitiesOf(env.deviceTypes)) {
        add({
          insertText: cap,
          label: cap,
          kind: 'member',
          documentation: capabilityLabel(t, cap),
          detail: kindName(t, ExprTypes.object),
        });
      }
      methods(DEVICE_METHODS);
      return items;
    }
    if (chain?.length === 2 && chain[0] === 'device' && chain[1] === 'health') {
      members(HEALTH_MEMBERS, 'deviceMembers');
      return items;
    }
    if (chain?.length === 2 && chain[0] === 'device' && chain[1] === 'attributes') {
      const keys = new Map(env.deviceTypes.flatMap((type) => Object.entries(type.attributes)));
      for (const [key, info] of keys) {
        add({
          insertText: key,
          label: key,
          kind: 'property',
          documentation: attributeLabel(t, env.deviceTypes, key),
          detail: kindName(t, mapAttributeType(info)),
        });
      }
      return items;
    }
    if (chain?.length === 1 && chain[0] === 'event') {
      members(EVENT_MEMBERS, 'eventMembers');
      return items;
    }
    if (chain?.length === 1 && chain[0] === 'refs') {
      for (const name of Object.keys(env.refs ?? {})) {
        add({
          insertText: name,
          label: name,
          kind: 'member',
          documentation: name,
          detail: kindName(t, ExprTypes.object),
        });
      }
      return items;
    }
    const from = chain === undefined ? undefined : typesOfChain(env, chain);
    if (from !== undefined && from.rest.length === 0) {
      for (const cap of capabilitiesOf(from.types)) {
        add({
          insertText: cap,
          label: cap,
          kind: 'member',
          documentation: capabilityLabel(t, cap),
          detail: kindName(t, ExprTypes.object),
        });
      }
      return items;
    }
    if (from !== undefined && from.rest.length === 1) {
      const cap = from.rest[0] ?? '';
      for (const [prop, type] of propertiesOf(from.types, cap)) {
        add({
          insertText: prop,
          label: prop,
          kind: 'property',
          documentation: propertyLabel(t, cap, prop),
          detail: kindName(t, type),
        });
      }
      return items;
    }
    // Methods by the type of the target.
    let kind: string = 'unknown';
    const before = tokens[tokens.length - 2];
    if (before?.kind === 'string') {
      kind = 'string';
    } else if (target !== undefined) {
      const text = source.slice(target.start, prev.start);
      const parsed = parse(tokenize(text).tokens);
      kind = parsed.ast === undefined ? 'unknown' : check(parsed.ast, env, 'any').type.kind;
    }
    if (kind === 'string' || kind === 'list' || kind === 'unknown') {
      methods(kind === 'list' ? STRING_METHODS.slice(0, 1) : STRING_METHODS);
    }
    if (kind === 'timestamp' || kind === 'unknown') {
      methods(TIMESTAMP_METHODS);
    }
    return items;
  }

  // Start of an operand: roots, variables, functions, keywords.
  for (const root of ['device', 'now', 'event', 'refs']) {
    const type = root === 'now' ? ExprTypes.timestamp : ExprTypes.object;
    add({
      insertText: root,
      label: root,
      kind: 'variable',
      documentation: tr(t, `app:expressions.roots.${root}`, root),
      detail: kindName(t, type),
    });
  }
  for (const [name, type] of Object.entries(env.variables ?? {})) {
    add({ insertText: name, label: name, kind: 'variable', documentation: name, detail: kindName(t, type) });
  }
  for (const [name, signature] of FUNCTIONS) {
    add({
      insertText: `${name}(`,
      label: name,
      kind: 'function',
      documentation: tr(t, `app:expressions.functions.${name}`, name),
      detail: signature,
    });
  }
  for (const [name, fn] of Object.entries(env.functions ?? {})) {
    add({
      insertText: `${name}(`,
      label: name,
      kind: 'function',
      documentation: name,
      detail: `${name}(${fn.argumentCount}) → ${kindName(t, fn.result)}`,
    });
  }
  for (const keyword of ['true', 'false', 'null']) {
    add({
      insertText: keyword,
      label: keyword,
      kind: 'keyword',
      documentation: tr(t, `app:expressions.keywords.${keyword}`, keyword),
      detail: '',
    });
  }
  return items;
}

/** The innermost node whose span contains `offset`. */
function nodeAt(node: AstNode, offset: number): AstNode | undefined {
  if (offset < node.start || offset > node.start + node.length) {
    return undefined;
  }
  const children: AstNode[] = [];
  switch (node.type) {
    case 'MemberAccess':
      children.push(node.target);
      break;
    case 'IndexAccess':
      children.push(node.target, node.index);
      break;
    case 'Call':
      children.push(node.target, ...node.args);
      break;
    case 'Unary':
      children.push(node.operand);
      break;
    case 'Binary':
      children.push(node.left, node.right);
      break;
    case 'Conditional':
      children.push(node.condition, node.trueBranch, node.falseBranch);
      break;
    case 'List':
      children.push(...node.items);
      break;
    default:
      break;
  }
  for (const child of children) {
    const found = nodeAt(child, offset);
    if (found !== undefined) {
      return found;
    }
  }
  return node;
}

/** Hover information at `offset` (spec EXP §8); works on expressions with type errors as long as they parse. */
export function hover(source: string, offset: number, env: ExpressionEnvironment, t: TFunction): HoverInfo | undefined {
  const parsed = parse(tokenize(source).tokens);
  if (parsed.ast === undefined) {
    return undefined;
  }
  const { nodeTypes } = check(parsed.ast, env, 'any');
  const node = nodeAt(parsed.ast, offset);
  if (node === undefined) {
    return undefined;
  }
  const type = kindName(t, nodeTypes.get(node) ?? ExprTypes.unknown);
  const base = { start: node.start, length: node.length, type };
  const text = source.slice(node.start, node.start + node.length);
  switch (node.type) {
    case 'Identifier': {
      const signature = FUNCTIONS.find(([n]) => n === node.name)?.[1];
      if (signature !== undefined) {
        return { ...base, title: signature, description: tr(t, `app:expressions.functions.${node.name}`, node.name) };
      }
      const root = ['device', 'now', 'event', 'refs'].includes(node.name);
      // Roots used as a member target carry no type of their own in the checker.
      const rootType = kindName(t, node.name === 'now' ? ExprTypes.timestamp : ExprTypes.object);
      return root
        ? {
            ...base,
            type: rootType,
            title: node.name,
            description: tr(t, `app:expressions.roots.${node.name}`, node.name),
          }
        : { ...base, title: node.name };
    }
    case 'MemberAccess': {
      const chain = buildMemberPath(node);
      const from = chain === undefined ? undefined : typesOfChain(env, chain);
      const [cap, prop] = from?.rest ?? [];
      if (from !== undefined && cap !== undefined && prop !== undefined && from.rest.length === 2) {
        if (chain?.[0] === 'device' && cap === 'attributes') {
          return { ...base, title: attributeLabel(t, from.types, prop), description: `${cap}.${prop}` };
        }
        return { ...base, title: propertyLabel(t, cap, prop), description: `${cap}.${prop}` };
      }
      if (from !== undefined && cap !== undefined && from.rest.length === 1) {
        return { ...base, title: capabilityLabel(t, cap), description: cap };
      }
      const group = chain?.[0] === 'event' ? 'eventMembers' : 'deviceMembers';
      return { ...base, title: tr(t, `app:expressions.${group}.${node.member}`, text) };
    }
    case 'Call': {
      const name = node.method ?? (node.target.type === 'Identifier' ? node.target.name : '');
      const signature = [...FUNCTIONS, ...STRING_METHODS, ...TIMESTAMP_METHODS, ...DEVICE_METHODS].find(
        ([n]) => n === name,
      )?.[1];
      return { ...base, title: signature ?? name, description: tr(t, `app:expressions.functions.${name}`, name) };
    }
    default:
      return { ...base, title: text };
  }
}

const COMPARISONS: Readonly<Record<string, string>> = {
  '==': 'eq',
  '!=': 'ne',
  '<': 'lt',
  '<=': 'le',
  '>': 'gt',
  '>=': 'ge',
};

/** Plain-language rendering of a compiled expression (spec EXP §8): "Door position is Open and Lock state is Unlocked". */
export function describe(compiled: CompiledExpression, t: TFunction): string {
  const source = compiled.source;
  const text = (node: AstNode): string => source.slice(node.start, node.start + node.length);
  const d = (key: string, fallback: string, args: Record<string, unknown>): string =>
    tr(t, `app:expressions.describe.${key}`, fallback, args);

  /** The capability and property of `device.cap.prop` or `refs.r.cap.prop`. */
  const propertyOf = (node: AstNode): { cap: string; prop: string; ref?: string } | undefined => {
    const chain = buildMemberPath(node);
    if (chain?.[0] === 'device' && chain.length === 3) {
      return { cap: chain[1] ?? '', prop: chain[2] ?? '' };
    }
    if (chain?.[0] === 'refs' && chain.length === 4) {
      return { ref: chain[1] ?? '', cap: chain[2] ?? '', prop: chain[3] ?? '' };
    }
    return undefined;
  };

  /** A text literal compared with an enum property shows the value's label. */
  const operand = (node: AstNode, other?: AstNode): string => {
    if (node.type === 'Literal' && node.kind === 'string' && other !== undefined) {
      const property = propertyOf(other);
      if (property !== undefined) {
        return enumLabel(t, property.cap, property.prop, node.value);
      }
    }
    return render(node, 0);
  };

  const durationText = (node: AstNode): string | undefined => {
    if (
      node.type !== 'Call' ||
      node.method !== undefined ||
      node.target.type !== 'Identifier' ||
      node.target.name !== 'duration'
    ) {
      return undefined;
    }
    const arg = node.args[0];
    if (arg?.type !== 'Literal' || arg.kind !== 'string') {
      return undefined;
    }
    const ticks = parseXmlDuration(arg.value);
    if (ticks === undefined) {
      return undefined;
    }
    const seconds = ticks / 10_000_000n;
    const units: [string, bigint][] = [
      ['days', 86_400n],
      ['hours', 3_600n],
      ['minutes', 60n],
      ['seconds', 1n],
    ];
    for (const [unit, size] of units) {
      if (ticks % 10_000_000n === 0n && seconds !== 0n && seconds % size === 0n) {
        return d(unit, formatDuration(ticks), { count: Number(seconds / size) });
      }
    }
    return formatDuration(ticks);
  };

  /** `level`: 1 inside an "and", 2 inside an "or": a nested operator of the other kind is parenthesised. */
  const render = (node: AstNode, level: number): string => {
    switch (node.type) {
      case 'Literal':
        switch (node.kind) {
          case 'bool':
            return d(node.value ? 'true' : 'false', String(node.value), {});
          case 'null':
            return d('null', 'null', {});
          case 'string':
            return `“${node.value}”`;
          default:
            return node.value.toString();
        }
      case 'Identifier':
        return node.name === 'now' ? d('now', 'now', {}) : node.name;
      case 'MemberAccess': {
        const property = propertyOf(node);
        if (property !== undefined) {
          const label = propertyLabel(t, property.cap, property.prop);
          return property.ref === undefined
            ? label
            : d('ofRef', `${label} (${property.ref})`, { property: label, ref: property.ref });
        }
        const chain = buildMemberPath(node);
        if (chain?.[0] === 'device' || chain?.[0] === 'event') {
          const group = chain[0] === 'event' ? 'eventMembers' : 'deviceMembers';
          return tr(t, `app:expressions.${group}.${node.member}`, text(node));
        }
        if (['hour', 'minute', 'dayOfWeek'].includes(node.member)) {
          return d(`${node.member}Of`, text(node), { value: render(node.target, 0) });
        }
        return text(node);
      }
      case 'Unary':
        return node.op === '!'
          ? d('not', `not ${render(node.operand, 3)}`, { operand: render(node.operand, 3) })
          : text(node);
      case 'Binary': {
        if (node.op === '&&' || node.op === '||') {
          const mine = node.op === '&&' ? 1 : 2;
          const inner = d(node.op === '&&' ? 'and' : 'or', text(node), {
            left: render(node.left, mine),
            right: render(node.right, mine),
          });
          return level !== 0 && level !== mine ? `(${inner})` : inner;
        }
        const comparison = COMPARISONS[node.op];
        if (comparison !== undefined) {
          return d(comparison, text(node), {
            left: operand(node.left, node.right),
            right: operand(node.right, node.left),
          });
        }
        if (node.op === 'in' && node.right.type === 'List') {
          const items = node.right.items.map((item) => operand(item, node.left)).join(d('listSeparator', ', ', {}));
          return d('in', text(node), { left: render(node.left, 0), items });
        }
        return text(node);
      }
      case 'Call': {
        const duration = durationText(node);
        if (duration !== undefined) {
          return duration;
        }
        const name = node.method ?? (node.target.type === 'Identifier' ? node.target.name : '');
        const [arg] = node.args;
        const literal = arg?.type === 'Literal' && arg.kind === 'string' ? arg.value : undefined;
        if (node.method === undefined && name === 'has' && arg !== undefined) {
          return d('has', text(node), { value: render(arg, 0) });
        }
        if (node.method === undefined && name === 'inSchedule' && literal !== undefined) {
          return d('inSchedule', text(node), { key: literal });
        }
        if (node.method === undefined && name === 'ago' && arg !== undefined) {
          return d('ago', text(node), { duration: render(arg, 0) });
        }
        const isDevice = node.target.type === 'Identifier' && node.target.name === 'device';
        if (isDevice && (name === 'quality' || name === 'changedAgo') && literal !== undefined) {
          const dot = literal.lastIndexOf('.');
          const label = propertyLabel(t, literal.slice(0, dot), literal.slice(dot + 1));
          return d(name, text(node), { property: label });
        }
        if (isDevice && name === 'isA' && literal !== undefined) {
          return d('isA', text(node), { type: tr(t, `types:types.${literal}.name`, literal) });
        }
        return text(node);
      }
      case 'Conditional':
        return d('conditional', text(node), {
          condition: render(node.condition, 0),
          whenTrue: render(node.trueBranch, 0),
          whenFalse: render(node.falseBranch, 0),
        });
      default:
        return text(node);
    }
  };
  return render(compiled.ast, 0);
}
