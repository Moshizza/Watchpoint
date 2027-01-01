import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { RefreshCw, WifiOff } from 'lucide-react';
import { cn } from '../utils.ts';

export type ConnectionStatus = 'connected' | 'connecting' | 'reconnecting' | 'disconnected';

export interface ConnectionBannerProps {
  status: ConnectionStatus;
  lastUpdateAt?: Date | string;
  /** The zone `lastUpdateAt` is shown in; the browser's by default. */
  timeZone?: string;
  /** Says why, in place of the status; also while connected, when something is worth a word. */
  message?: string;
  className?: string;
}

export function ConnectionBanner({
  status,
  lastUpdateAt,
  timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone,
  message,
  className,
}: ConnectionBannerProps) {
  const t = useT('app');
  const { culture } = useCulture();

  if (status === 'connected' && message === undefined) {
    return null;
  }

  const lastUpdateFormatted = lastUpdateAt
    ? formatDateTime(lastUpdateAt, { culture, timeZone, style: 'short' })
    : undefined;

  return (
    <div
      role={status === 'connected' ? 'status' : 'alert'}
      data-testid="connection-banner"
      data-status={status}
      className={cn(
        'w-full py-2 px-4 flex items-center justify-between text-sm font-semibold',
        status === 'disconnected' && 'bg-wp-state-fault-bg text-wp-state-fault-fg border-b border-wp-state-fault',
        (status === 'reconnecting' || status === 'connected') &&
          'bg-wp-state-warning-bg text-wp-state-warning-fg border-b border-wp-state-warning',
        status === 'connecting' && 'bg-wp-surface-raised text-wp-text-muted border-b border-wp-border',
        className,
      )}
    >
      <div className="flex items-center gap-2">
        {status === 'disconnected' && <WifiOff className="w-4 h-4 shrink-0" aria-hidden="true" />}
        {status === 'reconnecting' && (
          <RefreshCw className="w-4 h-4 shrink-0 animate-spin motion-reduce:animate-none" aria-hidden="true" />
        )}
        {status === 'connecting' && (
          <RefreshCw className="w-4 h-4 shrink-0 animate-spin motion-reduce:animate-none" aria-hidden="true" />
        )}
        <span>{message ?? t(`connection.${status}`)}</span>
      </div>

      {lastUpdateFormatted && status !== 'connected' && (
        <span className="text-xs">{t('connection.lastUpdateAt', { time: lastUpdateFormatted })}</span>
      )}
    </div>
  );
}
