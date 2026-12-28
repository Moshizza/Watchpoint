import { num, str } from '@watchpoint/operation/synoptics';
import { each } from './commands.ts';
import { sameContent, type PlanElement } from './document.ts';
import type { NewElement } from './drawing.ts';
import type { Command } from './history.ts';

interface Of<Kind extends string> {
  readonly kind: Kind;
  /** The member of the element. */
  readonly key: string;
}
/** One property that is set in the panel. `usual`: what the viewer takes when it is not written. */
export type Field =
  | (Of<'number'> & {
      readonly min: number;
      readonly max: number;
      /** `undefined`: nothing, and it may be empty. */
      readonly usual: number | undefined;
      /** People say it in per cent. */
      readonly percent?: boolean;
    })
  | (Of<'choice'> & { readonly choices: readonly string[]; readonly usual: string })
  | (Of<'check'> & { readonly usual: boolean })
  | (Of<'colour'> & { readonly usual: undefined })
  | (Of<'location'> & { readonly usual: undefined })
  | (Of<'words'> & { readonly usual: undefined });

const largest = 100_000;
const range: readonly Field[] = [
  { kind: 'number', key: 'minZoom', min: 0, max: 1_000, usual: undefined, percent: true },
  { kind: 'number', key: 'maxZoom', min: 0, max: 1_000, usual: undefined, percent: true },
];
const name: Field = { kind: 'words', key: 'label', usual: undefined };
const colour = (key: string): Field => ({ kind: 'colour', key, usual: undefined });

/** What can be set of an element, in the order it is shown. Text, target, picture and widget are asked in their dialog. */
export function fieldsOf(e: PlanElement): readonly Field[] {
  switch (e.type) {
    case 'device':
      return [
        name,
        { kind: 'check', key: 'showLabel', usual: true },
        { kind: 'choice', key: 'onClick', choices: ['panel', 'page', 'video'], usual: 'panel' },
        ...range,
      ];
    case 'zone':
      return [
        name,
        { kind: 'location', key: 'location', usual: undefined },
        { kind: 'choice', key: 'onClick', choices: ['navigate', 'panel'], usual: 'navigate' },
        { kind: 'number', key: 'opacity', min: 0, max: 1, usual: 0.2, percent: true },
        ...range,
      ];
    case 'cameraCone':
      return [
        { kind: 'number', key: 'azimuth', min: -360, max: 360, usual: undefined },
        { kind: 'number', key: 'fov', min: 1, max: 360, usual: undefined },
        ...range,
      ];
    case 'shape':
      return [
        colour('stroke'),
        { kind: 'number', key: 'strokeWidth', min: 0.1, max: largest, usual: 1 },
        // A line has nothing to fill.
        ...(['line', 'polyline', 'arrow'].includes(str(e['shape' as keyof PlanElement]) ?? '') ? [] : [colour('fill')]),
        ...range,
      ];
    case 'text':
      return [
        { kind: 'number', key: 'fontSize', min: 1, max: largest, usual: 16 },
        { kind: 'choice', key: 'weight', choices: ['normal', 'bold'], usual: 'normal' },
        { kind: 'choice', key: 'align', choices: ['start', 'center', 'end'], usual: 'start' },
        colour('colour'),
        ...range,
      ];
    case 'icon':
      return [colour('colour'), ...range];
    default:
      return e.type === 'image' ? range : [name, ...range];
  }
}

/** What all of these elements have. What they are called is each one's own. */
export function commonFields(elements: readonly PlanElement[]): readonly Field[] {
  const [first, ...others] = elements;
  if (first === undefined) {
    return [];
  }
  const lists = others.map(fieldsOf);
  return fieldsOf(first).filter(
    (field) =>
      (field.kind !== 'words' || others.length === 0) &&
      lists.every((list) => list.some((other) => sameContent(other, field))),
  );
}

export type Shared = { readonly mixed: true } | { readonly mixed: false; readonly value: unknown };

/** The value the elements share, what is not written being the usual one. */
export function valueOf(elements: readonly PlanElement[], field: Field | undefined): Shared {
  const values = elements.map((e) => {
    const value = field === undefined ? undefined : (e as Readonly<Record<string, unknown>>)[field.key];
    return value ?? field?.usual;
  });
  return values.every((value) => sameContent(value, values[0])) ? { mixed: false, value: values[0] } : { mixed: true };
}

/** Sets a property of several elements; `undefined` takes it off, and so does the usual value. */
export const setField =
  (ids: readonly string[], field: Field | undefined, value: unknown): Command =>
  (document) => {
    if (field === undefined) {
      return document;
    }
    const written = sameContent(value, field.usual) ? undefined : value;
    let changed = false;
    const after = each(ids, (e) => {
      const next = new Map<string, unknown>(Object.entries(e));
      if (sameContent(next.get(field.key), written)) {
        return e;
      }
      changed = true;
      if (written === undefined) {
        next.delete(field.key);
      } else {
        next.set(field.key, written);
      }
      return Object.fromEntries(next) as unknown as PlanElement;
    })(document);
    return changed ? after : document;
  };

/** Which members of a widget belong to each kind of it. */
const held: Readonly<Record<string, readonly string[]>> = {
  alarmList: ['filter'],
  eventList: ['filter'],
  videoTile: ['device'],
  stateCounters: ['location'],
  chart: ['series'],
  text: ['text'],
  image: ['file'],
  webPage: ['url'],
};

/** An element as it left its dialog, in the place of the one before. */
export const replaceElement = (id: string, to: NewElement): Command =>
  each([id], (e) => {
    const next = new Map<string, unknown>([...Object.entries(e), ...Object.entries(to)]);
    if (e.type === 'widget') {
      const keep = held[str(next.get('widget')) ?? ''] ?? [];
      Object.values(held)
        .flat()
        .filter((key) => !keep.includes(key))
        .forEach((key) => next.delete(key));
    }
    // A member that was taken off is not written.
    [...next].filter(([, value]) => value === undefined).forEach(([key]) => next.delete(key));
    return { ...Object.fromEntries(next), id: e.id, layer: e.layer } as PlanElement;
  });

/** Whether an element is changed in the dialog that made it. A chart and a video tile have none yet. */
export const hasDialog = (e: PlanElement) =>
  ['text', 'link', 'image'].includes(e.type) ||
  (e.type === 'widget' && !['chart', 'videoTile', 'image'].includes(str(e['widget' as keyof PlanElement]) ?? ''));

/** A number as it is shown: without the noise of a factor. */
export const shownNumber = (value: unknown, percent: boolean | undefined) =>
  value === undefined || value === null
    ? ''
    : String(Math.round(num(value, 0) * (percent === true ? 10_000 : 100)) / 100);
