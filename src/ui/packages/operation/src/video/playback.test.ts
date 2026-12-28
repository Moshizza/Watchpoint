import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { barsOf, levelAt, levels, marksOf, partsOf, startFor, ticksOf, zoomStart } from './line.ts';
import { createHead, replay, takeFrom, withSpeed, type Head } from './recording.ts';
import { createGroup } from './step.ts';

const minute = 60_000;
const hour = 60 * minute;
const noon = Date.parse('2026-07-14T12:00:00Z');
const at = (time: string) => Date.parse(`2026-07-14T${time}Z`);
const range = (from: string, to: string) => ({ from: `2026-07-14T${from}Z`, to: `2026-07-14T${to}Z` });

beforeEach(() => {
  vi.useFakeTimers({ now: noon });
});
afterEach(() => {
  vi.useRealTimers();
});

describe('VID-U-046 the time line', () => {
  it('VID-U-046 goes from 1 min to 7 days, and what is under the pointer stays there', () => {
    expect(levels[0]?.span).toBe(minute);
    expect(levels.at(-1)?.span).toBe(7 * 24 * hour);
    const start = zoomStart(at('10:00:00'), levelAt(3), levelAt(4), at('10:15:00'));
    expect(start).toBe(at('09:15:00'));
    expect((at('10:15:00') - start) / levelAt(4).span).toBe(0.25);
  });

  it('VID-U-046 runs after the recording when that leaves it', () => {
    const start = at('10:00:00');
    expect(startFor(start, hour, at('10:30:00'))).toBe(start);
    expect(startFor(start, hour, at('10:59:00'))).toBe(at('10:44:00'));
    expect(startFor(start, hour, at('09:00:00'))).toBe(at('08:45:00'));
  });

  it('VID-U-046 asks for the same parts for the same time, and not for what is still to come', () => {
    const parts = partsOf(at('10:20:00'), hour, noon);
    expect(parts).toEqual(partsOf(at('10:40:00'), hour, noon));
    expect(parts.map(({ from }) => from)).toEqual([at('10:00:00'), at('11:00:00')]);
    expect(partsOf(at('11:30:00'), hour, noon)).toHaveLength(1);
    // A minute is not asked for alone.
    expect(partsOf(at('10:03:00'), minute, noon)).toEqual([{ from: at('10:00:00'), to: at('10:10:00') }]);
  });

  it('VID-U-046 shows recordings as bars, cut to the line, and joins those that touch', () => {
    const parts = [range('09:00:00', '10:30:00'), range('10:30:00', '10:45:00'), range('10:54:00', '12:00:00')];
    expect(barsOf(parts, at('10:00:00'), hour)).toEqual([
      { left: 0, width: 75 },
      { left: 90, width: 10 },
    ]);
    expect(barsOf(parts, at('06:00:00'), hour)).toEqual([]);
  });

  it('VID-U-046 bookmarks that are too near for a finger are one', () => {
    const marks = marksOf(
      [
        { at: '2026-07-14T10:30:30Z', text: 'second' },
        { at: '2026-07-14T10:30:00Z', text: 'first' },
        { at: '2026-07-14T10:45:00Z', text: 'third' },
      ],
      at('10:00:00'),
      hour,
    );
    expect(marks).toEqual([
      { at: at('10:30:00'), left: 50, texts: ['first', 'second'] },
      { at: at('10:45:00'), left: 75, texts: ['third'] },
    ]);
  });

  it('VID-U-046 the scale has the days of the site, also when its clocks change', () => {
    // Paris: 24 to 26 October 2026; the clocks go back on the 25th at 01:00 UTC.
    const ticks = ticksOf(Date.parse('2026-10-24T12:00:00Z'), { span: 48 * hour, step: 24 * hour }, 'Europe/Paris');
    expect(ticks.map((tick) => new Date(tick.at).toISOString())).toEqual([
      '2026-10-24T22:00:00.000Z',
      '2026-10-25T23:00:00.000Z',
    ]);
    // Half an hour beside the others.
    const [first] = ticksOf(at('10:05:00'), levelAt(4), 'Asia/Kolkata');
    expect(new Date(first?.at ?? 0).toISOString()).toBe('2026-07-14T10:30:00.000Z');
  });
});

