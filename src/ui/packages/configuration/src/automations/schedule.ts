/** Weekdays as cron counts them, in the order they are shown: Monday first. */
export const weekdays = [1, 2, 3, 4, 5, 6, 0] as const;

/** A time of the day on some weekdays: what most schedules are, and what can be chosen without knowing cron. */
export interface DailyTime {
  /** `HH:MM`. */
  time: string;
  /** 0 (Sunday) … 6. */
  days: number[];
}

const two = (value: number) => String(value).padStart(2, '0');

/** The days of a cron field of numbers, lists and ranges; `undefined` when it says anything else. */
function daysOf(field: string): number[] | undefined {
  if (field === '*') {
    return [0, 1, 2, 3, 4, 5, 6];
  }
  const days = new Set<number>();
  for (const part of field.split(',')) {
    const match = /^([0-7])(?:-([0-7]))?$/.exec(part);
    const [from, to] = [Number(match?.[1]), Number(match?.[2] ?? match?.[1])];
    if (match === null || to < from) {
      return undefined;
    }
    for (let day = from; day <= to; day += 1) {
      days.add(day % 7);
    }
  }
  return [...days].sort((a, b) => a - b);
}

/** `30 6 * * 1-5` as a time and its days; `undefined` for a cron that says more than that. */
export function dailyOf(cron: string): DailyTime | undefined {
  const [minute, hour, day, month, weekday, ...more] = cron.trim().split(/\s+/);
  if (minute === undefined || hour === undefined || weekday === undefined || day !== '*' || month !== '*') {
    return undefined;
  }
  const isTime = /^\d{1,2}$/.test(minute) && /^\d{1,2}$/.test(hour) && Number(minute) < 60 && Number(hour) < 24;
  const days = daysOf(weekday);
  return more.length > 0 || !isTime || days === undefined
    ? undefined
    : { time: `${two(Number(hour))}:${two(Number(minute))}`, days };
}

export function cronOf({ time, days }: DailyTime): string {
  const [hour, minute] = time.split(':').map(Number);
  const field = days.length === 7 ? '*' : [...days].sort((a, b) => a - b).join(',');
  return `${String(minute ?? 0)} ${String(hour ?? 0)} * * ${field}`;
}

/** The time before (negative) or after the sun: `-PT30M` as its sign and what stands behind it. */
export function offsetOf(value: string): { before: boolean; duration: string } {
  return value.startsWith('-') ? { before: true, duration: value.slice(1) } : { before: false, duration: value };
}
