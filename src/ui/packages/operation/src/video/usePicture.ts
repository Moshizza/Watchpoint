import { useEffect, useRef, useState, type KeyboardEvent, type RefObject } from 'react';
import { profileFor, type StreamProfile } from './profile.ts';
import { pan, transformOf, wholeView, zoomAt, type View } from './zoom.ts';

const settleMs = 500;

/** The stream for the size of an element; undefined until its size is known. A new size counts when it stays. */
export function useProfile(element: RefObject<HTMLElement | null>, zoom: number): StreamProfile | undefined {
  const [area, setArea] = useState<number>();
  const [profile, setProfile] = useState<StreamProfile>();
  useEffect(() => {
    const { current } = element;
    if (current === null) {
      return undefined;
    }
    const observer = new ResizeObserver((entries) => {
      const { width = 0, height = 0 } = entries.at(-1)?.contentRect ?? {};
      // Without a size it is not shown, e.g. while the screen is locked: that is no reason for another stream.
      if (width * height > 0) {
        setArea(width * height);
      }
    });
    observer.observe(current);
    return () => {
      observer.disconnect();
    };
  }, [element]);
  useEffect(() => {
    if (area === undefined) {
      return undefined;
    }
    const timer = setTimeout(
      () => {
        setProfile((current) => profileFor(area, zoom, current));
      },
      profile === undefined ? 0 : settleMs,
    );
    return () => {
      clearTimeout(timer);
    };
  }, [area, zoom, profile]);
  return profile;
}

const wheelStep = 1.2;
const keyStep = 1.25;
const keyPan = 0.1;

/** Digital zoom with the wheel, two fingers, a drag and the keyboard. */
export function useZoom(element: RefObject<HTMLElement | null>) {
  const [view, setView] = useState<View>(wholeView);
  const pointers = useRef(new Map<number, { x: number; y: number }>());

  useEffect(() => {
    const { current } = element;
    if (current === null) {
      return undefined;
    }
    const place = (event: { clientX: number; clientY: number }) => {
      const box = current.getBoundingClientRect();
      return { x: (event.clientX - box.left) / box.width, y: (event.clientY - box.top) / box.height };
    };
    const held = pointers.current;
    const wheel = (event: WheelEvent) => {
      event.preventDefault();
      const { x, y } = place(event);
      setView((v) => zoomAt(v, x, y, event.deltaY < 0 ? wheelStep : 1 / wheelStep));
    };
    const down = (event: PointerEvent) => {
      // Buttons over the picture stay buttons.
      if (event.button === 0 && (event.target as Element).closest('button') === null) {
        held.set(event.pointerId, place(event));
        current.setPointerCapture(event.pointerId);
      }
    };
    const move = (event: PointerEvent) => {
      const before = held.get(event.pointerId);
      if (before === undefined) {
        return;
      }
      const now = place(event);
      held.set(event.pointerId, now);
      const other = [...held].find(([id]) => id !== event.pointerId)?.[1];
      if (other === undefined) {
        setView((v) => pan(v, now.x - before.x, now.y - before.y));
        return;
      }
      const apart = (p: { x: number; y: number }) => Math.hypot(p.x - other.x, p.y - other.y);
      if (apart(before) > 0 && apart(now) > 0) {
        const factor = apart(now) / apart(before);
        setView((v) => zoomAt(v, (now.x + other.x) / 2, (now.y + other.y) / 2, factor));
      }
    };
    const up = (event: PointerEvent) => {
      held.delete(event.pointerId);
    };
    // React listens to the wheel passively: it could not keep the page from scrolling.
    current.addEventListener('wheel', wheel, { passive: false });
    current.addEventListener('pointerdown', down);
    current.addEventListener('pointermove', move);
    current.addEventListener('pointerup', up);
    current.addEventListener('pointercancel', up);
    return () => {
      held.clear();
      current.removeEventListener('wheel', wheel);
      current.removeEventListener('pointerdown', down);
      current.removeEventListener('pointermove', move);
      current.removeEventListener('pointerup', up);
      current.removeEventListener('pointercancel', up);
    };
  }, [element]);

  /** Returns whether the key was one of the zoom. */
  const onKey = (event: KeyboardEvent): boolean => {
    const change: ((v: View) => View) | undefined = {
      '+': (v: View) => zoomAt(v, 0.5, 0.5, keyStep),
      '=': (v: View) => zoomAt(v, 0.5, 0.5, keyStep),
      '-': (v: View) => zoomAt(v, 0.5, 0.5, 1 / keyStep),
      '0': () => wholeView,
      ArrowLeft: (v: View) => pan(v, keyPan, 0),
      ArrowRight: (v: View) => pan(v, -keyPan, 0),
      ArrowUp: (v: View) => pan(v, 0, keyPan),
      ArrowDown: (v: View) => pan(v, 0, -keyPan),
    }[event.key];
    if (change === undefined || event.ctrlKey || event.metaKey || event.altKey) {
      return false;
    }
    event.preventDefault();
    setView(change);
    return true;
  };
  return {
    view,
    transform: transformOf(view),
    onKey,
    reset: () => {
      setView(wholeView);
    },
  };
}
