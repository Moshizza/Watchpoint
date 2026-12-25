import { afterEach, describe, expect, it, vi } from 'vitest';
import { createDrawSchedule, redrawMs } from './drawRate.ts';

describe('redraw schedule', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it('SYN-U-169 applies the first change after a quiet moment at once, and the following ones later', () => {
    vi.useFakeTimers();
    let time = 1000;
    const schedule = createDrawSchedule(
      () => time,
      (run) => {
        run();
      },
    );
    const applied: number[] = [];
    const change = () => {
      schedule(() => applied.push(time));
    };
    const pass = (ms: number) => {
      time += ms;
      vi.advanceTimersByTime(ms);
    };

    change();
    expect(applied).toEqual([1000]);
    pass(30);
    change();
    pass(redrawMs - 31);
    expect(applied).toHaveLength(1);
    pass(1);
    expect(applied).toEqual([1000, 1100]);

    pass(500);
    change();
    expect(applied).toEqual([1000, 1100, 1600]);
  });
});
