import { useOperation } from '@watchpoint/operation';
import { useCallback, useMemo, useState } from 'react';
import type { Aids } from './snapping.ts';

/** What a person chose for placing elements; kept on the workstation, since a plan has no place for it. */
export interface AidSettings {
  readonly grid: boolean;
  readonly size: number;
  readonly snap: boolean;
}

const usual: AidSettings = { grid: false, size: 20, snap: true };

export const aidsKey = (userId: string) => `config.synoptics.aids.${userId}`;

const isSize = (value: unknown): value is number => typeof value === 'number' && value >= 1 && value <= 10_000;

/** What was kept, field by field: what cannot be read is as usual. */
function read(text: string | null | undefined): AidSettings {
  try {
    const kept = JSON.parse(text ?? '{}') as Partial<Record<keyof AidSettings, unknown>> | null;
    return {
      grid: kept?.grid === true,
      size: isSize(kept?.size) ? kept.size : usual.size,
      snap: kept?.snap !== false,
    };
  } catch {
    return usual;
  }
}

export function useAids() {
  const { platform, auth } = useOperation();
  const key = aidsKey(auth.session?.user?.id ?? 'anonymous');
  const [settings, setSettings] = useState(() => read(platform.storage.get(key)));
  const change = useCallback(
    (to: Partial<AidSettings>) => {
      setSettings((before) => {
        const next = { ...before, ...to };
        if (!isSize(next.size)) {
          return before;
        }
        platform.storage.set(key, JSON.stringify(next));
        return next;
      });
    },
    [platform, key],
  );
  const aids = useMemo<Aids>(
    () => ({ snap: settings.snap, grid: settings.grid ? settings.size : undefined }),
    [settings],
  );
  return { settings, aids, change };
}
