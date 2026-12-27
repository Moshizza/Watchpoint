import { readFileSync } from 'node:fs';
import { join } from 'node:path';

import { describe, expect, it } from 'vitest';

import { mayOpen, mayShow, widgetOf, type Widget } from './widgets.ts';

const root = join(import.meta.dirname, '../../../../../..');
const json = (path: string): unknown => JSON.parse(readFileSync(join(root, path), 'utf8'));

describe('widgets', () => {
  it('SYN-U-049 knows the widgets drawn over the plan, with the filter of its lists', () => {
    expect(widgetOf({ type: 'widget', widget: 'clock' })).toEqual({ kind: 'clock' });
    expect(widgetOf({ type: 'widget', widget: 'stateCounters', location: 'l' })).toEqual({
      kind: 'counters',
      location: 'l',
    });
    expect(widgetOf({ type: 'widget', widget: 'alarmList', filter: { devices: ['d'] } })).toEqual({
      kind: 'alarms',
      devices: ['d'],
      locations: [],
    });
    expect(widgetOf({ type: 'widget', widget: 'eventList', filter: { locations: ['l'] } })).toEqual({
      kind: 'events',
      devices: [],
      locations: ['l'],
    });
    expect(widgetOf({ type: 'shape' })).toBeUndefined();
  });

  it('SYN-U-050 shows a page only when it is https, listed and not of our own origin', () => {
    const list = ['https://intranet.example/wiki', 'https://node.example/'];
    const own = 'https://node.example';
    expect(mayShow('https://intranet.example/wiki/doors', list, own)).toBe(true);
    for (const url of [
      'http://intranet.example/wiki',
      'https://intranet.example/wikipedia',
      'https://intranet.example/wiki/../admin',
      'https://evil.test/wiki',
      'https://node.example/app',
      'https://user@intranet.example/wiki',
      'javascript:alert(1)',
    ]) {
      expect(mayShow(url, list, own), url).toBe(false);
    }
  });

  it('SYN-U-042 opens outside only an address at or below a listed one', () => {
    const list = ['http://cam.example:8080/live'];
    expect(mayOpen('http://cam.example:8080/live/1', list)).toBe(true);
    for (const url of ['http://cam.example/live', 'http://cam.example:8080/livestream', 'javascript:alert(1)']) {
      expect(mayOpen(url, list), url).toBe(false);
    }
  });

  it('SYN-U-049 reads the lines of a chart, and draws none without any', () => {
    expect(
      widgetOf({ type: 'widget', widget: 'chart', series: [{ device: 'd', property: 'a.b' }, { device: 'e' }] }),
    ).toEqual({ kind: 'chart', series: [{ device: 'd', property: 'a.b', label: 'a.b' }] });
    expect(widgetOf({ type: 'widget', widget: 'chart', series: [] })).toBeUndefined();
    const named = { device: 'd', property: 'a.b', label: { en: 'Heat', fr: 'Chaleur' } };
    expect(widgetOf({ type: 'widget', widget: 'chart', series: [named] }, 'fr')).toMatchObject({
      series: [{ label: 'Chaleur' }],
    });
  });

  it('SYN-U-051 puts a tile in the place of video', () => {
    expect(widgetOf({ type: 'widget', widget: 'videoTile', device: 'c' })).toEqual({ kind: 'video' });
  });

  it('SYN-U-195 has a title for every widget of the plan format, in every language', () => {
    // One of each kind drawn over the plan: the type check asks for a new kind here.
    const kinds: Record<Widget['kind'], Readonly<Record<string, unknown>>> = {
      clock: { widget: 'clock' },
      counters: { widget: 'stateCounters', location: 'l' },
      alarms: { widget: 'alarmList' },
      events: { widget: 'eventList' },
      chart: { widget: 'chart', series: [{ device: 'd', property: 'a.b' }] },
      video: { widget: 'videoTile' },
      web: { widget: 'webPage', url: 'https://intranet.example/' },
    };
    for (const [kind, element] of Object.entries(kinds)) {
      expect(widgetOf({ type: 'widget', ...element })?.kind).toBe(kind);
    }

    // The others are a text and a picture without a title of their own. A new widget of the format has to be put in one of the two.
    const schema = json('schemas/synoptic.schema.json') as {
      $defs: { 'element-widget': { properties: { widget: { enum: string[] } } } };
    };
    expect([...Object.values(kinds).map((k) => k['widget']), 'text', 'image'].sort()).toEqual(
      schema.$defs['element-widget'].properties.widget.enum.toSorted(),
    );

    const missing = ['en', 'fr', 'ar'].flatMap((language) => {
      const { synoptics } = json(`src/ui/packages/i18n/locales/${language}/app.json`) as {
        synoptics: { widget: Record<string, string> };
      };
      return Object.keys(kinds)
        .filter((kind) => !synoptics.widget[kind])
        .map((kind) => `${language}: ${kind}`);
    });
    expect(missing).toEqual([]);
  });
});
