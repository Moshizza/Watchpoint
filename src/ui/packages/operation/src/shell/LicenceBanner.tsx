import { useT } from '@watchpoint/i18n';
import { isoOf, useLiveSubscription } from '@watchpoint/live';
import { BareButton } from '@watchpoint/ui';
import { Info, ShieldAlert } from 'lucide-react';
import { useState } from 'react';
import { useSiteTime } from '../shared/siteTime.ts';

/** The codes the `system` topic shows (LIC §11); a licensed or not yet known site shows none. */
const codes = ['trial', 'trialEnding', 'termEnding', 'grace', 'restricted', 'unlicensed'];

/** The codes a node shows about its place in the cluster (CLU §10) and about an event log that records nothing (HST §7.5). */
const clusterCodes = ['drainedAlone', 'eventLogFull', 'eventLogNotWriting'];

/** What the `system` topic says to everybody on this node. */
export interface SystemCodes {
  readonly licence?: string;
  /** The date the licence banner is about. */
  readonly licenceUntil?: string;
  readonly cluster?: string;
}

// SystemStateDto as sent: node id, name, version, maintenance, licence banner, cluster alert, date of the licence banner.
const codesOf = (item: unknown): SystemCodes => {
  const at = (index: number, known: string[]): string | undefined => {
    const code: unknown = Array.isArray(item) ? (item as unknown[])[index] : undefined;
    return typeof code === 'string' && known.includes(code) ? code : undefined;
  };
  const licence = at(4, codes);
  const cluster = at(5, clusterCodes);
  const until = licence === undefined ? null : isoOf((item as unknown[])[6]);
  return {
    ...(licence === undefined ? {} : { licence }),
    ...(until === null ? {} : { licenceUntil: until }),
    ...(cluster === undefined ? {} : { cluster }),
  };
};

/** The codes of the `system` topic: one subscription for all the places they are shown. */
export function useSystemCodes(): SystemCodes {
  const [shown, setShown] = useState<SystemCodes>({});
  useLiveSubscription<unknown, unknown>(
    'system',
    {},
    {
      onSnapshot: (items) => {
        setShown(codesOf(items[0]));
      },
      onDelta: (item) => {
        setShown(codesOf(item));
      },
      onResync: () => {
        setShown({});
      },
    },
  );
  return shown;
}

/**
 * The licence banner of both sides: it says where the site stands and never stands in the way. A trial, where there is
 * nothing to do yet, is a small entry of the top bar (`top`); every other state has one line of its own (`full`), cut
 * when long, whole on hover (its title) and on focus.
 */
export function LicenceBanner({ shown, placement }: { shown: SystemCodes; placement: 'top' | 'full' }) {
  const t = useT('app');
  const date = useSiteTime();
  const { licence: code, licenceUntil: until } = shown;
  if (code === undefined || (code === 'trial') !== (placement === 'top')) {
    return null;
  }

  const text = until === undefined ? t(`shell.licence.${code}`) : t(`shell.licence.${code}On`, { date: date(until) });
  // A restricted site looks like what it is, by its icon, border and weight, not by its colour alone.
  const serious = code === 'restricted' || code === 'unlicensed';
  const Icon = serious ? ShieldAlert : Info;
  const colours = serious
    ? 'border-b-2 border-wp-state-fault bg-wp-state-fault-bg font-semibold text-wp-state-fault-fg'
    : 'border-b border-wp-border bg-wp-state-warning-bg text-wp-state-warning-fg';
  return (
    <div
      role={serious ? 'alert' : 'status'}
      data-testid="licence-banner"
      className={
        placement === 'top'
          ? 'flex max-w-64 rounded-chip bg-wp-state-warning-bg text-xs font-semibold text-wp-state-warning-fg'
          : `flex shrink-0 text-sm ${colours}`
      }
    >
      {/* A button, so that the keyboard reaches it: the whole text shows while it has the focus. */}
      <BareButton
        title={text}
        className="group flex min-w-0 flex-1 items-center gap-2 rounded-chip px-2.5 py-1 text-start"
      >
        <Icon className="h-4 w-4 shrink-0" aria-hidden="true" />
        <span
          className={`min-w-0 truncate group-focus:whitespace-normal ${placement === 'top' ? 'max-md:sr-only' : ''}`}
        >
          {text}
        </span>
      </BareButton>
    </div>
  );
}

/** Nobody supervises the site, and this node could: a line on every screen of it that stays until somebody does something. */
export function ClusterBanner({ code }: { code: string | undefined }) {
  const t = useT('app');
  return code === undefined ? null : (
    <div
      role="alert"
      data-testid="cluster-banner"
      className="flex shrink-0 items-center gap-2 border-b-2 border-wp-state-fault bg-wp-state-fault-bg px-4 py-1.5 text-sm font-semibold text-wp-state-fault-fg"
    >
      <ShieldAlert className="h-4 w-4 shrink-0" aria-hidden="true" />
      <span>{t(`shell.cluster.${code}`)}</span>
    </div>
  );
}
