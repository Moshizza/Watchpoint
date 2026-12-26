/** Two fingers zoom, one finger held still asks for the menu (spec SYN §7.3). */

export interface Point {
  readonly x: number;
  readonly y: number;
}

export const longPressMs = 600;
/** A finger that moved further than this is dragging, not holding. */
const slop = 10;

export interface Gestures {
  zoomBy(factor: number, at: Point): void;
  /** While two fingers are down, one of them must not drag the plan. */
  drag(allowed: boolean): void;
  hold(at: Point): void;
}

const apart = (a: Point, b: Point) => Math.hypot(a.x - b.x, a.y - b.y);

/** Takes the touches on the screen after each touch event. */
export function createGestures(to: Gestures) {
  let spread: number | undefined;
  let held: { readonly at: Point; readonly timer: ReturnType<typeof setTimeout> } | undefined;
  let pressed = false;

  const release = () => {
    clearTimeout(held?.timer);
    held = undefined;
  };

  return {
    /** The finger of a long press is lifted like any other: the tap it makes is not one. */
    longPressed: () => pressed,
    /** A mouse press is a new gesture too: on a machine with both, the click after a long press must count. */
    mouseDown() {
      pressed = false;
    },
    start(touches: readonly Point[]) {
      release();
      pressed = false;
      const [first, second] = touches;
      if (first !== undefined && second !== undefined) {
        spread = apart(first, second);
        to.drag(false);
      } else if (first !== undefined) {
        held = {
          at: first,
          timer: setTimeout(() => {
            held = undefined;
            pressed = true;
            to.hold(first);
          }, longPressMs),
        };
      }
    },
    move(touches: readonly Point[]) {
      const [first, second] = touches;
      if (first !== undefined && second !== undefined) {
        const now = apart(first, second);
        if (spread !== undefined && spread > 0 && now > 0) {
          to.zoomBy(now / spread, { x: (first.x + second.x) / 2, y: (first.y + second.y) / 2 });
        }
        spread = now;
      } else if (first !== undefined && held !== undefined && apart(first, held.at) > slop) {
        release();
      }
    },
    end(touches: readonly Point[]) {
      release();
      if (touches.length < 2) {
        spread = undefined;
        to.drag(true);
      }
    },
  };
}
