import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import { readPlan } from './document.ts';
import { drawList, type DrawOptions } from './drawList.ts';
import { looksOf } from './looks.ts';
import { migrate } from './migrations.ts';

const vectors = join(import.meta.dirname, '../../../../../../tests/vectors/synoptics');
const options: DrawOptions = { culture: 'fr-FR', words: { deleted: 'gone', unavailable: 'later', broken: 'broken' } };

const plan = (elements: object[], more: object = {}) => {
  const read = readPlan({
    schemaVersion: 1,
    id: 'p',
    kind: 'plan',
    name: { en: 'Plan' },
    canvas: { width: 100, height: 100 },
    layers: [
      { id: 'back', name: { en: 'Back' } },
      { id: 'front', name: { en: 'Front' }, minZoom: 0.5 },
    ],
    elements,
    ...more,
  });
  if (read === undefined) {
    throw new Error('not a plan');
  }
  return read;
};
const element = (id: string, type: string, fields: object = {}, layer = 'back') => ({ id, type, layer, ...fields });

describe('synoptic documents', () => {
  it.each(readdirSync(vectors))('SYN-U-026 migrates the shared fixtures of %s as the server does', (version) => {
    for (const file of readdirSync(join(vectors, version))) {
      const { input, expected } = JSON.parse(readFileSync(join(vectors, version, file), 'utf8')) as {
        input: Record<string, unknown>;
        expected: unknown;
      };
      expect(migrate(input)).toEqual(expected);
    }
  });

  it('SYN-U-026 runs the steps in order on a copy and refuses a newer version', () => {
    const original = { schemaVersion: 1, names: [] as string[] };
    const step = (name: string) => (d: Record<string, unknown>) => {
      (d['names'] as string[]).push(name);
    };
    expect(migrate(original, [step('a'), step('b')])).toEqual({ schemaVersion: 3, names: ['a', 'b'] });
    expect(original.names).toEqual([]);
    expect(migrate({ schemaVersion: 2 }, [])).toBeUndefined();
    expect(readPlan({ schemaVersion: 2, canvas: {} })).toBeUndefined();
  });

  it('SYN-U-027 draws every element type of the schema', () => {
    const schema = JSON.parse(readFileSync(join(vectors, '../../../schemas/synoptic.schema.json'), 'utf8')) as {
      $defs: Record<string, unknown>;
    };
    const types = Object.keys(schema.$defs)
      .filter((k) => k.startsWith('element-'))
      .map((k) => k.slice('element-'.length));
    const fields: Record<string, object> = {
      device: { device: 'd' },
      zone: {
        points: [
          [0, 0],
          [1, 0],
          [1, 1],
        ],
      },
      image: { file: 'f' },
      group: { children: ['shape'] },
      smartSymbolInstance: { definition: 's', parameters: { door: 'd2' } },
    };
    const broken = vi.fn();
    const items = drawList(
      plan(
        types.map((t) => element(t, t, fields[t])),
        { smartSymbols: [{ id: 's', elements: [{ type: 'device', device: '$door', x: 1, y: 2 }] }] },
      ),
      options,
      broken,
    );

    expect(broken).not.toHaveBeenCalled();
    // The group draws its child in its place.
    expect(items.map((i) => i.type).sort()).toEqual(
      types
        .filter((t) => t !== 'group')
        .map((t) => (t === 'smartSymbolInstance' ? 'device' : t))
        .sort(),
    );
    expect(items.every((i) => i.shapes.length > 0)).toBe(true);
    expect(items.find((i) => i.id === 'smartSymbolInstance/0')?.device).toBe('d2');
  });

  it('SYN-U-028 draws a placeholder for a broken element, reports it and draws the rest', () => {
    const broken = vi.fn();
    const items = drawList(
      plan([element('a', 'device'), element('b', 'nonsense'), element('c', 'device', { device: 'd' })]),
      options,
      broken,
    );
    expect(broken.mock.calls.map((c) => c[0] as string)).toEqual(['a', 'b']);
    expect(items.map((i) => i.shapes[0]?.draw)).toEqual(['rect', 'rect', 'symbol']);
    expect(items.map((i) => i.label)).toEqual(['broken', 'broken', '']);
  });

  it('SYN-U-034 draws a deleted target grey and dashed with its reason; what the server removed is simply not there', () => {
    const [item] = drawList(plan([element('gone', 'missing', { x: 5, y: 6 })]), options);
    expect(item?.shapes[0]).toMatchObject({ draw: 'rect', dashed: true });
    expect(item?.label).toBe('gone');
  });

  it('SYN-U-147 orders by layer, hides hidden layers and narrows the zoom range', () => {
    const items = drawList(plan([element('f', 'text', { maxZoom: 2 }, 'front'), element('b', 'text')], {}), options);
    expect(items.map((i) => [i.id, i.minZoom, i.maxZoom])).toEqual([
      ['b', 0, Infinity],
      ['f', 0.5, 2],
    ]);
    const hidden = plan([element('h', 'text', {}, 'x')], { layers: [{ id: 'x', name: {}, visible: false }] });
    expect(drawList(hidden, options)).toEqual([]);
  });

  it('SYN-U-149 hides a child whose own layer is hidden, whatever its group is on', () => {
    const items = drawList(
      plan([element('g', 'group', { children: ['t', 'u'] }), element('t', 'text', {}, 'x'), element('u', 'text')], {
        layers: [
          { id: 'back', name: {} },
          { id: 'x', name: {}, visible: false },
        ],
      }),
      options,
    );
    expect(items.map((i) => i.id)).toEqual(['u']);
  });

  it('SYN-U-150 reports groups that hold each other and draws a placeholder for them', () => {
    const broken = vi.fn();
    const items = drawList(
      plan([
        element('a', 'group', { children: ['b'] }),
        element('b', 'group', { children: ['a'] }),
        element('t', 'text'),
      ]),
      options,
      broken,
    );
    expect(broken.mock.calls.map((c) => c[0] as string)).toEqual(['a']);
    expect(items.map((i) => [i.id, i.label])).toEqual([
      ['t', ''],
      ['a', 'broken'],
    ]);
  });

  it('SYN-U-277 leaves out what a group or smart symbol around it hides, by the same answer as for one element', () => {
    const shown = (elements: object[], more: object = {}, hidden = false) =>
      drawList(plan(elements, more), { ...options, leaveOutHidden: !hidden }).map((i) => i.id);
    const hides = { state: ['alarm'] };
    const conditions = [
      hides,
      { state: ['unknown'] },
      { property: 'door.position', equals: 'open' },
      { expression: 'device.overall == "alarm"' },
      { expression: 'not (' },
    ];
    const answers = conditions.map((visibleWhen) => {
      const alone = drawList(plan([element('t', 'text', { text: { en: 'A' }, visibleWhen })]), options);
      const looks = looksOf(alone, {
        devices: new Map(),
        counts: new Map(),
        connected: true,
        culture: 'en',
        counted: () => '',
      });
      const inGroup = shown([element('t', 'text'), element('g', 'group', { children: ['t'], visibleWhen })]);
      expect(inGroup.length === 1, JSON.stringify(visibleWhen)).toBe(looks.get('t')?.visible);
      return inGroup.length === 1;
    });
    // Hidden only when it is certain.
    expect(answers).toEqual([false, true, true, true, true]);

    // Any group around it, however deep; what is beside it stays.
    const nested = [
      element('t', 'text'),
      element('inner', 'group', { children: ['t'], visibleWhen: { state: ['unknown'] } }),
      element('outer', 'group', { children: ['inner'], visibleWhen: hides }),
      element('other', 'text'),
    ];
    expect(shown(nested)).toEqual(['other']);
    const symbols = { smartSymbols: [{ id: 's', name: { en: 'S' }, elements: [element('a', 'text')] }] };
    const instance = (more: object) => [element('i', 'smartSymbolInstance', { definition: 's', ...more })];
    expect(shown(instance({}), symbols)).toEqual(['i/0']);
    expect(shown(instance({ visibleWhen: hides }), symbols)).toEqual([]);
    // The editor shows everything.
    expect(shown(nested, {}, true)).toEqual(['t', 'other']);
    expect(shown(instance({ visibleWhen: hides }), symbols, true)).toEqual(['i/0']);
  });

  it('SYN-U-381 draws the smart symbols of the site, those of the plan before them, and leaves out a part without an answer', () => {
    const icon = (name: string) => ({ type: 'icon', icon: name });
    const reader = { type: 'device', device: '$reader', x: 5, y: 0 };
    const shown = (more: object, parameters: object = { reader: 'd2' }) => {
      const broken = vi.fn();
      const items = drawList(
        plan([element('i', 'smartSymbolInstance', { definition: 's', parameters })], more),
        options,
        broken,
      );
      return {
        items: items.map((i) => [i.id, i.type, i.device]),
        broken: broken.mock.calls.length,
        labels: items.map((i) => i.label),
      };
    };
    const site = { librarySymbols: [{ id: 's', elements: [icon('lock'), reader] }] };
    expect(shown(site).items).toEqual([
      ['i/0', 'icon', undefined],
      ['i/1', 'device', 'd2'],
    ]);
    const both = { ...site, smartSymbols: [{ id: 's', elements: [reader] }] };
    expect(shown(both).items).toEqual([['i/0', 'device', 'd2']]);
    expect(shown(site, {}).items).toEqual([['i/0', 'icon', undefined]]);
    // Deleted: no empty box, it says that something is missing.
    const gone = shown({});
    expect(gone.items).toEqual([['i', 'broken', undefined]]);
    expect(gone.broken).toBe(1);
    expect(gone.labels).toEqual([options.words.broken]);
  });

  it('SYN-U-148 places the children of a group inside it, and ends at a cycle', () => {
    const items = drawList(
      plan([
        element('g', 'group', { x: 10, y: 10, rotation: 90, scale: 2, children: ['t', 'g'] }),
        element('t', 'text', { x: 5, y: 0, text: { fr: 'Bonjour', en: 'Hello' } }),
      ]),
      options,
    );
    expect(items).toHaveLength(1);
    expect(items[0]?.placement.x).toBeCloseTo(10);
    expect(items[0]?.placement.y).toBeCloseTo(20);
    expect(items[0]?.label).toBe('Bonjour');
  });
});
