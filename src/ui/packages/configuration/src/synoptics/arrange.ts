import { num, type Box } from '@watchpoint/operation/synoptics';
import { centreOf, each, largest, place, turned } from './commands.ts';
import {
  changeable,
  childrenOf,
  rootIds,
  unlocked,
  withChildren,
  type PlanDocument,
  type PlanElement,
} from './document.ts';
import type { Command } from './history.ts';
import { unionOf } from './picking.ts';

/** The boxes of what is drawn, by the id of the selected element (`boxesOf`). */
export type Boxes = ReadonlyMap<string, Box>;

export type Side = 'left' | 'centre' | 'right' | 'top' | 'middle' | 'bottom';

const same: Command = (document) => document;

/** Moves each element by a way of its own. */
function moveEach(ways: ReadonlyMap<string, readonly [number, number]>): Command {
  const moving = [...ways].filter(([, [dx, dy]]) => dx !== 0 || dy !== 0).map(([id]) => id);
  return each(moving, (e) => {
    const [dx, dy] = ways.get(e.id) ?? [0, 0];
    return { ...e, x: place(num(e.x, 0) + dx), y: place(num(e.y, 0) + dy) };
  });
}

/** Puts one side, or the middle, of each element where that of all of them together is. What is locked counts, and stays. */
export function align(ids: readonly string[], side: Side, boxes: Boxes): Command {
  const found = ids.flatMap((id) => {
    const box = boxes.get(id);
    return box === undefined ? [] : [[id, box] as const];
  });
  const all = unionOf(found.map(([, box]) => box));
  if (all === undefined || found.length < 2) {
    return same;
  }
  const at = (box: Box) => (side === 'centre' ? centreOf(box).x : side === 'middle' ? centreOf(box).y : box[side]);
  const across = side === 'left' || side === 'centre' || side === 'right';
  return moveEach(
    new Map(
      found.map(([id, box]) => {
        const by = at(all) - at(box);
        return [id, across ? [by, 0] : [0, by]] as const;
      }),
    ),
  );
}

/** Makes the gaps between the elements equal; the two outermost stay. */
export function distribute(ids: readonly string[], way: 'across' | 'down', boxes: Boxes): Command {
  const [low, high] = way === 'across' ? (['left', 'right'] as const) : (['top', 'bottom'] as const);
  const found = ids
    .flatMap((id) => {
      const box = boxes.get(id);
      return box === undefined ? [] : [{ id, from: box[low], size: box[high] - box[low] }];
    })
    .sort((a, b) => a.from + a.size / 2 - (b.from + b.size / 2));
  const [first, last] = [found[0], found.at(-1)];
  if (first === undefined || last === undefined || found.length < 3) {
    return same;
  }
  const room = last.from + last.size - first.from - found.reduce((sum, e) => sum + e.size, 0);
  const gap = room / (found.length - 1);
  let at = first.from;
  return moveEach(
    new Map(
      found.map((e) => {
        const by = e === last ? 0 : at - e.from;
        at += e.size + gap;
        return [e.id, way === 'across' ? [by, 0] : [0, by]] as const;
      }),
    ),
  );
}

export type Order = 'front' | 'forward' | 'backward' | 'back';

/** One layer's elements in their new order. */
function ordered(list: readonly string[], chosen: ReadonlySet<string>, to: Order): string[] {
  const [moving, others] = [list.filter((id) => chosen.has(id)), list.filter((id) => !chosen.has(id))];
  if (to === 'front' || to === 'back') {
    return to === 'front' ? [...others, ...moving] : [...moving, ...others];
  }
  // One step past the next element that is not chosen, from the end that is moved to.
  const next = to === 'forward' ? [...list].reverse() : [...list];
  for (let i = 1; i < next.length; i += 1) {
    const [before, here] = [next[i - 1], next[i]];
    if (before !== undefined && here !== undefined && chosen.has(here) && !chosen.has(before)) {
      [next[i - 1], next[i]] = [here, before];
    }
  }
  return to === 'forward' ? next.reverse() : next;
}

/** Changes what is drawn over what, within each layer: the order of layers is that of the layers panel. */
export function reorder(ids: readonly string[], to: Order): Command {
  return (document) => {
    const chosen = changeable(document, ids);
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    const layers = new Map<string, string[]>();
    for (const id of rootIds(document)) {
      const layer = byId.get(id)?.layer ?? '';
      layers.set(layer, [...(layers.get(layer) ?? []), id]);
    }
    // Each element takes the place in the list that another one of its layer had.
    const taken = new Map<string, string>();
    layers.forEach((list) => {
      ordered(list, chosen, to).forEach((id, i) => {
        taken.set(list[i] ?? id, id);
      });
    });
    return [...taken].every(([was, is]) => was === is)
      ? document
      : { ...document, elements: document.elements.map((e) => byId.get(taken.get(e.id) ?? e.id) ?? e) };
  };
}

