import { useOperation } from '@watchpoint/operation';
import { useCallback, useMemo, useState } from 'react';
import type { PlanDocument } from './document.ts';
import type { Aids } from './snapping.ts';

/** What a person chose for placing elements; kept on the workstation, since a plan has no place for it. */
export interface AidSettings {
  readonly grid: boolean;
  readonly size: number;
  readonly snap: boolean;
  /** The columns and rows of a dashboard, which are its own: there unless somebody does not want them. */
  readonly columns?: boolean;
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
      ...(kept?.columns === false ? { columns: false } : {}),
    };
  } catch {
    return usual;
  }
}

/** The columns and rows a plan has itself. */
export function columnsOf({ canvas, grid }: PlanDocument): { x: number; y: number } | undefined {
  const { columns, rowHeight } = (grid ?? {}) as { columns?: unknown; rowHeight?: unknown };
  return typeof columns === 'number' && columns > 0 && typeof rowHeight === 'number' && rowHeight > 0
    ? { x: canvas.width / columns, y: rowHeight }
    : undefined;
}

export function useAids(document: PlanDocument) {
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
  const { x, y } = columnsOf(document) ?? {};
  const aids = useMemo<Aids>(
    () => ({
      snap: settings.snap,
      grid:
        x !== undefined && y !== undefined
          ? settings.columns === false
            ? undefined
            : { x, y }
          : settings.grid
            ? settings.size
            : undefined,
    }),
    [settings, x, y],
  );
  return { settings, aids, change, ofPlan: x !== undefined };
}
