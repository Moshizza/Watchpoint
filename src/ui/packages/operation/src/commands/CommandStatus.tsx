import { useCulture } from '@watchpoint/i18n';
import { Button, cn } from '@watchpoint/ui';
import type { CommandItem, CommandState } from './model.ts';
import { useOperationText } from './text.ts';

/** The inline label of a state (UIO §10.1): `Sending… → Queued → Sent → Succeeded ✓ → Verified ✓✓`… */
const labels: Record<CommandState, { key: string; mark: string; tone: 'busy' | 'ok' | 'bad' | 'warn' }> = {
  requested: { key: 'commands.status.sending', mark: '', tone: 'busy' },
  awaitingApproval: { key: 'commands.status.waitingApproval', mark: '', tone: 'busy' },
  queued: { key: 'commands.status.queued', mark: '', tone: 'busy' },
  dispatched: { key: 'commands.status.sent', mark: '', tone: 'busy' },
  succeeded: { key: 'commands.status.succeeded', mark: '✓', tone: 'ok' },
  verified: { key: 'commands.status.verified', mark: '✓✓', tone: 'ok' },
  failed: { key: 'commands.status.failed', mark: '✗', tone: 'bad' },
  timedOut: { key: 'commands.status.timedOut', mark: '✗', tone: 'bad' },
  rejected: { key: 'commands.status.rejected', mark: '✗', tone: 'bad' },
  unverified: { key: 'commands.status.unverified', mark: '⚠', tone: 'warn' },
  expired: { key: 'commands.status.expired', mark: '✗', tone: 'bad' },
  cancelled: { key: 'commands.status.cancelled', mark: '', tone: 'warn' },
};

/** What did not work is a fault, not an alarm. */
const tones = {
  busy: '',
  ok: 'bg-wp-state-normal-bg text-wp-state-normal-fg',
  bad: 'bg-wp-state-fault-bg text-wp-state-fault-fg',
  warn: 'bg-wp-state-warning-bg text-wp-state-warning-fg',
};

export interface CommandStatusProps {
  /** The command as the live topic last showed it; absent while the request is on its way. */
  item: CommandItem | undefined;
  /** A state known without the item (e.g. a child of a command group). */
  state?: CommandState;
  /** Shown for a four-eyes command while it waits (UIO-U-077). */
  onCancel?: () => void;
  className?: string;
}

/** Inline status of one command, with the translated failure reason and the four-eyes hint (UIO §10.1). */
export function CommandStatus({ item, state: knownState, onCancel, className }: CommandStatusProps) {
  const { t, failureText } = useOperationText();
  const { culture } = useCulture();
  const state: CommandState = knownState ?? item?.state ?? 'requested';
  const label = labels[state];
  const status = t(label.key);
  const reason = item?.failure != null ? failureText(item.failure) : '';
  const text = reason === '' ? status : t('commands.status.withReason', { status, reason });
  return (
    <span
      data-testid="command-status"
      data-state={state}
      className={cn('inline-flex flex-wrap items-center gap-2 text-xs', className)}
    >
      <span role="status" className={cn(label.tone !== 'busy' && 'rounded-chip px-2 py-0.5', tones[label.tone])}>
        {text}
        {label.mark === '' ? null : <span aria-hidden="true"> {label.mark}</span>}
      </span>
      {state === 'awaitingApproval' && item?.approvalExpiresAt != null ? (
        <span data-testid="approval-hint" className="text-wp-text-muted">
          {t('commands.approval.hint', { time: new Date(item.approvalExpiresAt).toLocaleTimeString(culture) })}
        </span>
      ) : null}
      {state === 'awaitingApproval' && onCancel !== undefined ? (
        <Button size="sm" data-testid="command-cancel" onClick={onCancel}>
          {t('commands.approval.cancel')}
        </Button>
      ) : null}
    </span>
  );
}
