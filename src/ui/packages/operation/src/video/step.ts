import { createHead, type Head } from './recording.ts';

/** So far from the clock a tile may be, in what is seen of a second at its speed (spec VID §8). */
const driftMs = 1_000;
/** Each correction is a request and a record in the audit: not again before this time, and each time twice as long. */
const firstRestMs = 10_000;
const longestRestMs = 80_000;
/** How long a first picture takes when it is not known yet. */
const usualLeadMs = 1_000;

/** Keeps tiles in step: one clock, and a new request for a tile that is not where the clock is. */
export interface Group {
  /** Looks at the tiles; gives for those out of step where they go on. To be called about once a second. */
  look(heads: ReadonlyMap<number, Head>): Map<number, Head>;
}

export function createGroup(): Group {
  let clock: Head | undefined;
  const rests = new Map<number, { until: number; ms: number }>();
  return {
    look(heads) {
      const now = Date.now();
      const playing = [...heads].filter(([, head]) => head.running());
      const [leader] = playing;
      if (leader === undefined) {
        // The next one that has a picture sets the clock.
        clock = undefined;
        return new Map();
      }
      if (clock === undefined || clock.speed !== leader[1].speed) {
        clock = createHead(leader[1].at(), leader[1].speed);
        clock.run();
      }
      const { speed } = clock;
      const at = clock.at();
      const corrections = new Map<number, Head>();
      for (const [index, head] of playing) {
        if (Math.abs(head.at() - at) <= driftMs * Math.max(1, speed)) {
          if ((rests.get(index)?.until ?? 0) <= now) {
            rests.delete(index);
          }
          continue;
        }
        const rest = rests.get(index);
        const target = at + (head.lead() ?? usualLeadMs) * speed;
        // What is not recorded yet cannot be asked for: at the end of the recording it stays where it is.
        if ((rest !== undefined && rest.until > now) || target > now - driftMs) {
          continue;
        }
        const ms = rest === undefined ? firstRestMs : Math.min(rest.ms * 2, longestRestMs);
        rests.set(index, { until: now + ms, ms });
        corrections.set(index, createHead(target, speed));
      }
      return corrections;
    },
  };
}
