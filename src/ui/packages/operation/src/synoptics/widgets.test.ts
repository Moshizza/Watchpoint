import { describe, expect, it } from 'vitest';

import { mayOpen, mayShow, widgetOf } from './widgets.ts';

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
});
