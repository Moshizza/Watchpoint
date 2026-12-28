import { drawList, readPlan } from '@watchpoint/operation/synoptics';
import { describe, expect, it } from 'vitest';
import { planContent } from '../test-support/plans.tsx';
import { group } from './arrange.ts';
import { openDocument, type PlanDocument } from './document.ts';
import { redo, run, startModel, undo } from './history.ts';
import { boxesOf } from './picking.ts';
import {
  answersFrom,
  candidatesOf,
  contentOf,
  definitionOf,
  forget,
  freeSlotName,
  missingSlots,
  putInstance,
  replaceBy,
  symbolsOf,
  takeApart,
  wrongName,
  type Known,
  type SmartSymbol,
} from './smartSymbols.ts';

const documentOf = (elements: object[], more: object = {}): PlanDocument => {
  const document = openDocument({ ...planContent('p', elements), ...more });
  if (document === undefined) {
    throw new Error('not a plan');
  }
  return document;
};
let next = 0;
const newId = () => `n${String((next += 1))}`;

/**
 * What is seen of a plan: every part with its place and shapes, in the order it is drawn. Of a value its frame only: that has
 * a line of one unit and letters of a least size, however large it is.
 */
const seen = (document: PlanDocument) =>
  drawList(readPlan(document) ?? expect.fail(), {
    culture: 'en',
    words: { deleted: '', unavailable: '', broken: '' },
  }).map(({ type, placement, shapes, device, value }) => {
    const { x, y, rotation, scale } = placement;
    const size = (n: number) => Math.round(n * scale * 100) / 100;
    return {
      type,
      device,
      property: value?.property,
      at: [Math.round(x), Math.round(y), Math.round(rotation)],
      shapes: JSON.stringify(
        shapes.map((shape) =>
          type === 'value' && shape.draw === 'rect' ? [shape.w, shape.h] : type === 'value' ? [] : shape,
        ),
        (key, v: unknown) => (typeof v === 'number' && key !== 'opacity' ? size(v) : v),
      ),
    };
  });

const door = [
  { type: 'shape', shape: 'rect', x: 100, y: 100, w: 80, h: 40, stroke: '#112233' },
  { type: 'device', device: 'd-door', x: 120, y: 120, size: 24 },
  { type: 'value', device: 'd-door', property: 'door.state', x: 140, y: 110, w: 30, h: 12 },
  { type: 'text', text: { en: 'Main door' }, x: 100, y: 145, w: 80, fontSize: 12 },
];
const ids = ['e0', 'e1', 'e2', 'e3'];

function made(document: PlanDocument, chosen: readonly string[]) {
  const content = contentOf(document, chosen);
  const candidates = candidatesOf(content.parts);
  const slots = candidates.map((candidate, i) => ({
    candidate,
    slot: { name: `s${String(i)}`, kind: candidate.kind },
  }));
  const symbol = definitionOf('sym', { en: 'Door' }, content, slots);
  const answers = Object.fromEntries(slots.map(({ candidate, slot }) => [slot.name, candidate.value]));
  return { content, symbol, answers, command: replaceBy(chosen, 'i', 'sym', answers, content.at, symbol) };
}