describe('VID-U-047 the place in a recording', () => {
  it('VID-U-047 moves as fast as it plays, and another speed goes on from there', () => {
    const take = takeFrom(at('10:00:00'), 4);
    take.head.run();
    vi.advanceTimersByTime(5_000);
    expect(take.head.at()).toBe(at('10:00:20'));
    const slow = withSpeed(take, 0.5);
    expect(slow.head.at()).toBe(at('10:00:20'));
    slow.head.run();
    vi.advanceTimersByTime(4_000);
    expect(slow.head.at()).toBe(at('10:00:22'));
    // A picture that stood still for 2 s shows what was 1 s before.
    slow.head.hold();
    slow.head.back(2_000);
    expect(slow.head.at()).toBe(at('10:00:21'));
  });

  it('VID-U-047 what is not recorded yet is not asked for', () => {
    expect(takeFrom(noon + hour).head.at()).toBe(noon - 2_000);
  });
});

describe('VID-U-049 instant replay', () => {
  it('VID-U-049 goes back from now, or from where the recording is, as fast as before', () => {
    expect(replay(undefined, 10_000).head.at()).toBe(noon - 10_000);
    const before = { ...takeFrom(at('10:00:00'), 2), paused: true };
    const again = replay(before, 30_000);
    expect(again.head.at()).toBe(at('09:59:30'));
    expect(again.head.speed).toBe(2);
    expect(again.paused).toBe(false);
  });
});

describe('VID-U-048 tiles in step', () => {
  const playing = (from: number, speed = 1, lead = 0): Head => {
    const head = createHead(from, speed);
    head.ask();
    vi.advanceTimersByTime(lead);
    head.run();
    return head;
  };

  it('VID-U-048 a tile more than 1 s from the clock goes to where the clock will be', () => {
    const group = createGroup();
    const first = playing(at('10:00:00'));
    expect(group.look(new Map([[0, first]])).size).toBe(0);
    const near = playing(first.at() - 900);
    const far = playing(first.at() - 5_000, 1, 2_000);
    const corrections = group.look(
      new Map([
        [0, first],
        [1, near],
        [2, far],
      ]),
    );
    expect([...corrections.keys()]).toEqual([2]);
    // Its first picture takes 2 s: by then the clock is there.
    const next = corrections.get(2) as Head;
    expect(next.at()).toBe(first.at() + 2_000);
    vi.advanceTimersByTime(2_000);
    next.run();
    expect(next.at()).toBe(first.at());
  });

  it('VID-U-048 one that cannot keep up is not asked for again and again', () => {
    const group = createGroup();
    const first = playing(at('10:00:00'));
    let asked = 0;
    for (let second = 0; second < 100; second += 1) {
      vi.advanceTimersByTime(1_000);
      const late = playing(first.at() - 5_000);
      asked += group.look(
        new Map([
          [0, first],
          [1, late],
        ]),
      ).size;
    }
    // At 0, 10, 30 and 70 s.
    expect(asked).toBe(4);
  });

  it('VID-U-048 one that has no picture is left alone, and at a higher speed more is allowed', () => {
    const group = createGroup();
    const first = playing(at('10:00:00'), 4);
    const waiting = createHead(at('09:00:00'), 4);
    const near = playing(first.at() - 3_000, 4);
    const heads = new Map([
      [0, first],
      [1, waiting],
      [2, near],
    ]);
    expect(group.look(heads).size).toBe(0);
    // When nobody has a picture, the next one that has sets the clock.
    first.hold();
    near.hold();
    expect(group.look(heads).size).toBe(0);
    waiting.run();
    expect(group.look(heads).size).toBe(0);
  });
});
