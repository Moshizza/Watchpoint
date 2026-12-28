/** Where a recording is: it moves while there are pictures, and a new connection goes on from there (spec VID §8). */
export interface Head {
  /** Milliseconds since 1970. */
  at(): number;
  run(): void;
  hold(): void;
  /** Goes back by this much, e.g. by the time in which the picture stood still. */
  back(ms: number): void;
}

export function createHead(from: string): Head {
  const start = Date.parse(from);
  let at = start;
  let since: number | undefined;
  const now = () => at + (since === undefined ? 0 : Date.now() - since);
  return {
    at: now,
    run() {
      since ??= Date.now();
    },
    hold() {
      at = now();
      since = undefined;
    },
    back(ms) {
      at = Math.max(at - ms, start);
    },
  };
}