describe('smart symbols', () => {
  it('SYN-U-091 a selection becomes a symbol and one instance of it, which looks the same, in one step', () => {
    const document = documentOf([
      { type: 'icon', icon: 'flame', x: 5, y: 5 },
      ...door,
      { type: 'icon', icon: 'x', x: 9, y: 9 },
    ]);
    const chosen = ['e1', 'e2', 'e3', 'e4'];
    const { symbol, command, content } = made(document, chosen);
    expect(content.losses).toEqual([]);
    // One slot for one device, however often it is used.
    expect(symbol.parameters).toEqual([
      { name: 's0', kind: 'device' },
      { name: 's1', kind: 'text' },
    ]);
    expect(symbol.elements.map((e) => e['device'] ?? e['text'])).toEqual([undefined, '$s0', '$s0', '$s1']);
    expect(JSON.stringify(symbol)).not.toContain('d-door');
    const model = run(startModel(document), 'smart', command, { select: ['i'] });
    expect(model.document.elements.map((e) => e.id)).toEqual(['e0', 'i', 'e5']);
    expect(symbolsOf(model.document)).toEqual([symbol]);
    expect(seen(model.document)).toEqual(seen(document));
    expect(undo(model).document).toEqual(document);
    expect(redo(undo(model)).document).toEqual(model.document);
  });

  it('SYN-U-091 a turned and enlarged group looks the same as a symbol, and when it is taken apart again', () => {
    const flat = documentOf(door);
    const grouped = group(ids, 'g', boxesOf(flat))(flat);
    const document = {
      ...grouped,
      elements: grouped.elements.map((e) => (e.id === 'g' ? { ...e, rotation: 30, scale: 2 } : e)),
    };
    const { symbol, command, content } = made(document, ['g']);
    expect(content.losses).toEqual([]);
    const after = command(document);
    expect(after.elements).toHaveLength(1);
    expect(seen(after)).toEqual(seen(document));
    const larger = {
      ...after,
      elements: after.elements.map((e) => ({ ...e, scale: 1.5, rotation: 45, minZoom: 0.5 })),
    };
    const apart = takeApart(larger, 'i', symbol, newId);
    const back = apart.command(larger);
    expect(apart.lost).toBe(false);
    expect(back.elements.map((e) => e.type)).toEqual(['shape', 'device', 'value', 'text']);
    expect(back.elements.every((e) => e.minZoom === 0.5 && e.layer === 'l')).toBe(true);
    expect(seen(back)).toEqual(seen(larger));
  });

  it('SYN-U-091 says what a symbol cannot hold, and nothing locked is replaced', () => {
    const document = documentOf([
      {
        type: 'zone',
        points: [
          [0, 0],
          [9, 0],
          [9, 9],
        ],
        x: 0,
        y: 0,
      },
      {
        type: 'device',
        device: 'd',
        x: 1,
        y: 1,
        showLabel: false,
        onClick: 'panel',
        appearance: [{ when: 'x', set: {} }],
      },
      { type: 'text', text: { en: 'T' }, x: 1, y: 1, weight: 'bold', align: 'start' },
    ]);
    expect(contentOf(document, ['e0', 'e1', 'e2']).losses).toEqual([
      { type: 'zone', field: undefined },
      { type: 'device', field: 'showLabel' },
      { type: 'device', field: 'appearance' },
      { type: 'text', field: 'weight' },
    ]);
    const locked = documentOf([door[0] ?? {}, { ...door[1], locked: true }]);
    expect(made(locked, ['e0', 'e1']).command(locked)).toBe(locked);
  });

  it('SYN-U-092 names of slots are proposed free and checked', () => {
    expect(freeSlotName('generic.door', new Set())).toBe('door');
    expect(freeSlotName('generic.door', new Set(['door', 'door2']))).toBe('door3');
    expect(freeSlotName('باب', new Set())).toBe('slot');
    expect(wrongName('front door', ['front door'])).toBe('form');
    expect(wrongName('Door', ['Door', 'door'])).toBe('twice');
    expect(wrongName('door', ['door', 'reader'])).toBeUndefined();
    const symbol = {
      id: 's',
      name: {},
      elements: [],
      parameters: [
        { name: 'a', kind: 'device' },
        { name: 'b', kind: 'text' },
      ],
    } as const;
    expect(missingSlots(symbol, { b: { en: '  ' } }).map((s) => s.name)).toEqual(['a', 'b']);
    expect(missingSlots(symbol, { a: 'd', b: { en: 'x' } })).toEqual([]);
  });

  it('SYN-U-093 a device fills the slots with what is linked to it, where only one thing fits', () => {
    const symbol = (types: (string | undefined)[]): SmartSymbol => ({
      id: 's',
      name: {},
      elements: [],
      parameters: types.map((type, i) => ({
        name: `s${String(i)}`,
        kind: 'device',
        ...(type === undefined ? {} : { types: [type] }),
      })),
    });
    const [d, r, c, c2] = [
      ['d', 'door'],
      ['r', 'reader'],
      ['c', 'camera'],
      ['c2', 'camera'],
    ].map(([id = '', type = '']) => ({ id, type })) as [Known, Known, Known, Known];
    expect(answersFrom(symbol(['door', 'reader', 'camera']), d, [r, c, c])).toEqual({ s0: 'd', s1: 'r', s2: 'c' });
    // Two cameras: nobody guesses.
    expect(answersFrom(symbol(['door', 'reader', 'camera']), d, [r, c, c2])).toEqual({ s0: 'd', s1: 'r' });
    // Two places for the one device, and for the one reader.
    expect(answersFrom(symbol(['door', 'door', 'reader', 'reader']), d, [r])).toEqual({});
    // A slot for anything takes what was dropped, never what is linked.
    expect(answersFrom(symbol([undefined]), d, [r])).toEqual({ s0: 'd' });
    expect(answersFrom(symbol(['door', undefined]), d, [r])).toEqual({ s0: 'd' });
  });

  it('SYN-U-094 an instance is put over everything, its definition once, which stays while it is used', () => {
    const { symbol } = made(documentOf(door), ids);
    const document = documentOf(door);
    const once = putInstance('a', 'sym', { s0: 'x' }, { x: 10, y: 20 }, symbol)(document);
    const twice = putInstance('b', 'sym', { s0: 'y' }, { x: 30, y: 20 }, symbol)(once);
    expect(twice.elements.slice(-2).map((e) => [e.id, e.x, e.y])).toEqual([
      ['a', 10, 20],
      ['b', 30, 20],
    ]);
    expect(symbolsOf(twice)).toHaveLength(1);
    expect(forget('sym')(twice)).toBe(twice);
    expect(symbolsOf(forget('sym')(putInstanceNone(document, symbol)))).toEqual([]);
  });
});

const putInstanceNone = (document: PlanDocument, symbol: SmartSymbol) => ({ ...document, smartSymbols: [symbol] });
