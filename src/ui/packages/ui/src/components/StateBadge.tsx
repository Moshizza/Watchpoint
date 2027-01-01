import { useT } from '@watchpoint/i18n';
import { AlertTriangle, Ban, Check, CircleDashed, OctagonX, PowerOff, Wrench, Zap } from 'lucide-react';
import type { ComponentProps, ElementType } from 'react';
import { cn } from '../utils.ts';

export type OverallState =
  'alarm' | 'fault' | 'warning' | 'normal-active' | 'normal' | 'maintenance' | 'disabled' | 'offline' | 'unknown';

/** The only sign that is filled: one finds it first, also without colour. */
function AlarmSign(props: ComponentProps<'svg'>) {
  return (
    <svg viewBox="0 0 24 24" fill="currentColor" {...props}>
      <path
        fillRule="evenodd"
        d="M12 1a11 11 0 1 1 0 22a11 11 0 0 1 0-22M10.6 7v6a1.4 1.4 0 0 0 2.8 0V7a1.4 1.4 0 0 0-2.8 0M12 15.8a1.6 1.6 0 1 0 0 3.2a1.6 1.6 0 0 0 0-3.2"
      />
    </svg>
  );
}

/** A form of its own for each state, the same as on a plan (spec SYN §7.1): several share a colour, or nearly. */
export const STATE_ICONS: Record<OverallState, ElementType> = {
  alarm: AlarmSign,
  fault: OctagonX,
  warning: AlertTriangle,
  'normal-active': Zap,
  normal: Check,
  maintenance: Wrench,
  disabled: Ban,
  offline: PowerOff,
  unknown: CircleDashed,
};

/** As the skin writes a state in a list: coloured text, on a tint, or on the full colour. */
const chips: Record<OverallState, string> = {
  alarm: 'bg-wp-state-alarm-chip-bg text-wp-state-alarm-chip-fg px-(--wp-chip-pad)',
  fault: 'bg-wp-state-fault-chip-bg text-wp-state-fault-chip-fg px-(--wp-chip-pad)',
  warning: 'bg-wp-state-warning-chip-bg text-wp-state-warning-chip-fg px-(--wp-chip-pad)',
  'normal-active': 'bg-wp-state-normal-active-chip-bg text-wp-state-normal-active-chip-fg px-(--wp-chip-pad)',
  maintenance: 'bg-wp-state-maintenance-chip-bg text-wp-state-maintenance-chip-fg px-(--wp-chip-pad)',
  disabled: 'bg-wp-state-disabled-chip-bg text-wp-state-disabled-chip-fg px-(--wp-chip-pad)',
  offline: 'bg-wp-state-offline-chip-bg text-wp-state-offline-chip-fg px-(--wp-chip-pad)',
  unknown: 'bg-wp-state-unknown-chip-bg text-wp-state-unknown-chip-fg px-(--wp-chip-pad)',
  // Nothing to do: it must not call for the eye in a long list.
  normal: 'text-wp-text-muted px-(--wp-chip-pad)',
};

/** The sign alone; `normal` is a quiet dot, so that a long list stays calm. */
const signs: Record<OverallState, string> = {
  alarm: 'text-wp-state-alarm',
  fault: 'text-wp-state-fault',
  warning: 'text-wp-state-warning',
  'normal-active': 'text-wp-state-normal-active',
  maintenance: 'text-wp-state-maintenance',
  disabled: 'text-wp-state-disabled',
  offline: 'text-wp-state-offline',
  unknown: 'text-wp-state-unknown',
  normal: 'text-wp-state-normal',
};

export interface StateBadgeProps {
  state: OverallState;
  showText?: boolean;
  className?: string;
}

export function StateBadge({ state, showText = true, className }: StateBadgeProps) {
  const t = useT('common');
  const Icon = STATE_ICONS[state] ?? CircleDashed;
  const label = t(`states.${state}`);

  return (
    <span
      role="status"
      aria-label={label}
      data-testid="state-badge"
      data-state={state}
      className={cn(
        'inline-flex items-center gap-1.5 rounded-chip py-0.5 text-sm font-semibold select-none',
        chips[state] ?? chips.unknown,
        className,
      )}
    >
      <Icon className="size-4 shrink-0" aria-hidden="true" />
      {showText && <span>{label}</span>}
    </span>
  );
}

export interface StateDotProps {
  state: OverallState;
  className?: string;
}

/** A state where there is no room for its word; the word is read out, and stands beside it or near. */
export function StateDot({ state, className }: StateDotProps) {
  const t = useT('common');
  const Icon = STATE_ICONS[state] ?? CircleDashed;
  return (
    <span
      role="status"
      aria-label={t(`states.${state}`)}
      data-testid="state-dot"
      data-state={state}
      className={cn(
        'inline-flex size-3.5 shrink-0 items-center justify-center',
        signs[state] ?? signs.unknown,
        className,
      )}
    >
      {state === 'normal' ? (
        <span className="size-2 rounded-full bg-current" />
      ) : (
        <Icon className="size-full" strokeWidth={2.75} aria-hidden="true" />
      )}
    </span>
  );
}

export type PriorityBand = 'critical' | 'high' | 'medium' | 'low' | 'info';

/** How many of the four bars are full, and their colour. */
const bands: Record<PriorityBand, { full: number; bar: string }> = {
  critical: { full: 4, bar: 'bg-wp-prio-critical' },
  high: { full: 3, bar: 'bg-wp-prio-high' },
  medium: { full: 2, bar: 'bg-wp-prio-medium' },
  low: { full: 1, bar: 'bg-wp-prio-low' },
  info: { full: 0, bar: 'bg-wp-prio-info' },
};

export interface PriorityBadgeProps {
  band: PriorityBand;
  /** Without the word it is only for places where the word is beside it; screen readers get it always. */
  showText?: boolean;
  className?: string;
}

/** The bars of a priority without its word, which then stands beside them; a band the site has made itself has none full. */
export function PriorityBars({ band, className }: { band: string; className?: string }) {
  const { full, bar } = bands[band as PriorityBand] ?? bands.info;
  return (
    <span aria-hidden="true" className={cn('inline-flex h-4 shrink-0 items-end gap-0.5', className)}>
      {['h-1/4', 'h-2/4', 'h-3/4', 'h-full'].map((height, index) => (
        <span key={height} className={cn('w-0.75 rounded-[1px]', height, bar, index >= full && 'opacity-30')} />
      ))}
    </span>
  );
}

/** A priority: bars that rise, and its word. So "high" is not taken for a fault, which has the same colour and a cross. */
export function PriorityBadge({ band, showText = true, className }: PriorityBadgeProps) {
  const t = useT('app');
  const label = t(`alarms.bands.${band}`);
  return (
    <span
      data-testid="priority-badge"
      data-band={band}
      className={cn('inline-flex items-center gap-2 text-sm font-semibold', className)}
    >
      <PriorityBars band={band} />
      <span className={showText ? undefined : 'sr-only'}>{label}</span>
    </span>
  );
}
