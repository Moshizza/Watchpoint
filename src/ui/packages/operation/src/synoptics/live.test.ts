import { describe, expect, it } from 'vitest';
import { lookOf, type Known } from './appearance.ts';
import { readPlan } from './document.ts';
import { toView } from '@watchpoint/live';
import type { DeviceState } from '@watchpoint/model';
import { drawList, type DrawItem } from './drawList.ts';
import { looksOf } from './looks.ts';
import { boundsOf, maxDevices, place, seenIn, wantedIn } from './visible.ts';

const known = (state: Known['state'], properties: Record<string, string | number> = {}): Known => ({
  state,
  property: (path) => properties[path],
});
const never = () => false;

const items = (elements: object[]) => {
  const plan = readPlan({
    schemaVersion: 1,
    canvas: { width: 1000, height: 1000 },
    layers: [{ id: 'l', name: {} }],
    elements: elements.map((e, i) => ({ id: `e${String(i)}`, layer: 'l', ...e })),
  });
  if (plan === undefined) {
    throw new Error('not a plan');
  }
  return drawList(plan, { culture: 'en', words: { deleted: '', unavailable: '', broken: '' } });
};

describe('appearance rules', () => {
  const appearance = [
    { when: { state: ['alarm'] }, fill: 'state', blink: true },
    { when: { property: 'door.position', in: ['open'] }, icon: 'door-open', fill: '#111111' },
    { when: { property: 'temp.value', gt: 30 }, badge: 'hot' },
    { when: { property: 'temp.value', lt: 5 }, badge: 'cold' },
    { when: { property: 'door.position', equals: 'forced' }, stroke: '#222222' },
  ];

  it('SYN-U-029 takes for each channel the first rule that holds, by state, property or expression', () => {
    const look = lookOf(
      { appearance, visibleWhen: undefined },
      known('alarm', { 'door.position': 'open', 'temp.value': 31 }),
      never,
    );
    expect(look).toMatchObject({
      fill: 'state',
      blink: true,
      icon: 'door-open',
      badge: 'hot',
      stroke: undefined,
      visible: true,
    });
    expect(
      lookOf(
        { appearance, visibleWhen: undefined },
        known('normal', { 'temp.value': 2, 'door.position': 'forced' }),
        never,
      ),
    ).toMatchObject({
      badge: 'cold',
      stroke: '#222222',
      blink: false,
    });
    const rules = { appearance: [{ when: { expression: 'x' }, badge: 'b' }], visibleWhen: undefined };
    expect(lookOf(rules, known('normal'), () => true).badge).toBe('b');
    expect(lookOf({ appearance: undefined, visibleWhen: undefined }, undefined, never)).toMatchObject({
      visible: true,
      blink: false,
    });
  });

  it('SYN-U-029 hides only what is certainly hidden: an unknown value shows the element', () => {
    const rules = { appearance: undefined, visibleWhen: { property: 'door.position', equals: 'open' } };
    expect(lookOf(rules, known('normal', { 'door.position': 'closed' }), never).visible).toBe(false);
    expect(lookOf(rules, undefined, never).visible).toBe(true);
    expect(lookOf(rules, known('unknown'), never).visible).toBe(true);
    // Nothing known is the state "unknown", never "normal".
    const state = {
      appearance: [
        { when: { state: ['normal'] }, fill: '#00ff00' },
        { when: { state: ['unknown'] }, fill: '#999999' },
      ],
      visibleWhen: undefined,
    };
    expect(lookOf(state, undefined, never).fill).toBe('#999999');
  });

  it('SYN-U-030 passes over a rule that is wrong, flags it and does not throw', () => {
    const rules = {
      appearance: [
        { when: { expression: 'bad' }, fill: '#000000' },
        { when: { state: ['alarm'] }, fill: 'state' },
      ],
      visibleWhen: undefined,
    };
    const look = lookOf(rules, known('alarm'), () => {
      throw new Error('bad');
    });
    expect(look).toMatchObject({ fill: 'state', failed: true, visible: true });
  });
});

