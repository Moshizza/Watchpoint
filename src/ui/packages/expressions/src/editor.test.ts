import { initI18n } from '@watchpoint/i18n';
import { describe as group, expect, it } from 'vitest';
import { compile } from './compile.ts';
import { complete, describe, hover, type TFunction } from './editor.ts';
import { evaluate } from './evaluator.ts';
import { translateRegex, UnsupportedRegexError } from './regex.ts';
import type { DeviceTypeInfo, ExpressionEnvironment } from './types.ts';
import { fromWire, toWire, valueToJson } from './values.ts';

const door: DeviceTypeInfo = {
  id: 'ac.door',
  capabilities: ['doorPosition', 'lock'],
  properties: {
    'doorPosition.position': { valueType: 'enum', enumValues: ['closed', 'open', 'forced'] },
    'lock.locked': { valueType: 'boolean' },
  },
  attributes: {
    max: { valueType: 'decimal' },
    mode: { valueType: 'enum', enumValues: ['full', 'partial'] },
  },
};
const area: DeviceTypeInfo = {
  id: 'ac.area',
  capabilities: ['occupancy'],
  properties: { 'occupancy.count': { valueType: 'integer' } },
  attributes: {},
};
const env: ExpressionEnvironment = {
  deviceTypes: [door],
  refs: { zone: [area] },
  knownCalendars: ['workHours', 'weekend'],
};

const typesBundles: Record<string, object> = {
  en: {
    capabilities: {
      doorPosition: {
        name: 'Door',
        properties: { position: { name: 'Door position', values: { open: 'Open', closed: 'Closed' } } },
      },
      occupancy: { name: 'Occupancy', properties: { count: { name: 'People count' } } },
    },
    types: { 'ac.door': { name: 'Door' } },
  },
  fr: {
    capabilities: {
      doorPosition: {
        name: 'Porte',
        properties: { position: { name: 'Position de la porte', values: { open: 'Ouverte', closed: 'Fermée' } } },
      },
      occupancy: { name: 'Occupation', properties: { count: { name: 'Nombre de personnes' } } },
    },
    types: { 'ac.door': { name: 'Porte' } },
  },
  ar: {
    capabilities: {
      doorPosition: {
        name: 'الباب',
        properties: { position: { name: 'وضع الباب', values: { open: 'مفتوح', closed: 'مغلق' } } },
      },
      occupancy: { name: 'الإشغال', properties: { count: { name: 'عدد الأشخاص' } } },
    },
    types: { 'ac.door': { name: 'باب' } },
  },
};

async function translator(culture: 'en' | 'fr' | 'ar'): Promise<TFunction> {
  const i18n = await initI18n({ culture, fetchTypesBundle: (c: string) => Promise.resolve(typesBundles[c] ?? {}) });
  return (key, args) => i18n.t(key, args ?? {});
}

/** A translator without any text: every key is missing (production returns the key, development a marker). */
const keysOnly: TFunction = (key) => key;
const markers: TFunction = (key) => `⟦${key}⟧`;

const describeIn = (source: string, t: TFunction): string => {
  const result = compile(source, env, 'bool');
  if (result.expression === undefined) {
    throw new Error(result.diagnostics.map((d) => d.code).join());
  }
  return describe(result.expression, t);
};
const labels = (source: string, t: TFunction, offset = source.length): string[] =>
  complete(source, offset, env, t).map((c) => c.label);

