import { useLiveSubscription } from '@watchpoint/live';
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useOperation } from '../app/context.tsx';

/** What comes up on the screen of this person (topic `popups`, API §8.5); what it is about is in the data of its kind. */
export interface Popup {
  kind: string;
  id: string;
  /** Why it came up, the same from every node: closed here, it comes again for another occasion only. */
  occasion: string;
}

interface PopupItem extends Popup {
  removed: boolean;
  /** Older than the start of the node: kept when it was on the screen, not opened. */
  restored: boolean;
}

export const decodePopup = (raw: readonly unknown[]): PopupItem => ({
  kind: String(raw[0]),
  id: String(raw[1]),
  occasion: String(raw[2]),
  removed: raw[3] === true,
  restored: raw[4] === true,
});

const subjectOf = (popup: Popup) => `${popup.kind}/${popup.id}`;
const keyOf = (popup: Popup) => `${subjectOf(popup)}/${popup.occasion}`;

/** In kiosk mode nobody may be there to close anything (DSK §12). */
export const kioskCloseMs = 60_000;

interface PopupsValue {
  readonly up: readonly Popup[];
  close(popups: readonly Popup[]): void;
}

const PopupsContext = createContext<PopupsValue>({ up: [], close: () => undefined });

/** The popups of one kind, in the order they came, and how to close them on this screen. */
export function usePopups(kind: string): PopupsValue {
  const { up, close } = useContext(PopupsContext);
  return useMemo(() => ({ up: up.filter((popup) => popup.kind === kind), close }), [up, close, kind]);
}

/**
 * The one subscription to what comes up (UIO §9.2). What was open before the page was loaded stays closed; what came while the connection was away comes up when it is back.
 * A window with a panel alone shows none: the window with the shell does.
 */
export function PopupsProvider({ children }: { children: ReactNode }) {
  const { layout, platform } = useOperation();
  const [up, setUp] = useState<readonly Popup[]>([]);
  // The occasions of this page that need no card any more: closed, or not for this screen.
  const done = useRef(new Set<string>());
  // The occasions that were on this screen.
  const had = useRef(new Set<string>());
  const loaded = useRef(false);
  const pending = useRef<PopupItem[]>([]);

  const take = useCallback((popup: PopupItem) => {
    const key = keyOf(popup);
    if (popup.restored && !had.current.has(key)) {
      done.current.add(key);
    }
    if (done.current.has(key)) {
      return false;
    }
    had.current.add(key);
    return true;
  }, []);
  useLiveSubscription<PopupItem, PopupItem>('popups', layout === 'panel' ? undefined : {}, {
    onSnapshot: (items, _sequence, complete) => {
      pending.current.push(...items);
      if (!complete) {
        return;
      }
      const open = pending.current;
      pending.current = [];
      if (!loaded.current) {
        loaded.current = true;
        for (const popup of open) {
          done.current.add(keyOf(popup));
        }
      }
      setUp(open.filter(take));
    },
    onDelta: (popup) => {
      const shown = !popup.removed && take(popup);
      setUp((previous) => {
        const others = previous.filter((other) => subjectOf(other) !== subjectOf(popup));
        return shown ? [...others, popup] : others.length === previous.length ? previous : others;
      });
    },
    onResync: () => {
      pending.current = [];
      setUp([]);
    },
    decodeSnapshotItem: decodePopup,
    decodeDeltaItem: decodePopup,
  });

  const close = useCallback((popups: readonly Popup[]) => {
    const keys = new Set(popups.map(keyOf));
    for (const key of keys) {
      done.current.add(key);
    }
    setUp((previous) => {
      const rest = previous.filter((popup) => !keys.has(keyOf(popup)));
      return rest.length === previous.length ? previous : rest;
    });
  }, []);

  const kiosk = platform.kiosk === true;
  const timers = useRef(new Map<string, ReturnType<typeof setTimeout>>());
  useEffect(() => {
    if (!kiosk) {
      return;
    }
    for (const popup of up) {
      const key = keyOf(popup);
      if (!timers.current.has(key)) {
        timers.current.set(
          key,
          setTimeout(() => {
            timers.current.delete(key);
            close([popup]);
          }, kioskCloseMs),
        );
      }
    }
  }, [kiosk, up, close]);
  useEffect(() => {
    const running = timers.current;
    return () => {
      for (const timer of running.values()) {
        clearTimeout(timer);
      }
      running.clear();
    };
  }, []);

  const value = useMemo(() => ({ up, close }), [up, close]);
  return <PopupsContext.Provider value={value}>{children}</PopupsContext.Provider>;
}
