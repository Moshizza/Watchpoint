import { useEffect, useMemo, useRef, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import type { IdleState, IdleStore, OperationPlatform } from '../platform.ts';
import { useSession } from './useSession.ts';

const checkMs = 1_000;
/** A last input this far in the future means that the clock was changed: how long nobody was here is not known. */
const futureMs = 5_000;
/** The computer said that it goes to sleep and did not: the screen comes back after this many checks. */
const awakeChecks = 10;
const inputs = ['pointerdown', 'pointermove', 'keydown', 'wheel'] as const;

const stateKey = (userKey: string) => `wp.${userKey}.idle`;

function parse(text: string | null): IdleState | undefined {
  try {
    const value = JSON.parse(text ?? 'null') as Partial<IdleState> | null;
    return typeof value?.last === 'number' && typeof value.locked === 'boolean'
      ? { last: value.last, locked: value.locked }
      : undefined;
  } catch {
    return undefined;
  }
}

/** The idle state in the storage that all tabs of a browser share; the `storage` event tells the others. */
export function storageIdleStore(storage: OperationPlatform['storage']): IdleStore {
  const read = (userKey: string) => parse(storage.get(stateKey(userKey)));
  const write = (userKey: string, state: IdleState) => {
    storage.set(stateKey(userKey), JSON.stringify(state));
    return state;
  };
  return {
    load: (userKey) => Promise.resolve(read(userKey)),
    input(userKey, at) {
      if (read(userKey)?.locked === false) {
        write(userKey, { last: at, locked: false });
      }
    },
    lock(userKey, last) {
      const now = read(userKey);
      return Promise.resolve(
        now !== undefined && !now.locked && now.last > last ? now : write(userKey, { last, locked: true }),
      );
    },
    open(userKey, at) {
      write(userKey, { last: at, locked: false });
      return Promise.resolve();
    },
    subscribe(userKey, listener) {
      const handler = (event: StorageEvent) => {
        const state = event.key === stateKey(userKey) ? parse(event.newValue) : undefined;
        if (state !== undefined) {
          listener(state);
        }
      };
      window.addEventListener('storage', handler);
      return () => {
        window.removeEventListener('storage', handler);
      };
    },
  };
}

export const idleStoreOf = (platform: OperationPlatform): IdleStore =>
  platform.idle ?? storageIdleStore(platform.storage);

/** Whether nobody was here for longer than the person's idle time. The clock says so, never a timer: timers stand still in the sleep. */
export function expired(state: IdleState, idleSeconds: number | null | undefined, now: number): boolean {
  return typeof idleSeconds === 'number' && (now - state.last >= idleSeconds * 1_000 || state.last - now > futureMs);
}

export type IdleView = 'unknown' | 'open' | 'locked' | 'asleep';

/**
 * Whether the screen of the signed-in person is locked (spec UIO §4.2). `unknown`: not known yet, nothing may be shown; `asleep`: the
 * computer goes to sleep, nothing is shown until the clock was looked at after it.
 */
export function useIdle(): { view: IdleView; open(): void } {
  const { auth, platform } = useOperation();
  const store = useMemo(() => idleStoreOf(platform), [platform]);
  const session = useSession();
  const user = session === undefined ? undefined : (session.user?.id ?? 'anonymous');
  const [known, setKnown] = useState<{ user: string; locked: boolean }>();
  const [asleep, setAsleep] = useState(false);
  const opened = useRef<() => void>(() => undefined);

  useEffect(() => {
    if (user === undefined) {
      return undefined;
    }
    let ended = false;
    let state: IdleState | undefined;
    let written = 0;
    let sleeping: number | undefined;
    const take = (next: IdleState) => {
      if (!ended) {
        state = next;
        setKnown((was) => (was?.user === user && was.locked === next.locked ? was : { user, locked: next.locked }));
      }
    };
    /** Locks when the time is over; `true` when it did so now. */
    const check = (): boolean => {
      if (state === undefined || state.locked || !expired(state, auth.session?.idleLock?.seconds, Date.now())) {
        return false;
      }
      const { last } = state;
      take({ last, locked: true });
      // Another window may have had an input that this one was not told of yet: then the answer opens it again.
      void store.lock(user, last).then(take, () => undefined);
      return true;
    };
    const wake = () => {
      check();
      sleeping = undefined;
      setAsleep(false);
    };

    const start = async () => {
      const kept = await store.load(user).catch(() => undefined);
      if (ended) {
        return;
      }
      if (kept !== undefined) {
        take(expired(kept, auth.session?.idleLock?.seconds, Date.now()) ? { ...kept, locked: true } : kept);
        if (state?.locked === true && !kept.locked) {
          void store.lock(user, kept.last).then(take, () => undefined);
        }
        return;
      }
      // Nothing is known of the time before this page: open only for who has just signed in here.
      const now = Date.now();
      if (auth.session?.restored === true && typeof auth.session.idleLock?.seconds === 'number') {
        take({ last: now, locked: true });
        void store.lock(user, now).catch(() => undefined);
      } else {
        take({ last: now, locked: false });
        void store.open(user, now).catch(() => undefined);
      }
    };
    const unsubscribe = store.subscribe(user, take);
    void start();

    let pointer: string | undefined;
    /** Browsers also tell of a move when the page moved under a pointer that lies still, and when a window comes under it. */
    const movedReally = (event: MouseEvent) => {
      const before = pointer;
      pointer = `${event.screenX},${event.screenY}`;
      return before !== undefined && before !== pointer;
    };
    const onInput = (event: Event) => {
      if (event.type === 'pointermove' && !movedReally(event as MouseEvent)) {
        return;
      }
      if (check()) {
        // The first touch after the idle time comes from nobody knows whom: it does nothing but lock.
        event.stopImmediatePropagation();
        if (event.cancelable) {
          event.preventDefault();
        }
        return;
      }
      if (state === undefined || state.locked) {
        return;
      }
      const now = Date.now();
      state = { last: now, locked: false };
      if (now - written >= checkMs) {
        written = now;
        store.input(user, now);
      }
    };
    const onTick = () => {
      check();
      if (sleeping !== undefined && --sleeping <= 0) {
        wake();
      }
    };
    const onSeen = () => void check();
    const timer = setInterval(onTick, checkMs);
    for (const name of inputs) {
      window.addEventListener(name, onInput, { capture: true, passive: name === 'wheel' });
    }
    document.addEventListener('visibilitychange', onSeen);
    window.addEventListener('focus', onSeen);
    window.addEventListener('pageshow', onSeen);
    const noPower = store.onPower?.((awake) => {
      if (awake) {
        wake();
      } else {
        sleeping = awakeChecks;
        setAsleep(true);
      }
    });
    opened.current = () => {
      const now = Date.now();
      take({ last: now, locked: false });
      void store.open(user, now).catch(() => undefined);
    };
    return () => {
      ended = true;
      opened.current = () => undefined;
      unsubscribe();
      noPower?.();
      clearInterval(timer);
      for (const name of inputs) {
        window.removeEventListener(name, onInput, { capture: true });
      }
      document.removeEventListener('visibilitychange', onSeen);
      window.removeEventListener('focus', onSeen);
      window.removeEventListener('pageshow', onSeen);
    };
  }, [auth, store, user]);

  const [open] = useState(() => () => {
    opened.current();
  });
  // An account that never locks has no lock, also not one from before that was set.
  const never = session?.idleLock?.seconds === null;
  const view =
    known === undefined || known.user !== user
      ? 'unknown'
      : known.locked && !never
        ? 'locked'
        : asleep
          ? 'asleep'
          : 'open';
  return { view, open };
}
