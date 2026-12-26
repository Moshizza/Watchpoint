import { useT } from '@watchpoint/i18n';
import { useEffect, useRef, useState } from 'react';

import { useAlarms } from '../alarms/AlarmsContext.tsx';
import { isUnacknowledged } from '../alarms/model.ts';
import { useOperation } from '../app/context.tsx';
import { isWorking } from './focus.ts';

/**
 * "Follow new critical alarms" (spec SYN §8), per user and window, off by default. It never takes the plan away from
 * somebody working in it: then it only offers to go there.
 */
export function FollowAlarms({ onFollow }: { onFollow: (device: string) => void }) {
  const t = useT('app');
  const { live, me } = useAlarms();
  const { platform } = useOperation();
  const panel = new URLSearchParams(window.location.search).get('window') ?? 'main';
  const key = `synoptics.follow.${me ?? ''}.${panel}`;
  const [on, setOn] = useState(() => platform.storage.get(key) === 'true');
  const [offered, setOffered] = useState<string>();
  /** The alarms already there: only one that is new is followed. */
  const seen = useRef<Set<string>>(undefined);
  const lastInput = useRef(0);
  useEffect(() => {
    // Zooming with the wheel and a long drag are work too: the end of a drag and a move with a button down count.
    const used = (event: Event) => {
      if (event.type !== 'pointermove' || (event as PointerEvent).buttons > 0) {
        lastInput.current = Date.now();
      }
    };
    const inputs = ['pointerdown', 'pointermove', 'pointerup', 'keydown', 'wheel', 'touchmove'] as const;
    inputs.forEach((type) => window.addEventListener(type, used, true));
    return () => {
      inputs.forEach((type) => window.removeEventListener(type, used, true));
    };
  }, []);
  useEffect(() => {
    if (!live.ready) {
      return;
    }
    const critical = [...live.items.values()].filter((a) => a.band === 'critical' && isUnacknowledged(a));
    const fresh = critical.filter((a) => seen.current?.has(a.id) === false);
    seen.current = new Set([...(seen.current ?? []), ...critical.map((a) => a.id)]);
    const device = fresh.sort((a, b) => b.raisedAt.localeCompare(a.raisedAt)).find((a) => a.device !== null)?.device;
    if (!on || device === null || device === undefined) {
      return;
    }
    if (isWorking(document, lastInput.current, Date.now())) {
      setOffered(device);
    } else {
      setOffered(undefined);
      onFollow(device);
    }
  }, [live.ready, live.items, on, onFollow]);
  return (
    <>
      <label className="flex items-center gap-1 text-sm">
        <input
          type="checkbox"
          checked={on}
          onChange={(event) => {
            setOn(event.target.checked);
            setOffered(undefined);
            platform.storage.set(key, String(event.target.checked));
          }}
        />
        {t('synoptics.follow')}
      </label>
      {offered === undefined ? null : (
        <span role="status" className="flex items-center gap-1 text-sm">
          {t('synoptics.newCritical')}
          <button
            type="button"
            className="rounded border border-wp-border px-2"
            onClick={() => {
              setOffered(undefined);
              onFollow(offered);
            }}
          >
            {t('synoptics.show')}
          </button>
        </span>
      )}
    </>
  );
}
