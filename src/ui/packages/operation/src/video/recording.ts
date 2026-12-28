/** Where a recording is: it moves while there are pictures, and a new connection goes on from there (spec VID §8). */
export interface Head {
  /** How fast it plays; 1 is as it was. */
  readonly speed: number;
  /** Milliseconds since 1970. */
  at(): number;
  /** Whether there are pictures now. */
  running(): boolean;
  /** A stream was asked for. */
  ask(): void;
  run(): void;
  hold(): void;
  /** Goes back by what plays in this much time, e.g. by the time in which the picture stood still. */
  back(ms: number): void;
  /** How long the first picture took after the last request, in milliseconds. */
  lead(): number | undefined;
}

export function createHead(from: string | number, speed = 1): Head {
  const start = typeof from === 'number' ? from : Date.parse(from);
  let at = start;
  let since: number | undefined;
  let asked: number | undefined;
  let lead: number | undefined;
  const now = () => at + (since === undefined ? 0 : (Date.now() - since) * speed);
  return {
    speed,
    at: now,
    running: () => since !== undefined,
    ask() {
      asked = Date.now();
    },
    run() {
      since ??= Date.now();
      if (asked !== undefined) {
        lead = Date.now() - asked;
        asked = undefined;
      }
    },
    hold() {
      at = now();
      since = undefined;
    },
    back(ms) {
      at = Math.max(at - ms * speed, start);
    },
    lead: () => lead,
  };
}

/** What a tile plays instead of live. Another head is another request. */
export interface Take {
  readonly head: Head;
  readonly paused: boolean;
}

/** The latest moment that can be asked for: what is recorded now is not there yet. */
const latestMs = 2_000;

export const takeFrom = (at: number, speed = 1): Take => ({
  head: createHead(Math.min(at, Date.now() - latestMs), speed),
  paused: false,
});

/** Goes back by this much from the picture that is shown: of the recording, or live. */
export const replay = (take: Take | undefined, ms: number): Take =>
  takeFrom((take?.head.at() ?? Date.now()) - ms, take?.head.speed);

export const withSpeed = (take: Take, speed: number): Take => ({
  head: createHead(take.head.at(), speed),
  paused: take.paused,
});
