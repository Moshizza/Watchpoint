import { useT } from '@watchpoint/i18n';
import { AlertTriangle, CircleCheck, Info, LoaderCircle, OctagonX, X, type LucideIcon } from 'lucide-react';
import { useId, type ReactNode } from 'react';
import { cn } from '../utils.ts';
import { IconButton } from './Button.tsx';

export interface CardProps {
  title?: ReactNode;
  /** Buttons beside the title. */
  actions?: ReactNode;
  children?: ReactNode;
  className?: string;
}

/** A part of a page on its own area. */
export function Card({ title, actions, children, className }: CardProps) {
  const titleId = useId();
  return (
    <section
      aria-labelledby={title === undefined ? undefined : titleId}
      className={cn('flex flex-col gap-3 rounded-lg border border-wp-border bg-wp-surface p-4 shadow', className)}
    >
      {(title !== undefined || actions !== undefined) && (
        <header className="flex flex-wrap items-center justify-between gap-2">
          <h2 id={titleId} className="text-base font-semibold">
            {title}
          </h2>
          {actions !== undefined && <div className="flex flex-wrap gap-2">{actions}</div>}
        </header>
      )}
      {children}
    </section>
  );
}

/** A short fact beside something: a count, a kind. Never a state or a priority: `StateBadge`, `PriorityBadge`. */
export function Badge({ icon, children, className }: { icon?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <span
      className={cn(
        'inline-flex items-center gap-1.5 rounded-chip bg-wp-surface-raised px-2.5 py-0.5 text-xs font-semibold text-wp-text [&>svg]:size-3.5',
        className,
      )}
    >
      {icon}
      {children}
    </span>
  );
}

export type MessageTone = 'info' | 'success' | 'warning' | 'error';

/** An error is something that does not work, so it has the colours of a fault: red belongs to alarms. */
const tones: Record<MessageTone, { Icon: LucideIcon; area: string; sign: string }> = {
  info: { Icon: Info, area: 'border-wp-control bg-wp-surface-raised text-wp-text', sign: 'text-wp-accent' },
  success: {
    Icon: CircleCheck,
    area: 'border-wp-state-normal bg-wp-state-normal-bg text-wp-state-normal-fg',
    sign: '',
  },
  warning: {
    Icon: AlertTriangle,
    area: 'border-wp-state-warning bg-wp-state-warning-bg text-wp-state-warning-fg',
    sign: '',
  },
  error: { Icon: OctagonX, area: 'border-wp-state-fault bg-wp-state-fault-bg text-wp-state-fault-fg', sign: '' },
};

export interface MessageProps {
  tone?: MessageTone;
  title?: ReactNode;
  children?: ReactNode;
  /** Buttons that answer it. */
  actions?: ReactNode;
  onClose?: () => void;
  className?: string;
  testId?: string;
}

/** Something the user should know, in the place it is about. An error is read out at once, the others when there is time. */
export function Message({ tone = 'info', title, children, actions, onClose, className, testId }: MessageProps) {
  const t = useT('app');
  const { Icon, area, sign } = tones[tone];
  return (
    <div
      role={tone === 'error' ? 'alert' : 'status'}
      data-testid={testId}
      data-tone={tone}
      className={cn('flex items-start gap-3 rounded border px-4 py-3 text-sm', area, className)}
    >
      <Icon className={cn('mt-0.5 size-5 shrink-0', sign)} aria-hidden="true" />
      <div className="flex min-w-0 flex-1 flex-col gap-1 text-wp-text">
        {title !== undefined && <p className="font-semibold">{title}</p>}
        {children}
        {actions !== undefined && <div className="mt-1 flex flex-wrap gap-2">{actions}</div>}
      </div>
      {onClose !== undefined && (
        <IconButton label={t('dialog.close')} variant="quiet" size="sm" onClick={onClose} className="-my-1 -me-2">
          <X aria-hidden="true" />
        </IconButton>
      )}
    </div>
  );
}

/** What a list says that has nothing to show, and what to do about it. */
export function Empty(props: { icon?: ReactNode; title: ReactNode; children?: ReactNode; actions?: ReactNode }) {
  return (
    <div className="flex flex-col items-center gap-2 px-4 py-10 text-center text-sm">
      {props.icon !== undefined && (
        <span className="text-wp-text-muted [&>svg]:size-8" aria-hidden="true">
          {props.icon}
        </span>
      )}
      <p className="text-base font-semibold">{props.title}</p>
      {props.children !== undefined && <div className="max-w-prose text-wp-text-muted">{props.children}</div>}
      {props.actions !== undefined && <div className="mt-2 flex flex-wrap justify-center gap-2">{props.actions}</div>}
    </div>
  );
}

/** Something is on its way. */
export function Loading({ label, className }: { label?: string; className?: string }) {
  const t = useT('common');
  return (
    <div
      role="status"
      className={cn('flex items-center justify-center gap-2 py-6 text-sm text-wp-text-muted', className)}
    >
      <LoaderCircle className="size-5 animate-spin motion-reduce:animate-none" aria-hidden="true" />
      <span>{label ?? t('loading')}</span>
    </div>
  );
}
