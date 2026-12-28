import { describe, expect, it } from 'vitest';
import { cronOf, dailyOf, offsetOf } from './schedule.ts';

describe('times of an automation', () => {
  it('AUT-U-189 reads a time of the day out of cron, and leaves everything else as cron', () => {
    expect(dailyOf('0 6 * * *')).toEqual({ time: '06:00', days: [0, 1, 2, 3, 4, 5, 6] });
    expect(dailyOf(' 30  18 * * 1-5 ')).toEqual({ time: '18:30', days: [1, 2, 3, 4, 5] });
    expect(dailyOf('5 0 * * 5-7')).toEqual({ time: '00:05', days: [0, 5, 6] });
    for (const other of [
      '*/5 6 * * *',
      '0 6 1 * *',
      '0 6 * 2 *',
      '0 6 * * MON',
      '0 24 * * *',
      '0 6 * *',
      '0 0 6 * * *',
      '0 6 * * 5-1',
      '',
    ]) {
      expect(dailyOf(other)).toBeUndefined();
    }
  });

  it('AUT-U-189 writes it back the same', () => {
    for (const cron of ['0 6 * * *', '30 18 * * 1,2,3', '59 23 * * 0']) {
      const daily = dailyOf(cron);
      expect(daily === undefined ? undefined : cronOf(daily)).toBe(cron);
    }
    expect(offsetOf('-PT30M')).toEqual({ before: true, duration: 'PT30M' });
  });
});
