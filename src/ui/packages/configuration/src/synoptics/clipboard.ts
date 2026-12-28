import { isRecord, num, records, str, type Box } from '@watchpoint/operation/synoptics';
import type { Boxes } from './arrange.ts';
import { centreOf, place } from './commands.ts';
import { childrenOf, unlocked, withChildren, type PlanDocument, type PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { unionOf } from './picking.ts';

/** What was copied of a plan: elements as written, groups with what is in them. */
export interface Copied {
  /** The plan it is from. */
  readonly from: string;
  readonly elements: readonly PlanElement[];
  /** Those that were selected. */
  readonly roots: readonly string[];
  readonly box: Box | undefined;
  /** The definitions of its smart symbols that the plan itself holds. */
  readonly symbols: readonly unknown[];
}

/** How far beside its original a copy lies, in units of the plan. */
const beside = 20;

export function copyOf(document: PlanDocument, ids: readonly string[], boxes: Boxes): Copied {
  const all = withChildren(document, ids);
  const elements = document.elements.filter((e) => all.has(e.id));
  const definitions = new Set(elements.flatMap((e) => str(e.definition) ?? []));
  return {
    from: document.id,
    elements,
    roots: elements.filter((e) => ids.includes(e.id)).map((e) => e.id),
    box: unionOf(ids.flatMap((id) => boxes.get(id) ?? [])),
    symbols: records(document.smartSymbols).filter((s) => definitions.has(str(s.id) ?? '')),
  };
}

/** The layer new elements go to: the uppermost that is shown and not locked. */
export const freeLayer = (document: PlanDocument): string | undefined =>
  (
    document.layers.findLast((l) => l.locked !== true && l.visible !== false) ??
    document.layers.findLast((l) => l.locked !== true)
  )?.id;

/**
 * Puts what was copied over everything else, with new ids and all its bindings. An element keeps its layer where the plan has
 * it. What would lie outside the plan is put into its middle.
 */
export function pasteOf(
  copied: Copied,
  into: PlanDocument,
  options: {
    readonly newId: () => string;
    /** How often it was pasted beside its original: each time a little further. */
    readonly beside?: number;
  },
): { readonly command: Command; readonly ids: readonly string[] } {
  const free = freeLayer(into);
  if (free === undefined || copied.elements.length === 0) {
    return { command: (document) => document, ids: [] };
  }
  const { width, height } = into.canvas;
  const { box } = copied;
  let [dx, dy] = [(options.beside ?? 0) * beside, (options.beside ?? 0) * beside];
  if (
    box !== undefined &&
    (box.left + dx >= width || box.top + dy >= height || box.right + dx <= 0 || box.bottom + dy <= 0)
  ) {
    const middle = centreOf(box);
    [dx, dy] = [width / 2 - middle.x, height / 2 - middle.y];
  }
  const layers = new Set(into.layers.filter((l) => l.locked !== true).map((l) => l.id));
  const ids = new Map(copied.elements.map((e) => [e.id, options.newId()]));
  const roots = new Set(copied.roots);
  const elements = copied.elements.map((e): PlanElement => {
    // A copy is there to be placed: it is not locked.
    const rest = unlocked(e);
    return {
      ...rest,
      id: ids.get(e.id) ?? e.id,
      layer: layers.has(e.layer) ? e.layer : free,
      ...(e.type === 'group' ? { children: childrenOf(e).flatMap((child) => ids.get(child) ?? []) } : {}),
      ...(roots.has(e.id) ? { x: place(num(e.x, 0) + dx), y: place(num(e.y, 0) + dy) } : {}),
    };
  });
  return {
    ids: copied.roots.map((id) => ids.get(id) ?? id),
    command: (document) => {
      const known = new Set(records(document.smartSymbols).map((s) => s.id));
      const symbols = copied.symbols.filter((s) => isRecord(s) && !known.has(s.id));
      return {
        ...document,
        elements: [...document.elements, ...elements],
        ...(symbols.length === 0 ? {} : { smartSymbols: [...records(document.smartSymbols), ...symbols] }),
      };
    },
  };
}

const held = new WeakMap<object, { readonly user: string; copied: Copied; pasted: number }>();

/**
 * What was copied in this window, for every plan in it, of the person signed in. It is not on the clipboard of the system:
 * what comes from there could be anything.
 */
export const clipboardOf = (owner: object, user: string) => ({
  put(copied: Copied) {
    held.set(owner, { user, copied, pasted: 0 });
  },
  has: () => held.get(owner)?.user === user,
  /** What to paste into a plan, and how far beside: in the plan it is from never on the original itself. */
  take(into: PlanDocument): { readonly copied: Copied; readonly beside: number } | undefined {
    const now = held.get(owner);
    if (now?.user !== user) {
      return undefined;
    }
    if (now.copied.from === into.id) {
      now.pasted += 1;
      return { copied: now.copied, beside: now.pasted };
    }
    return { copied: now.copied, beside: 0 };
  },
});
