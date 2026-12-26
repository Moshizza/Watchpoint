import { describe, expect, it } from 'vitest';

import { widgetOf } from './widgets.ts';

describe('widgets', () => {
  it('SYN-U-049 knows the widgets drawn over the plan, and shows no list it could not filter', () => {
    expect(widgetOf({ type: 'widget', widget: 'clock' })).toEqual({ kind: 'clock' });
    expect(widgetOf({ type: 'widget', widget: 'stateCounters', location: 'l' })).toEqual({
      kind: 'counters',
      location: 'l',
    });
    expect(widgetOf({ type: 'widget', widget: 'alarmList', filter: { devices: ['d'] } })).toEqual({
      kind: 'alarms',
      devices: ['d'],
    });
    expect(widgetOf({ type: 'widget', widget: 'alarmList', filter: { locations: ['l'] } })).toBeUndefined();
    expect(widgetOf({ type: 'shape' })).toBeUndefined();
  });

  it('SYN-U-051 puts a tile in the place of video', () => {
    expect(widgetOf({ type: 'widget', widget: 'videoTile', device: 'c' })).toEqual({ kind: 'video' });
  });
});
