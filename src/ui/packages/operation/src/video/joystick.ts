import type { Direction } from './ptz.ts';

/** What an axis of a joystick does. */
export interface AxisUse {
  /** Its number at the device; -1: none. */
  readonly axis: number;
  readonly inverted: boolean;
}

/** How a joystick moves a camera (spec VID §9). Buttons 1 to 9 are the first nine presets. */
export interface JoystickMap {
  readonly pan: AxisUse;
  readonly tilt: AxisUse;
  readonly zoom: AxisUse;
  /** The button for the next camera, from 0; -1: none. */
  readonly nextCamera: number;
  /** The button for a picture, from 0; -1: none. */
  readonly snapshot: number;
}

/** Pushed away from the person an axis gives −1; the camera looks up then. */
export const usualMap: JoystickMap = {
  pan: { axis: 0, inverted: false },
  tilt: { axis: 1, inverted: true },
  zoom: { axis: 2, inverted: false },
  nextCamera: 9,
  snapshot: 10,
};

export const presetButtons = 9;
export const deadZone = 0.1;
export const mostAxes = 16;
const mostButtons = 32;

const number = (value: unknown, below: number, otherwise: number): number =>
  typeof value === 'number' && Number.isInteger(value) && value >= -1 && value < below ? value : otherwise;

/** Reads what was stored: an older version or a hand may have written it. */
export function readMap(stored: unknown): JoystickMap {
  const from = (typeof stored === 'object' && stored !== null ? stored : {}) as Partial<Record<string, unknown>>;
  const axisOf = (key: 'pan' | 'tilt' | 'zoom'): AxisUse => {
    const { axis, inverted } = (from[key] ?? {}) as Partial<Record<keyof AxisUse, unknown>>;
    return {
      axis: number(axis, mostAxes, usualMap[key].axis),
      inverted: typeof inverted === 'boolean' ? inverted : usualMap[key].inverted,
    };
  };
  return {
    pan: axisOf('pan'),
    tilt: axisOf('tilt'),
    zoom: axisOf('zoom'),
    nextCamera: number(from['nextCamera'], mostButtons, usualMap.nextCamera),
    snapshot: number(from['snapshot'], mostButtons, usualMap.snapshot),
  };
}

/** Nothing in the middle, and from the edge of that on slowly up to 1. */
export function withoutDeadZone(value: number): number {
  const size = Math.min(Math.abs(value), 1);
  return size <= deadZone ? 0 : (Math.sign(value) * (size - deadZone)) / (1 - deadZone);
}

export type Stick = Pick<Gamepad, 'index' | 'id' | 'axes'> & {
  readonly buttons: readonly { readonly pressed: boolean }[];
};

export interface Reading {
  readonly direction: Direction;
  /** The buttons that went down since the last reading. */
  readonly pressed: readonly number[];
}

/**
 * Reads joysticks. An axis counts from when it was in its middle once: a throttle that rests at one end would move the camera
 * without a hand. A button counts when it goes down here: one that was held before does nothing.
 */
export function createReader(): (sticks: readonly Stick[], map: JoystickMap) => Reading {
  const centred = new Set<string>();
  const down = new Map<string, boolean>();
  return (sticks, map) => {
    for (const stick of sticks) {
      stick.axes.forEach((raw, axis) => {
        if (withoutDeadZone(raw) === 0) {
          centred.add(`${stick.index} ${stick.id} ${axis}`);
        }
      });
    }
    /** Of several joysticks, the one that is pushed farthest. */
    const value = ({ axis, inverted }: AxisUse): number => {
      const strongest = sticks
        .filter((stick) => centred.has(`${stick.index} ${stick.id} ${axis}`))
        .map((stick) => withoutDeadZone(stick.axes[axis] ?? 0))
        .reduce((most, next) => (Math.abs(next) > Math.abs(most) ? next : most), 0);
      return inverted ? 0 - strongest : strongest;
    };
    const pressed: number[] = [];
    for (const stick of sticks) {
      stick.buttons.forEach((button, index) => {
        const key = `${stick.index} ${stick.id} ${index}`;
        if (button.pressed && down.get(key) === false) {
          pressed.push(index);
        }
        down.set(key, button.pressed);
      });
    }
    return { direction: { pan: value(map.pan), tilt: value(map.tilt), zoom: value(map.zoom) }, pressed };
  };
}

/** The joysticks of this computer; the browser shows one from when a button was pressed. */
export const sticksNow = (): Stick[] =>
  typeof navigator.getGamepads === 'function' ? navigator.getGamepads().filter((pad) => pad !== null) : [];