describe('what is in view', () => {
  const view = { left: 0, top: 0, right: 100, bottom: 100 };

  it('SYN-U-035 takes what touches the screen with a margin, also turned and scaled', () => {
    const placed = place(
      items([
        { type: 'device', device: 'in', x: 50, y: 50 },
        { type: 'device', device: 'margin', x: 124, y: 50 },
        { type: 'device', device: 'out', x: 140, y: 50 },
        { type: 'shape', shape: 'rect', x: 200, y: 0, w: 10, h: 150, rotation: 90 },
      ]),
    );
    expect(seenIn(placed, view, 1, 0.25).devices).toEqual(['in', 'margin']);
    const turned = boundsOf(
      items([{ type: 'shape', shape: 'rect', x: 200, y: 0, w: 10, h: 150, rotation: 90 }])[0] as DrawItem,
    );
    expect([Math.round(turned.left), Math.round(turned.right), Math.round(turned.bottom)]).toEqual([50, 200, 10]);
  });

  it('SYN-U-031 leaves devices out below the level of symbols and items outside their zoom range', () => {
    const placed = place(
      items([
        { type: 'device', device: 'd', x: 1, y: 1, maxZoom: 2 },
        {
          type: 'zone',
          location: 'loc',
          points: [
            [0, 0],
            [9, 0],
            [9, 9],
          ],
        },
      ]),
    );
    expect(seenIn(placed, view, 0.2, 0.25)).toEqual({ devices: [], locations: ['loc'] });
    expect(seenIn(placed, view, 1, 0.25).devices).toEqual(['d']);
    expect(seenIn(placed, view, 3, 0.25).devices).toEqual([]);
  });

  it('SYN-U-166 follows every device of a plan that has at most 2,000, wherever the screen is', () => {
    const placed = place(
      items([
        { type: 'device', device: 'here', x: 1, y: 1 },
        { type: 'device', device: 'far', x: 900, y: 900, minZoom: 5 },
        {
          type: 'zone',
          location: 'loc',
          points: [
            [800, 800],
            [900, 800],
            [900, 900],
          ],
        },
      ]),
    );
    expect(wantedIn(placed, view, 0.1, 0.25)).toEqual({ devices: ['here', 'far'], locations: ['loc'], tooMany: false });

    const many = Array.from({ length: maxDevices }, (_, i) => ({
      type: 'device',
      device: `d${String(i)}`,
      x: 5000,
      y: 5000,
    }));
    const big = place(items([{ type: 'device', device: 'here', x: 1, y: 1 }, ...many]));
    expect(wantedIn(big, view, 1, 0.25)).toEqual({ devices: ['here'], locations: [], tooMany: false });
  });

  it('SYN-U-037 follows no device when more than 2,000 are in view, only zones', () => {
    const many = Array.from({ length: maxDevices + 1 }, (_, i) => ({
      type: 'device',
      device: `d${String(i)}`,
      x: 1,
      y: 1,
    }));
    const wanted = wantedIn(
      place(
        items([
          ...many,
          {
            type: 'zone',
            location: 'loc',
            points: [
              [0, 0],
              [9, 0],
              [9, 9],
            ],
          },
        ]),
      ),
      view,
      1,
      0.25,
    );
    expect(wanted).toEqual({ devices: [], locations: ['loc'], tooMany: true });
  });
});

