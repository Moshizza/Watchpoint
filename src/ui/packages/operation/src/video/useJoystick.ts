import { useEffect, useRef, useState, type RefObject } from 'react';
import { createReader, sticksNow, type JoystickMap, type Reading } from './joystick.ts';
import { watchSeen } from './VideoPlayer.tsx';

/** 20 times a second: twice as often as the camera hears of it. */
const lookEveryMs = 50;
const nothing: Reading = { direction: { pan: 0, tilt: 0, zoom: 0 }, pressed: [] };

/** Whether a joystick is there. The browser tells of it when one of its buttons is pressed. */
export function useStickThere(): boolean {
  const [there, setThere] = useState(() => sticksNow().length > 0);
  useEffect(() => {
    const look = () => {
      setThere(sticksNow().length > 0);
    };
    window.addEventListener('gamepadconnected', look);
    window.addEventListener('gamepaddisconnected', look);
    return () => {
      window.removeEventListener('gamepadconnected', look);
      window.removeEventListener('gamepaddisconnected', look);
    };
  }, []);
  return there;
}

/** Reads the joystick while the element is seen and the person works in this window: of several windows, one moves a camera. */
export function useJoystick(
  element: RefObject<HTMLElement | null>,
  map: JoystickMap,
  enabled: boolean,
  onReading: (reading: Reading) => void,
): void {
  const latest = useRef({ map, onReading });
  useEffect(() => {
    latest.current = { map, onReading };
  });
  useEffect(() => {
    if (!enabled || element.current === null) {
      return undefined;
    }
    let seen = false;
    const unwatch = watchSeen(element.current, (now) => {
      seen = now;
    });
    const read = createReader();
    // Where it is now: a hand can be faster than the first look.
    read(sticksNow(), latest.current.map);
    const timer = setInterval(() => {
      const reading = read(sticksNow(), latest.current.map);
      latest.current.onReading(seen && document.hasFocus() ? reading : nothing);
    }, lookEveryMs);
    return () => {
      clearInterval(timer);
      unwatch();
      latest.current.onReading(nothing);
    };
  }, [element, enabled]);
}