group('evaluator and editor services', () => {
  it('EXP-U-052 evaluation, regex translation and wire conversion helpers', () => {
    const compiled = compile('[1, 2, 3][1] * 2 + size("abc")', env, 'any').expression;
    const context = { now: 0, siteTimeZone: 'UTC', getVariable: () => undefined, inSchedule: () => false };
    expect(compiled?.evaluate(context)).toEqual({ value: { k: 'int', v: 7n } });
    const overflow = compile('9223372036854775807 + 1', env, 'any').expression;
    expect(overflow && evaluate(overflow.ast, context).value).toEqual({ k: 'int', v: -9223372036854775808n });
    expect(translateRegex('(?i)^ab\\d$')).toEqual({ source: '^ab[\\p{Nd}](?=\\n?$)', flags: 'iv' });
    expect(() => translateRegex('(?<=a)b')).toThrow(UnsupportedRegexError);
    const decimal = fromWire({ k: 'dec', v: '-1.50' });
    expect(valueToJson(decimal)).toBe('{"k":"dec","v":"-1.50"}');
    expect(valueToJson(fromWire({ k: 'int', v: 9007199254740993n }))).toBe('{"k":"int","v":9007199254740993}');
    expect(toWire(fromWire({ k: 'dur', v: 'PT90S' }))).toEqual({ k: 'dur', v: 'PT1M30S' });
  });

  it('EXP-U-053 completion of members after a dot: capabilities, properties with translated labels and types', async () => {
    const t = await translator('en');
    const caps = complete('device.', 7, env, t);
    expect(caps.map((c) => c.label)).toEqual(
      expect.arrayContaining(['doorPosition', 'lock', 'name', 'health', 'quality']),
    );
    expect(caps.find((c) => c.label === 'doorPosition')).toMatchObject({
      kind: 'member',
      documentation: 'Door',
      replaceStart: 7,
      replaceLength: 0,
    });
    const props = complete('device.doorPosition.pos', 23, env, t);
    expect(props).toEqual([
      expect.objectContaining({
        label: 'position',
        kind: 'property',
        documentation: 'Door position',
        detail: 'text',
        replaceStart: 20,
        replaceLength: 3,
      }),
    ]);
    expect(labels('refs.', t)).toEqual(['zone']);
    expect(labels('refs.zone.occupancy.', t)).toEqual(['count']);
  });

  it('EXP-U-054 completion of enum values after a comparison and of calendars in inSchedule', async () => {
    const t = await translator('fr');
    const values = complete('device.doorPosition.position == ', 32, env, t);
    expect(values.map((v) => v.insertText)).toEqual(['"closed"', '"open"', '"forced"']);
    expect(values[1]).toMatchObject({ kind: 'enumValue', documentation: 'Ouverte', detail: 'Position de la porte' });
    expect(labels('device.doorPosition.position in ["open", ', t)).toEqual(['closed', 'open', 'forced']);
    expect(labels('inSchedule(', t)).toEqual(['workHours', 'weekend']);
    expect(labels('inSchedule("we', t)).toEqual(['weekend']);
  });

  it('EXP-U-063 completion and hover of attributes: keys with their types, the codes of an enum', async () => {
    const t = await translator('en');
    const source = 'device.attributes.';
    expect(complete(source, source.length, env, t).map((c) => [c.label, c.detail])).toEqual([
      ['max', 'number'],
      ['mode', 'text'],
    ]);
    expect(labels('device.attributes.mode == ', t)).toEqual(['full', 'partial']);
    expect(hover('device.attributes.max > 3', 20, env, t)).toMatchObject({
      title: 'max',
      type: 'number',
      description: 'attributes.max',
    });
  });

  it('EXP-U-055 completion at the start: roots, functions with signatures, keywords; filtered by prefix or label', async () => {
    const t = await translator('en');
    const all = complete('', 0, env, t);
    expect(all.map((c) => c.label)).toEqual(
      expect.arrayContaining(['device', 'now', 'event', 'refs', 'size', 'inSchedule', 'true', 'null']),
    );
    expect(all.find((c) => c.label === 'duration')).toMatchObject({
      kind: 'function',
      insertText: 'duration(',
      detail: 'duration("PT5M") → duration',
    });
    expect(labels('device.doorPosition.position == "open" && siz', t)).toEqual(['size']);
    // A French user types the label, not the identifier.
    const fr = await translator('fr');
    expect(labels('device.porte', fr)).toEqual(['doorPosition']);
  });

  it('EXP-U-056 hover shows the translated label, the type and the signature', async () => {
    const t = await translator('en');
    const source = 'device.doorPosition.position == "open" && size("ab") > 1';
    expect(hover(source, 22, env, t)).toEqual({
      start: 0,
      length: 28,
      title: 'Door position',
      type: 'text',
      description: 'doorPosition.position',
    });
    expect(hover(source, 43, env, t)).toMatchObject({ start: 42, length: 4, title: 'size(text | list) → int' });
    expect(hover(source, 52, env, t)).toMatchObject({
      start: 42,
      length: 10,
      title: 'size(text | list) → int',
      type: 'whole number',
    });
    expect(hover(source, 2, env, t)).toMatchObject({ title: 'device', type: 'object' });
    expect(hover('1 +', 1, env, t)).toBeUndefined();
  });

  it('EXP-U-057 describe in English', async () => {
    const t = await translator('en');
    expect(describeIn('device.doorPosition.position == "open" && !device.lock.locked', t)).toBe(
      'Door position is Open and not (locked)',
    );
    expect(
      describeIn(
        '(refs.zone.occupancy.count > 3 || inSchedule("weekend")) && device.doorPosition.position in ["open", "closed"]',
        t,
      ),
    ).toBe(
      '(People count of zone is greater than 3 or calendar weekend is active) and Door position is one of Open, Closed',
    );
    expect(describeIn('device.maintenance || now > ago(duration("PT1M")) && device.isA("ac.door")', t)).toBe(
      'In maintenance or (now is greater than 1 minute ago and the device is a Door)',
    );
    expect(describeIn('device.changedAgo("doorPosition.position") >= duration("P2D")', t)).toBe(
      'time since Door position changed is at least 2 days',
    );
  });

  it('EXP-U-058 describe in French', async () => {
    const t = await translator('fr');
    expect(describeIn('device.doorPosition.position != "closed" || has(device.lock.locked)', t)).toBe(
      'Position de la porte n’est pas Fermée ou locked est connu',
    );
    expect(describeIn('device.changedAgo("doorPosition.position") > duration("PT1H")', t)).toBe(
      'temps depuis le changement de Position de la porte est supérieur à 1 heure',
    );
    expect(describeIn('now.hour() >= 22 ? true : false', t)).toContain('si ');
  });

  it('EXP-U-059 describe in Arabic, with Arabic plural forms', async () => {
    const t = await translator('ar');
    expect(describeIn('device.doorPosition.position == "open"', t)).toBe('وضع الباب هو مفتوح');
    expect(describeIn('device.changedAgo("doorPosition.position") > duration("PT2M")', t)).toBe(
      'الوقت منذ تغيّر وضع الباب أكبر من دقيقتان',
    );
    expect(describeIn('device.changedAgo("doorPosition.position") > duration("PT5M")', t)).toBe(
      'الوقت منذ تغيّر وضع الباب أكبر من 5 دقائق',
    );
    expect(describeIn('device.changedAgo("doorPosition.position") > duration("PT11M")', t)).toBe(
      'الوقت منذ تغيّر وضع الباب أكبر من 11 دقيقة',
    );
  });

  it('EXP-U-060 without translations the editor falls back to identifiers; every key it uses exists in en, fr and ar', async () => {
    for (const t of [keysOnly, markers]) {
      expect(describeIn('device.doorPosition.position == "open" && inSchedule("weekend")', t)).toBe(
        'device.doorPosition.position == "open" && inSchedule("weekend")',
      );
      expect(complete('device.doorPosition.position == ', 32, env, t)[1]).toMatchObject({
        documentation: 'open',
        detail: 'position',
      });
      expect(hover('device.doorPosition', 10, env, t)).toMatchObject({ title: 'doorPosition', type: 'object' });
    }
    const used = [
      'kinds.text',
      'roots.device',
      'roots.now',
      'roots.event',
      'roots.refs',
      'functions.size',
      'functions.inSchedule',
      'keywords.true',
      'describe.and',
      'describe.or',
      'describe.eq',
      'describe.in',
      'describe.days',
      'describe.isA',
    ];
    for (const culture of ['en', 'fr', 'ar'] as const) {
      const tc = await translator(culture);
      for (const key of used.filter((k) => !k.startsWith('kinds.'))) {
        expect(tc(`app:expressions.${key}`, { count: 1, left: 'a', right: 'b', items: 'c', type: 'd' })).not.toMatch(
          /⟦|^app:/,
        );
      }
    }
  });
});
