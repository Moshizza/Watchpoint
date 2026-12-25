/** The least time between two redraws caused by state changes. */
export const redrawMs = 100;

/**
 * When to apply the state changes that wait (spec SYN §7.1): the first after a quiet moment in the next frame, so that a
 * new alarm is seen at once; the following ones are gathered until a tenth of a second has passed, because redrawing
 * thousands of symbols costs tens of milliseconds and the frames between must stay free.
 */
export function createDrawSchedule(
  now: () => number = () => performance.now(),
  frame: (run: () => void) => void = (run) => {
    requestAnimationFrame(() => {
      run();
    });
  },
): (apply: () => void) => void {
  let last = -Infinity;
  return (apply) => {
    const run = () => {
      frame(() => {
        last = now();
        apply();
      });
    };
    const wait = last + redrawMs - now();
    if (wait > 0) {
      setTimeout(run, wait);
    } else {
      run();
    }
  };
}
