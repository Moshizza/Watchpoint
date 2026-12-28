/** The time line of recordings, without React (spec VID §8): how much of it is seen, its marks and its scale. */

const second = 1_000;
const minute = 60 * second;
const hour = 60 * minute;
const day = 24 * hour;

export interface Level {
  readonly span: number;
  /** Between two marks of the scale. */
  readonly step: number;
}

export const levels: readonly Level[] = [
  { span: minute, step: 15 * second },
  { span: 5 * minute, step: minute },
  { span: 15 * minute, step: 5 * minute },
  { span: hour, step: 15 * minute },
  { span: 4 * hour, step: hour },
  { span: 12 * hour, step: 3 * hour },
  { span: day, step: 6 * hour },
  { span: 3 * day, step: day },
  { span: 7 * day, step: day },
];
export const usualLevel = 3;

export const levelAt = (index: number): Level =>
  levels[Math.min(Math.max(index, 0), levels.length - 1)] ?? { span: hour, step: 15 * minute };

/** The start of the part that is seen, so that `at` stays where it is on the line when the level changes. */
export const zoomStart = (start: number, from: Level, to: Level, at: number): number =>
  at - ((at - start) / from.span) * to.span;

/** The start that shows `at`: the same one while it is well inside, else with `at` a quarter from the beginning. */
export const startFor = (start: number, span: number, at: number): number =>
  at >= start && at <= start + span * 0.95 ? start : at - span / 4;

const shortestPart = 10 * minute;

/** The parts to ask the service for: always the same ones for the same time, so that they are asked for once. */
export function partsOf(start: number, span: number, now: number): { from: number; to: number }[] {
  const size = Math.max(span, shortestPart);
  const parts = [];
  for (let from = Math.floor(start / size) * size; from < start + span && from < now; from += size) {
    parts.push({ from, to: from + size });
  }
  return parts;
}

export interface Bar {
  /** In percent of the line. */
  readonly left: number;
  readonly width: number;
}

/** The ranges as bars; those that touch on the screen become one, so that a week is not a thousand elements. */
export function barsOf(ranges: readonly { from: string; to: string }[], start: number, span: number): Bar[] {
  const near = span / 500;
  const joined: { from: number; to: number }[] = [];
  const cut = ranges
    .map(({ from, to }) => ({
      from: Math.max(Date.parse(from), start),
      to: Math.min(Date.parse(to), start + span),
    }))
    .filter(({ from, to }) => to > from)
    .sort((a, b) => a.from - b.from);
  for (const range of cut) {
    const last = joined.at(-1);
    if (last !== undefined && range.from - last.to <= near) {
      last.to = Math.max(last.to, range.to);
    } else {
      joined.push(range);
    }
  }
  return joined.map(({ from, to }) => ({
    left: ((from - start) / span) * 100,
    width: ((to - from) / span) * 100,
  }));
}

export interface Mark {
  readonly at: number;
  readonly left: number;
  /** Of the bookmarks here, the first ones. */
  readonly texts: readonly string[];
}

/** The bookmarks; those too near to each other for a finger are one mark. */
export function marksOf(bookmarks: readonly { at: string; text: string }[], start: number, span: number): Mark[] {
  const marks: { at: number; left: number; texts: string[] }[] = [];
  const seen = bookmarks
    .map(({ at, text }) => ({ at: Date.parse(at), text }))
    .filter(({ at }) => at >= start && at < start + span)
    .sort((a, b) => a.at - b.at);
  for (const { at, text } of seen) {
    const last = marks.at(-1);
    if (last !== undefined && at - last.at < span / 40) {
      last.texts.push(text);
    } else {
      marks.push({ at, left: ((at - start) / span) * 100, texts: [text] });
    }
  }
  return marks;
}

/** How far the clocks of a time zone are ahead of UTC at a moment. */
function offsetOf(at: number, format: Intl.DateTimeFormat): number {
  const part: Partial<Record<string, number>> = {};
  for (const { type, value } of format.formatToParts(at)) {
    part[type] = Number(value);
  }
  const { year = 0, month = 1, day: date = 1, hour: hours = 0, minute: minutes = 0, second: seconds = 0 } = part;
  return Date.UTC(year, month - 1, date, hours, minutes, seconds) - Math.floor(at / second) * second;
}

/** The marks of the scale: at full hours and days of the time zone, also behind a change of its clocks. */
export function ticksOf(start: number, { span, step }: Level, timeZone: string): { at: number; left: number }[] {
  const format = new Intl.DateTimeFormat('en-US-u-hc-h23-ca-gregory-nu-latn', {
    timeZone,
    year: 'numeric',
    month: 'numeric',
    day: 'numeric',
    hour: 'numeric',
    minute: 'numeric',
    second: 'numeric',
  });
  const ticks = [];
  for (let local = Math.ceil((start + offsetOf(start, format)) / step) * step; ; local += step) {
    const guess = local - offsetOf(local, format);
    const at = local - offsetOf(guess, format);
    if (at >= start + span) {
      return ticks;
    }
    if (at >= start) {
      ticks.push({ at, left: ((at - start) / span) * 100 });
    }
  }
}