describe('what is not current', () => {
  const state = (over: object) =>
    toView({
      id: 'd',
      displayName: 'D',
      typeId: 't',
      overall: 'normal',
      serverUnavailable: false,
      health: { connectivity: 'online' },
      properties: { 'a.b': { value: { k: 'int', v: 5 }, quality: 'good' } },
      ...over,
    } as unknown as DeviceState);

  it('SYN-U-164 never shows a stale device as calm, nor its last value', () => {
    const drawn = items([
      { type: 'device', device: 'd' },
      { type: 'value', device: 'd', property: 'a.b' },
    ]);
    const looks = (over: object) =>
      looksOf(drawn, {
        devices: new Map([['d', state(over)]]),
        counts: new Map(),
        connected: true,
        culture: 'en',
        counted: () => '',
      });
    expect(looks({}).get('e1')).toMatchObject({ text: '5', noReading: false });

    const stale = looks({ serverUnavailable: true });
    expect(stale.get('e0')?.state).toBe('unknown');
    expect(stale.get('e1')).toMatchObject({ text: '—', noReading: true });
    expect(looks({ serverUnavailable: true, overall: 'alarm' }).get('e0')?.state).toBe('alarm');
  });

  it('SYN-U-361 gives a device the icon of the first rule that holds', () => {
    const appearance = [
      { when: { state: ['alarm'] }, icon: 'siren' },
      { when: { property: 'a.b', gt: 3 }, icon: 'flame' },
    ];
    const drawn = items([{ type: 'device', device: 'd', appearance }]);
    const icon = (over: object) =>
      looksOf(drawn, {
        devices: new Map([['d', state(over)]]),
        counts: new Map(),
        connected: true,
        culture: 'en',
        counted: () => '',
      }).get('e0')?.icon;
    expect(icon({ overall: 'alarm' })).toBe('siren');
    expect(icon({})).toBe('flame');
    expect(icon({ properties: {} })).toBeUndefined();
  });

  it.each(['gauge', 'bar'])('SYN-U-342 a %s says its reading and how far it is between its ends', (type) => {
    const thresholds = [
      { value: 8, colour: '#ff0000' },
      { value: 4, colour: '#ffaa00' },
    ];
    const reading = (value: object, more: object = {}, over: object = {}) =>
      looksOf(items([{ type, device: 'd', property: 'a.b', ...more }]), {
        devices: new Map([['d', state({ properties: { 'a.b': { value, quality: 'good' } }, ...over })]]),
        counts: new Map(),
        connected: true,
        culture: 'en',
        counted: () => '',
      }).get('e0');
    const int = (v: number) => ({ k: 'int', v });
    // Without ends it goes from 0 to 100.
    expect(reading(int(5))).toMatchObject({ text: '5', noReading: false, level: { part: 0.05, colour: undefined } });
    const range = { min: -10, max: 10, thresholds };
    expect(reading({ k: 'dec', v: '2.5' }, range)?.level).toEqual({ part: 0.625, colour: undefined });
    // The highest limit it has reached counts, in whatever order they are written.
    expect(reading(int(4), range)?.level?.colour).toBe('#ffaa00');
    expect(reading(int(9), range)?.level?.colour).toBe('#ff0000');
    // Beyond its ends it is full or empty, and the number is the true one.
    expect(reading(int(50), range)).toMatchObject({ text: '50', level: { part: 1 } });
    expect(reading(int(-50), range)).toMatchObject({ text: '-50', level: { part: 0 } });
    // No level is not a level of zero.
    expect(reading(int(5), range, { serverUnavailable: true })).toMatchObject({ text: '—', level: undefined });
    expect(reading({ k: 'str', v: 'open' }, range)).toMatchObject({ text: 'open', level: undefined });
    expect(reading(int(5), { min: 10, max: 10 })).toMatchObject({ text: '5', level: undefined });
  });
});

describe('counts of a zone', () => {
  it('SYN-U-182 a zone with something that is not seen does not look well, by its place or by its devices', () => {
    const points = [
      [0, 0],
      [9, 0],
      [9, 9],
    ];
    const drawn = items([
      { type: 'zone', location: 'loc', points },
      { type: 'zone', devices: ['seen', 'gone'], points },
    ]);
    const stateOf = (byState: Record<string, number>, overall: string) => {
      const looks = looksOf(drawn, {
        devices: new Map([['seen', toView({ overall, properties: {}, health: {} } as unknown as DeviceState)]]),
        counts: new Map([['loc', { kind: 'location', scopeId: 'loc', total: 2, byState }]]),
        connected: true,
        culture: 'en',
        counted: () => '',
      });
      return [looks.get('e0')?.state, looks.get('e1')?.state];
    };
    expect(stateOf({ normal: 1, unknown: 1 }, 'normal')).toEqual(['unknown', 'unknown']);
    expect(stateOf({ normalActive: 1, unknown: 1 }, 'normalActive')).toEqual(['unknown', 'unknown']);
    expect(stateOf({ warning: 1, unknown: 1 }, 'warning')).toEqual(['warning', 'warning']);
  });

  it('SYN-U-167 gives each count of a zone its word', () => {
    const drawn = items([
      {
        type: 'zone',
        location: 'loc',
        points: [
          [0, 0],
          [9, 0],
          [9, 9],
        ],
      },
    ]);
    const counts = { kind: 'location', scopeId: 'loc', total: 9, byState: { alarm: 3, fault: 1, normal: 5 } };
    const look = looksOf(drawn, {
      devices: new Map(),
      counts: new Map([['loc', counts]]),
      connected: true,
      culture: 'en',
      counted: (state, n) => `${String(n)} ${state}`,
    }).get('e0');
    expect(look).toMatchObject({ state: 'alarm', text: '3 alarm, 1 fault' });
  });
});
