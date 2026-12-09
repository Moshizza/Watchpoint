import { overallStateOrder, type OverallState as LiveState } from '@watchpoint/model';
import type { OverallState as BadgeState } from '@watchpoint/ui';

/** The UI badge uses kebab-case state names (`normal-active`); live data uses camelCase. */
export function toBadgeState(state: string | null | undefined): BadgeState {
  const kebab = (state ?? 'unknown').replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`);
  return (
    (
      ['alarm', 'fault', 'warning', 'normal-active', 'normal', 'maintenance', 'disabled', 'offline', 'unknown'] as const
    ).find((known) => known === kebab) ?? 'unknown'
  );
}

export const knownStates: readonly LiveState[] = overallStateOrder;
