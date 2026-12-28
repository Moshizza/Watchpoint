import {
  drawList,
  isRecord,
  num,
  ownBoundsOf,
  points,
  readPlan,
  records,
  str,
  type DrawItem,
  type Text,
} from '@watchpoint/operation/synoptics';
import { centreOf, each, largest, place, tidy } from './commands.ts';
import { freeLayer } from './clipboard.ts';
import { changeable, childrenOf, sameContent, withChildren, type PlanDocument, type PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { unionOf, boxesOf, type At } from './picking.ts';

type Members = Readonly<Record<string, unknown>>;

/** What an instance is asked for (spec SYN §10). `types`: the types of device that fit; without them every one does. */
export interface Slot {
  readonly name: string;
  readonly kind: 'device' | 'text';
  readonly types?: readonly string[];
}

/** A smart symbol: a drawing whose devices and texts have names instead of values. */
export interface SmartSymbol {
  readonly id: string;
  readonly name: Text;
  readonly parameters: readonly Slot[];
  readonly elements: readonly Members[];
}

/** The limits of the plan format (`schemas/synoptic.schema.json`). */
export const mostParts = 200;
export const mostSlots = 20;
const slotName = /^[A-Za-z][A-Za-z0-9]{0,38}$/;

/** What a part of a smart symbol may say, by its type; where it is comes on top. */
const kept: Readonly<Record<string, readonly string[]>> = {
  shape: ['w', 'h', 'shape', 'points', 'stroke', 'fill', 'strokeWidth'],
  text: ['w', 'h', 'text', 'fontSize', 'colour'],
  icon: ['w', 'h', 'icon', 'colour'],
  device: ['device', 'size'],
  value: ['w', 'h', 'device', 'property'],
};
const where = ['type', 'x', 'y', 'rotation'];
/** What says nothing of how it looks: nobody misses it. */
const unsaid = ['id', 'layer', 'locked', 'scale', 'children'];
/** What is written and is what the drawing takes anyway. */
const usual: Members = {
  showLabel: true,
  onClick: 'panel',
  weight: 'normal',
  align: 'start',
  minZoom: 0,
  appearance: [],
};

/** The smart symbols that the plan itself holds. */
export const symbolsOf = (document: PlanDocument): readonly SmartSymbol[] =>
  records(document.smartSymbols) as unknown as readonly SmartSymbol[];

/** Something of the selection that a smart symbol cannot hold: a whole element, or one thing said of it. */
export interface Loss {
  readonly type: string;
  /** `undefined`: the element as a whole. */
  readonly field: string | undefined;
}

export interface Content {
  /** The parts in the order they are drawn, around the point that becomes the place of the instance. */
  readonly parts: readonly Members[];
  readonly losses: readonly Loss[];
  readonly at: At;
}

const words = { deleted: '', unavailable: '', broken: '' };

/** The items as drawn, by the id of their element: an element in a group has its place on the plan. */
function drawn(document: PlanDocument): ReadonlyMap<string, DrawItem> {
  const plan = readPlan(document);
  return new Map((plan === undefined ? [] : drawList(plan, { culture: 'en', words })).map((item) => [item.id, item]));
}

const length = (value: number) => tidy(Math.min(largest, Math.max(0.01, value)));

/** The sizes of an element that stood in something larger or smaller, without that around it. */
function outOf(e: Members, item: DrawItem): Members {
  const { scale } = item.placement;
  if (scale === 1) {
    return e;
  }
  const own = ownBoundsOf(item);
  // As written: what is drawn can stand out of its frame.
  const [w, h] = [num(e['w'], own.right - own.left), num(e['h'], own.bottom - own.top)];
  switch (e['type']) {
    case 'device':
      return { ...e, size: length(num(e['size'], 32) * scale) };
    case 'text':
      return { ...e, w: length(w * scale), fontSize: length(num(e['fontSize'], 16) * scale) };
    case 'shape': {
      const strokeWidth = length(num(e['strokeWidth'], 1) * scale);
      const at = points(e['points']);
      return at.length > 1
        ? { ...e, strokeWidth, points: at.map(([x, y]) => [place(x * scale), place(y * scale)]) }
        : { ...e, strokeWidth, w: length(w * scale), ...(h === 0 ? {} : { h: length(h * scale) }) };
    }
    default:
      return { ...e, w: length(w * scale), h: length(h * scale) };
  }
}

const angle = (degrees: number) => tidy(((degrees % 360) + 360) % 360);

/** Without the members that have no value: they are not written. */
const spoken = (value: Members): Members =>
  Object.fromEntries(Object.entries(value).filter(([, member]) => member !== undefined));

/** What the selected elements are as a smart symbol, and what of them it cannot hold. */
export function contentOf(document: PlanDocument, ids: readonly string[]): Content {
  const chosen = withChildren(document, ids);
  const items = drawn(document);
  const box = unionOf(ids.flatMap((id) => boxesOf(document).get(id) ?? []));
  const middle = box === undefined ? { x: 0, y: 0 } : centreOf(box);
  const at = { x: place(middle.x), y: place(middle.y) };
  const order = new Map([...items.keys()].map((id, i) => [id, i]));
  const losses: Loss[] = [];
  const parts = document.elements
    .filter((e) => chosen.has(e.id))
    .sort((a, b) => (order.get(a.id) ?? 0) - (order.get(b.id) ?? 0))
    .flatMap((e): Members[] => {
      const written = e as unknown as Members;
      const may = kept[e.type];
      const item = items.get(e.id);
      const group = e.type === 'group';
      if (!group && (may === undefined || item === undefined)) {
        losses.push({ type: e.type, field: undefined });
        return [];
      }
      const fields = [...where, ...(may ?? [])];
      for (const [key, value] of Object.entries(written)) {
        const nothing = value === undefined || value === null || sameContent(value, usual[key]);
        if (!fields.includes(key) && !unsaid.includes(key) && !nothing) {
          losses.push({ type: e.type, field: key });
        }
      }
      if (group || item === undefined) {
        return [];
      }
      const { x, y, rotation } = item.placement;
      const own = Object.fromEntries(
        fields.flatMap((key) => (written[key] === undefined ? [] : [[key, written[key]]])),
      );
      const turn = angle(rotation);
      return [
        spoken({
          ...outOf(own, item),
          x: place(x - at.x),
          y: place(y - at.y),
          rotation: turn === 0 ? undefined : turn,
        }),
      ];
    });
  return { parts, losses, at };
}

/** A device or a text of the selection that can become a slot. */
export interface Candidate {
  /** The parts it is in. */
  readonly parts: readonly number[];
  readonly kind: Slot['kind'];
  readonly value: string | Text;
}

/** Each device once, however often it is used, and each text. */
export function candidatesOf(parts: readonly Members[]): readonly Candidate[] {
  const devices = new Map<string, number[]>();
  const found: Candidate[] = [];
  parts.forEach((part, i) => {
    const device = str(part['device']);
    if (device !== undefined) {
      const known = devices.get(device);
      if (known === undefined) {
        const list = [i];
        devices.set(device, list);
        found.push({ parts: list, kind: 'device', value: device });
      } else {
        known.push(i);
      }
    } else if (part['type'] === 'text' && isRecord(part['text'])) {
      found.push({ parts: [i], kind: 'text', value: part['text'] as Text });
    }
  });
  return found;
}

/**
 * What each device and text was called in a symbol that is made again: by its kind and type, in their order, so that the
 * instances there are keep what they have. `unsure`: another one could be meant by the same name, so a person looks at it.
 */
export function knownSlots(
  candidates: readonly { readonly kind: Slot['kind']; readonly type: string | undefined }[],
  before: SmartSymbol | undefined,
): readonly ({ readonly name: string; readonly unsure: boolean } | undefined)[] {
  const slots = before?.parameters ?? [];
  const left = [...slots];
  const fits = (slot: Slot, { kind, type }: (typeof candidates)[number]) =>
    slot.kind === kind &&
    (kind === 'text' || (slot.types ?? []).length === 0 || slot.types?.includes(type ?? '') === true);
  return candidates.map((candidate) => {
    const at = left.findIndex((slot) => fits(slot, candidate));
    const [slot] = at < 0 ? [] : left.splice(at, 1);
    return slot === undefined
      ? undefined
      : {
          name: slot.name,
          unsure:
            slots.filter((one) => fits(one, candidate)).length > 1 ||
            candidates.filter((one) => fits(slot, one)).length > 1,
        };
  });
}

/** A name for a slot that is free: the last word of what it is for, with a number when it is taken. */
export function freeSlotName(wish: string, taken: ReadonlySet<string>): string {
  const word = (wish.split(/[^A-Za-z0-9]+/).findLast((part) => /^[A-Za-z]/.test(part)) ?? 'slot').slice(0, 30);
  for (let n = 1; ; n += 1) {
    const name = n === 1 ? word : `${word}${String(n)}`;
    if (!taken.has(name.toLowerCase())) {
      return name;
    }
  }
}

/** Why the names of slots cannot be used: one that is no name, or two that are the same. */
export function wrongName(name: string, all: readonly string[]): 'form' | 'twice' | undefined {
  if (!slotName.test(name)) {
    return 'form';
  }
  return all.filter((other) => other.toLowerCase() === name.toLowerCase()).length > 1 ? 'twice' : undefined;
}

/** The definition: the chosen devices and texts replaced by the names of their slots. */
export function definitionOf(
  id: string,
  name: Text,
  content: Content,
  slots: readonly { readonly candidate: Candidate; readonly slot: Slot }[],
): SmartSymbol {
  const elements = content.parts.map((part) => ({ ...part }));
  for (const { candidate, slot } of slots) {
    for (const index of candidate.parts) {
      const part = elements[index];
      if (part !== undefined) {
        elements[index] = { ...part, [slot.kind]: `$${slot.name}` };
      }
    }
  }
  return { id, name, parameters: slots.map(({ slot }) => slot), elements };
}

export type Answers = Readonly<Record<string, string | Text>>;

/** The slots that have no answer yet: no device, or a text without a word in any language. */
export const missingSlots = (symbol: SmartSymbol, answers: Answers): readonly Slot[] =>
  symbol.parameters.filter(({ name }) => {
    const answer = answers[name];
    return typeof answer === 'string' ? answer === '' : !Object.values(answer ?? {}).some((text) => text?.trim());
  });

const instanceOf = (id: string, layer: string, definition: string, answers: Answers, at: At): PlanElement => ({
  id,
  type: 'smartSymbolInstance',
  layer,
  x: place(at.x),
  y: place(at.y),
  definition,
  parameters: answers,
});

/** The plan with the definition in it, in place of one with the same id. */
const holding = (document: PlanDocument, symbol: SmartSymbol | undefined): PlanDocument => {
  const own = symbolsOf(document);
  return symbol === undefined || own.includes(symbol)
    ? document
    : {
        ...document,
        smartSymbols: own.some(({ id }) => id === symbol.id)
          ? own.map((one) => (one.id === symbol.id ? symbol : one))
          : [...own, symbol],
      };
};

/** Whether all that is selected may be replaced: not half of it, when something is locked. */
export function mayBeMade(document: PlanDocument, ids: readonly string[]): boolean {
  const all = withChildren(document, ids);
  return ids.length > 0 && changeable(document, all).size === all.size;
}

/**
 * Puts an instance where the selected elements were, at the place of the uppermost of them. `keep`: the definition, when the
 * plan itself holds it.
 */
export const replaceBy =
  (ids: readonly string[], id: string, definition: string, answers: Answers, at: At, keep?: SmartSymbol): Command =>
  (document) => {
    const going = withChildren(document, ids);
    const last = document.elements.findLast((e) => ids.includes(e.id));
    if (last === undefined || !mayBeMade(document, ids)) {
      return document;
    }
    const instance = instanceOf(id, last.layer, definition, answers, at);
    return holding(
      {
        ...document,
        elements: document.elements.flatMap((e) => (e.id === last.id ? [instance] : going.has(e.id) ? [] : [e])),
      },
      keep,
    );
  };

/** A new instance over everything else; nothing when no layer is free. */
export const putInstance =
  (id: string, definition: string, answers: Answers, at: At, keep?: SmartSymbol): Command =>
  (document) => {
    const layer = freeLayer(document);
    return layer === undefined
      ? document
      : holding(
          { ...document, elements: [...document.elements, instanceOf(id, layer, definition, answers, at)] },
          keep,
        );
  };

/** Other devices and texts in the slots of an instance. */
export const setAnswers = (instance: string, answers: Answers): Command =>
  each([instance], (e) => ({ ...e, parameters: answers }) as PlanElement);

/** Makes elements of an instance again, in its place in the order and as large as it was. */
export function takeApart(
  document: PlanDocument,
  instance: string,
  symbol: SmartSymbol,
  newId: () => string,
): { readonly command: Command; readonly ids: readonly string[]; readonly lost: boolean } {
  const e = document.elements.find((one) => one.id === instance);
  const nothing = { command: (now: PlanDocument) => now, ids: [], lost: false };
  if (e === undefined || !mayBeMade(document, [instance])) {
    return nothing;
  }
  const answers = isRecord((e as unknown as Members)['parameters'])
    ? ((e as unknown as Members)['parameters'] as Members)
    : {};
  // As drawn on its own, also when the definition is in the library or its layer is hidden.
  const items = drawn({
    ...document,
    layers: [{ id: e.layer }],
    elements: [e],
    smartSymbols: [{ ...symbol, id: str(e.definition) ?? '' }],
  });
  // From which zoom on it was seen is true of each part; a name and a condition are of the whole.
  const range = Object.fromEntries(
    ['minZoom', 'maxZoom'].flatMap((key) => {
      const value = (e as unknown as Members)[key];
      return typeof value === 'number' ? [[key, value]] : [];
    }),
  );
  const parts = symbol.elements.flatMap((part, i): PlanElement[] => {
    const item = items.get(`${instance}/${String(i)}`);
    if (item === undefined) {
      return [];
    }
    const filled = Object.fromEntries(
      Object.entries(part).map(([key, value]) => [
        key,
        typeof value === 'string' && value.startsWith('$') ? answers[value.slice(1)] : value,
      ]),
    );
    const { x, y, rotation } = item.placement;
    const turn = angle(rotation);
    return [
      {
        ...spoken({ ...outOf(filled, item), rotation: turn === 0 ? undefined : turn }),
        ...range,
        x: place(x),
        y: place(y),
        id: newId(),
        type: str(part['type']) ?? '',
        layer: e.layer,
      },
    ];
  });
  return parts.length === 0
    ? nothing
    : {
        ids: parts.map(({ id }) => id),
        lost: e.label !== undefined || e.visibleWhen !== undefined,
        command: (now) => ({
          ...now,
          elements: now.elements.flatMap((one) =>
            one.id === instance
              ? parts
              : childrenOf(one).includes(instance)
                ? [
                    {
                      ...one,
                      children: childrenOf(one).flatMap((c) => (c === instance ? parts.map(({ id }) => id) : [c])),
                    },
                  ]
                : [one],
          ),
        }),
      };
}

/** Takes a definition out of the plan; one that is used stays. */
export const forget =
  (symbol: string): Command =>
  (document) =>
    usesOf(document, symbol) > 0
      ? document
      : { ...document, smartSymbols: symbolsOf(document).filter(({ id }) => id !== symbol) };

export const usesOf = (document: PlanDocument, symbol: string) =>
  document.elements.filter((e) => e.type === 'smartSymbolInstance' && e.definition === symbol).length;

export interface Known {
  readonly id: string;
  readonly type: string;
}

const fits = (slot: Slot, device: Known) =>
  slot.kind === 'device' && (slot.types === undefined || slot.types.length === 0 || slot.types.includes(device.type));

/**
 * The slots that a device answers, with what is linked to it. Only where one thing fits: a slot for which there are two, and
 * a device for which there are two slots, are left to be asked. What is linked goes only into slots that name a type.
 */
export function answersFrom(symbol: SmartSymbol, device: Known, linked: readonly Known[]): Answers {
  const slots = symbol.parameters.filter(({ kind }) => kind === 'device');
  const typed = slots.filter((slot) => (slot.types ?? []).length > 0);
  const own = typed.filter((slot) => fits(slot, device));
  const open = own.length > 0 ? own : slots.filter((slot) => fits(slot, device));
  const [first] = open;
  const answers: Record<string, string> = first !== undefined && open.length === 1 ? { [first.name]: device.id } : {};
  const others = [...new Map(linked.filter(({ id }) => id !== device.id).map((one) => [one.id, one])).values()];
  const left = typed.filter(({ name }) => answers[name] === undefined && !open.some((slot) => slot.name === name));
  for (const slot of left) {
    const fitting = others.filter((one) => fits(slot, one));
    const [only] = fitting;
    if (only !== undefined && fitting.length === 1 && left.filter((other) => fits(other, only)).length === 1) {
      answers[slot.name] = only.id;
    }
  }
  return answers;
}