/** Makes one element of several, which looks as they did. It lies where the uppermost of them was. */
export function group(ids: readonly string[], id: string, boxes: Boxes): Command {
  return (document) => {
    const chosen = changeable(document, ids);
    const layerOrder = new Map(document.layers.map((l, i) => [l.id, i]));
    const parts = document.elements
      .filter((e) => chosen.has(e.id))
      .sort((a, b) => (layerOrder.get(a.layer) ?? 0) - (layerOrder.get(b.layer) ?? 0));
    const top = parts.at(-1);
    if (top === undefined || parts.length < 2) {
      return document;
    }
    const all = unionOf(parts.flatMap((e) => boxes.get(e.id) ?? []));
    const [x, y] = [place(all?.left ?? 0), place(all?.top ?? 0)];
    const inside = withChildren(document, chosen);
    const made: PlanElement = { id, type: 'group', layer: top.layer, x, y, children: parts.map((e) => e.id) };
    const elements = document.elements.flatMap((e) => {
      if (!inside.has(e.id)) {
        return [e];
      }
      // On one layer with the group: hiding a layer never takes a part out of it.
      const own = { ...e, layer: top.layer };
      const part = chosen.has(e.id) ? { ...own, x: place(num(e.x, 0) - x), y: place(num(e.y, 0) - y) } : own;
      return e === top ? [part, made] : [part];
    });
    return { ...document, elements };
  };
}

/** What an element in a group becomes on its own: where, how large and how far turned it was seen. */
function released(e: PlanElement, from: PlanElement): PlanElement {
  const scale = num(from.scale, 1);
  const [x, y] = turned(num(e.x, 0) * scale, num(e.y, 0) * scale, num(from.rotation, 0));
  const rotation = (num(e.rotation, 0) + num(from.rotation, 0)) % 360;
  const [least, most] = [
    Math.max(num(e.minZoom, 0), num(from.minZoom, 0)),
    Math.min(num(e.maxZoom, Infinity), num(from.maxZoom, Infinity)),
  ];
  return {
    ...e,
    x: place(num(from.x, 0) + x),
    y: place(num(from.y, 0) + y),
    ...(rotation === num(e.rotation, 0) ? {} : { rotation: place(rotation) }),
    ...(scale === 1 ? {} : { scale: Math.min(largest, num(e.scale, 1) * scale) }),
    ...(least === num(e.minZoom, 0) ? {} : { minZoom: least }),
    ...(most === num(e.maxZoom, Infinity) ? {} : { maxZoom: most }),
  };
}

/** Takes groups apart; their elements lie where the group was, in their order. */
export function ungroup(ids: readonly string[]): Command {
  return (document) => {
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    const groups = new Set([...changeable(document, ids)].filter((id) => byId.get(id)?.type === 'group'));
    if (groups.size === 0) {
      return document;
    }
    const parts = new Set([...groups].flatMap((id) => childrenOf(byId.get(id) as PlanElement)));
    const elements = document.elements.flatMap((e) =>
      groups.has(e.id)
        ? childrenOf(e).flatMap((child) => {
            const part = byId.get(child);
            return part === undefined ? [] : [released(part, e)];
          })
        : parts.has(e.id)
          ? []
          : [e],
    );
    return { ...document, elements };
  };
}

/** Whether taking these groups apart loses something: a name, or a condition for showing them, is the group's alone. */
export function lostWith(document: PlanDocument, ids: readonly string[]): boolean {
  const free = changeable(document, ids);
  return document.elements.some(
    (e) => free.has(e.id) && e.type === 'group' && (e.label !== undefined || e.visibleWhen !== undefined),
  );
}

/** The elements that groups are made of, to select them once the groups are taken apart. */
export const partsOf = (document: PlanDocument, ids: readonly string[]): string[] =>
  document.elements.filter((e) => ids.includes(e.id)).flatMap((e) => (e.type === 'group' ? childrenOf(e) : [e.id]));

/** Locks elements or frees them; those on a locked layer are the layer's. */
export function setLocked(ids: readonly string[], on: boolean): Command {
  return (document) => {
    const lockedLayers = new Set(document.layers.filter((l) => l.locked === true).map((l) => l.id));
    const chosen = new Set(ids);
    let changed = false;
    const elements = document.elements.map((e) => {
      if (!chosen.has(e.id) || lockedLayers.has(e.layer) || (e.locked === true) === on) {
        return e;
      }
      changed = true;
      return on ? { ...e, locked: true } : unlocked(e);
    });
    return changed ? { ...document, elements } : document;
  };
}
