import { describe, expect, it } from 'vitest';
import {
  displayName,
  formatWpValue,
  unitSymbol,
  isConfigurationPermission,
  locationPathNames,
  overallStateOrder,
  parseWpValue,
  worstState,
  type LocationNode,
  type WpValue,
} from './index.ts';

const nb = ' ';

describe('formatWpValue', () => {
  const format = (value: WpValue, property = {}, locale = 'en', options = {}) =>
    formatWpValue(value, property, locale, options);

  it('UIC-U-028 formats every value kind including units and enum labels', () => {
    expect(format({ k: 'null' })).toBe('—');
    expect(format({ k: 'bool', v: true }, {}, 'en', { boolLabel: (v: boolean) => (v ? 'Yes' : 'No') })).toBe('Yes');
    expect(format({ k: 'bool', v: false })).toBe('false');
    expect(format({ k: 'int', v: 12345 }, { unit: 'W' })).toBe(`12,345${nb}W`);
    expect(format({ k: 'int', v: 12345 }, {}, 'fr')).toBe('12 345');
    expect(format({ k: 'dec', v: '21.5' }, { unit: '°C', decimals: 2 })).toBe(`21.50${nb}°C`);
    expect(format({ k: 'dec', v: '21.456' }, { decimals: 1 }, 'fr')).toBe('21,5');
    expect(format({ k: 'dec', v: '0.125' })).toBe('0.125');
    expect(format({ k: 'enum', v: 'heldOpen' })).toBe('heldOpen');
    expect(
      format({ k: 'enum', v: 'open' }, { enumValues: [{ code: 'open' }] }, 'fr', {
        enumLabel: (code: string) => (code === 'open' ? 'Ouvert' : undefined),
      }),
    ).toBe('Ouvert');
    expect(format({ k: 'str', v: 'Main entrance' })).toBe('Main entrance');
    expect(format({ k: 'ts', v: '2026-11-03T09:00:00.000Z' }, {}, 'en', { timeZone: 'UTC' })).toBe(
      'Nov 3, 2026, 9:00:00 AM',
    );
    expect(format({ k: 'ts', v: '2026-11-03T09:00:00.000Z' }, {}, 'en', { timeZone: 'Asia/Tokyo' })).toContain(
      '6:00:00 PM',
    );
    expect(format({ k: 'dur', v: 'PT1H30M' })).toBe('1h 30m');
    expect(format({ k: 'dur', v: 'PT10S' })).toBe('10s');
    expect(format({ k: 'geo', v: [48.85, 2.35] })).toBe('48.85000, 2.35000');
    expect(
      format({
        k: 'list',
        v: [
          { k: 'int', v: 1 },
          { k: 'int', v: 2 },
        ],
      }),
    ).toBe('1, 2');
    expect(format({ k: 'obj', v: { a: 1 } })).toBe('{"a":1}');
  });

  it('UIC-U-028 Arabic uses Western digits unless Eastern Arabic digits are asked for', () => {
    expect(format({ k: 'int', v: 123 }, {}, 'ar')).toBe('123');
    expect(format({ k: 'int', v: 123 }, {}, 'ar', { numbering: 'arab' })).toBe('١٢٣');
  });

  it('UIC-U-028 parseWpValue reads the JSON form and rejects malformed values', () => {
    expect(parseWpValue('{"k":"dec","v":"21.5"}')).toEqual({ k: 'dec', v: '21.5' });
    expect(parseWpValue({ k: 'list', v: [{ k: 'bool', v: true }] })).toEqual({
      k: 'list',
      v: [{ k: 'bool', v: true }],
    });
    expect(parseWpValue('{"k":"null"}')).toEqual({ k: 'null' });
    expect(() => parseWpValue('{"k":"int","v":"5"}')).toThrow();
    expect(() => parseWpValue('{"k":"nope"}')).toThrow();
    expect(() => parseWpValue('[1]')).toThrow();
  });
});

describe('states', () => {
  it('UIC-U-062 unitSymbol shows UCUM codes as symbols and keeps free text', () => {
    expect(unitSymbol('Cel')).toBe('°C');
    expect(unitSymbol('[degF]')).toBe('°F');
    expect(unitSymbol('kW.h')).toBe('kWh');
    expect(unitSymbol('m3/h')).toBe('m³/h');
    expect(unitSymbol('°C')).toBe('°C');
    expect(unitSymbol('lx')).toBe('lx');
  });

  it('UIC-U-029 worstState follows the overall state order', () => {
    expect(overallStateOrder.at(-1)).toBe('alarm');
    expect(worstState(['normal', 'warning', 'normalActive'])).toBe('warning');
    expect(worstState(['warning', 'fault', 'offline'])).toBe('fault');
    expect(worstState(['fault', 'alarm', 'normal'])).toBe('alarm');
    expect(worstState(['disabled', 'normal'])).toBe('normal');
    expect(worstState(['unknown', 'normal', 'normalActive'])).toBe('unknown');
    expect(worstState(['unknown', 'warning'])).toBe('warning');
    expect(worstState([])).toBe('unknown');
    expect(worstState(new Set(['maintenance', 'normal']))).toBe('maintenance');
  });
});

describe('names', () => {
  const door = {
    displayName: { default: 'Main entrance', translations: { fr: 'Entrée principale', 'fr-CA': 'Entrée du québec' } },
    vendorName: 'Door 1',
    nativeId: 'd1',
  };

  it('UIC-U-030 displayName resolves the culture, then the language, then the default, then the vendor name', () => {
    expect(displayName(door, 'fr-CA')).toBe('Entrée du québec');
    expect(displayName(door, 'fr-FR')).toBe('Entrée principale');
    expect(displayName(door, 'ar')).toBe('Main entrance');
    expect(displayName({ vendorName: 'Door 1', nativeId: 'd1' }, 'en')).toBe('Door 1');
    expect(displayName({ nativeId: 'd1' }, 'en')).toBe('d1');
    expect(displayName({ name: { default: 'Lobby', translations: { ar: 'ردهة' } } }, 'ar')).toBe('ردهة');
  });

  it('UIC-U-030 locationPathNames lists the names from the root and survives a cycle', () => {
    const name = (text: string) => ({ default: text, translations: { fr: `${text}-fr` } });
    const tree: LocationNode[] = [
      { id: 'a', parentId: null, name: name('Site') },
      { id: 'b', parentId: 'a', name: name('Building') },
      { id: 'c', parentId: 'b', name: name('Floor 1') },
    ];
    expect(locationPathNames(tree[2] as LocationNode, tree, 'fr')).toEqual(['Site-fr', 'Building-fr', 'Floor 1-fr']);
    const loop: LocationNode[] = [
      { id: 'x', parentId: 'y', name: name('X') },
      { id: 'y', parentId: 'x', name: name('Y') },
    ];
    expect(locationPathNames(loop[0] as LocationNode, loop, 'en')).toEqual(['Y', 'X']);
  });

  it('UIC-U-030 configuration permissions are config.* and the wildcard', () => {
    expect(isConfigurationPermission('config.integrations.view')).toBe(true);
    expect(isConfigurationPermission('*')).toBe(true);
    expect(isConfigurationPermission('devices.view')).toBe(false);
  });
});
