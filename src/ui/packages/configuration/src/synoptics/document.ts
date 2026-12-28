import { isRecord, migrate, num, str, type Fields, type Text } from '@watchpoint/operation/synoptics';

/** An element of the plan, as written: fields the editor does not know stay. */
export type PlanElement = Fields & { readonly id: string; readonly type: string; readonly layer: string } & {
  readonly locked?: unknown;
  readonly strokeWidth?: unknown;
};

/**
 * The document of a plan in the editor (spec SYN §4): the JSON as it was read, brought to the current schema version.
 * It is never changed in place; a command gives another document that shares what did not change.
 */
export interface PlanDocument {
  readonly id: string;
  readonly kind: string;
  readonly name: Text;
  readonly location?: string | null;
  readonly canvas: Readonly<Record<string, unknown>> & { readonly width: number; readonly height: number };
  readonly layers: readonly (Fields & { readonly id: string; readonly locked?: unknown })[];
  readonly elements: readonly PlanElement[];
  readonly smartSymbols?: unknown;
  readonly [field: string]: unknown;
}

const named = (value: Fields) => typeof value.id === 'string';
const isElement = (value: unknown) =>
  isRecord(value) && named(value) && typeof value.type === 'string' && typeof value.layer === 'string';

/**
 * Reads a document for editing; `undefined` when it is of a newer version or not a plan. Nothing is left out or put
 * right: what cannot be shown whole is not opened, because a save writes the whole document.
 */
export function openDocument(content: unknown): PlanDocument | undefined {
  const document = isRecord(content) ? migrate(content as Record<string, unknown>) : undefined;
  if (document === undefined) {
    return undefined;
  }
  const { canvas, layers, elements } = document as Fields;
  const readable =
    isRecord(canvas) &&
    num(canvas.width, 0) > 0 &&
    num(canvas.height, 0) > 0 &&
    Array.isArray(layers) &&
    layers.every((layer) => isRecord(layer) && named(layer)) &&
    Array.isArray(elements) &&
    elements.every(isElement);
  return readable ? (document as unknown as PlanDocument) : undefined;
}

/** Whether two JSON values say the same, whatever the order of their members (the database does not keep it). */
export function sameContent(a: unknown, b: unknown): boolean {
  if (a === b) {
    return true;
  }
  if (Array.isArray(a) || Array.isArray(b)) {
    return Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((v, i) => sameContent(v, b[i]));
  }
  if (typeof a !== 'object' || typeof b !== 'object' || a === null || b === null) {
    return false;
  }
  // A member without a value is not written.
  const of = (value: object) => Object.entries(value).filter(([, v]) => v !== undefined);
  const other = new Map<string, unknown>(of(b));
  const own = of(a);
  return own.length === other.size && own.every(([key, value]) => other.has(key) && sameContent(value, other.get(key)));
}

/** An empty plan with one layer. */
export function newDocument(from: {
  id: string;
  name: Text;
  location: string | undefined;
  width: number;
  height: number;
  layerName: Text;
}): PlanDocument {
  return {
    schemaVersion: 1,
    id: from.id,
    kind: 'plan',
    name: from.name,
    ...(from.location === undefined ? {} : { location: from.location }),
    canvas: { width: from.width, height: from.height },
    layers: [{ id: crypto.randomUUID(), name: from.layerName }],
    elements: [],
  };
}

/** The elements a person selects and moves: those in no group. */
export function rootIds(document: PlanDocument): string[] {
  const inGroup = new Set(document.elements.flatMap((e) => (e.type === 'group' ? childrenOf(e) : [])));
  return document.elements.filter((e) => !inGroup.has(e.id)).map((e) => e.id);
}

export const childrenOf = (element: PlanElement): string[] =>
  element.type === 'group' && Array.isArray(element.children)
    ? element.children.flatMap((child) => str(child) ?? []).filter((child) => child !== element.id)
    : [];

/** The element without its lock, as if it had never had one. */
export function unlocked(element: PlanElement): PlanElement {
  const free: { -readonly [K in keyof PlanElement]: PlanElement[K] } = { ...element };
  delete free.locked;
  return free;
}

/** The element, and every element inside it; a group that holds itself ends. */
export function withChildren(document: PlanDocument, ids: Iterable<string>): Set<string> {
  const byId = new Map(document.elements.map((e) => [e.id, e]));
  const found = new Set<string>();
  const add = (id: string) => {
    const element = byId.get(id);
    if (element !== undefined && !found.has(id)) {
      found.add(id);
      childrenOf(element).forEach(add);
    }
  };
  for (const id of ids) {
    add(id);
  }
  return found;
}

/** The ids that may be changed: not locked, and on a layer that is not locked. */
export function changeable(document: PlanDocument, ids: Iterable<string>): Set<string> {
  const lockedLayers = new Set(document.layers.filter((l) => l.locked === true).map((l) => l.id));
  const wanted = new Set(ids);
  return new Set(
    document.elements
      .filter((e) => wanted.has(e.id) && e.locked !== true && !lockedLayers.has(e.layer))
      .map((e) => e.id),
  );
}
