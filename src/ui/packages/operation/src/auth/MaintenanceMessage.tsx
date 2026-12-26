import { useApiQuery } from '@watchpoint/api-client/react';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useEffect } from 'react';

/** How often a client that waits for the end of a maintenance asks for it (MNT §5.4). */
export const maintenancePollMs = 30_000;

/** The active maintenance of the whole site, as `GET /system/status` and the error `maintenance.active` say it. */
export interface ActiveMaintenance {
  startedBy?: string | null;
  reason?: string | null;
  expectedEnd?: string | null;
}

/**
 * The full page an operator sees during the maintenance of the whole site (spec UIO §4.1): who, why, until when. It asks
 * for the end by itself and calls `onOver`. Who keeps access during a maintenance reaches the sign-in form from here.
 */
export function MaintenanceMessage(props: {
  /** What the refused sign-in said; nothing when a running session was closed. */
  known: ActiveMaintenance | undefined;
  onOver(): void;
  onSignIn(): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const { onOver } = props;
  // The site says its time zone only to who is signed in.
  const { timeZone } = Intl.DateTimeFormat().resolvedOptions();
  const status = useApiQuery<{ maintenance: ActiveMaintenance | null }>('/api/v1/system/status', undefined, {
    refetchInterval: maintenancePollMs,
    refetchIntervalInBackground: true,
    gcTime: 0,
  });
  const over = status.data !== undefined && status.data.maintenance === null;
  useEffect(() => {
    if (over) {
      onOver();
    }
  }, [over, onOver]);

  const { startedBy, reason, expectedEnd } = status.data?.maintenance ?? props.known ?? {};
  return (
    <main
      data-testid="maintenance-message"
      className="flex min-h-screen flex-col items-center justify-center gap-2 bg-wp-bg p-8 text-wp-text"
    >
      <h1 className="text-2xl font-semibold">{t('signIn.maintenance.title')}</h1>
      {startedBy ? <p>{t('signIn.maintenance.initiator', { startedBy })}</p> : null}
      {reason ? <p>{t('signIn.maintenance.reason', { reason })}</p> : null}
      {expectedEnd ? (
        <p>
          {t('signIn.maintenance.expectedEnd', {
            expectedEnd: formatDateTime(expectedEnd, { culture, timeZone, style: 'short' }),
          })}
        </p>
      ) : null}
      <button
        type="button"
        className="mt-4 rounded-md border border-wp-border px-4 py-2 focus:outline-none focus:ring-2 focus:ring-wp-accent"
        onClick={props.onSignIn}
      >
        {t('signIn.maintenance.otherAccount')}
      </button>
    </main>
  );
}
