import { useT } from '@watchpoint/i18n';
import { useLiveSubscription } from '@watchpoint/live';
import { Info, ShieldAlert } from 'lucide-react';
import { useState } from 'react';

/** The codes the `system` topic shows (LIC §11); a licensed or not yet known site shows none. */
const codes = ['trial', 'trialEnding', 'grace', 'restricted', 'unlicensed'];

// SystemStateDto as sent: node id, name, version, maintenance, licence banner.
const codeOf = (item: unknown): string | undefined => {
  const code: unknown = Array.isArray(item) ? (item as unknown[])[4] : undefined;
  return typeof code === 'string' && codes.includes(code) ? code : undefined;
};

/** The licence code of the `system` topic: one subscription for both places it is shown. */
export function useLicenceCode(): string | undefined {
  const [code, setCode] = useState<string | undefined>(undefined);
  useLiveSubscription<unknown, unknown>(
    'system',
    {},
    {
      onSnapshot: (items) => {
        setCode(codeOf(items[0]));
      },
      onDelta: (item) => {
        setCode(codeOf(item));
      },
      onResync: () => {
        setCode(undefined);
      },
    },
  );
  return code;
}

/**
 * The licence banner of both sides: it says where the site stands and never stands in the way. A restricted site gets a
 * line of its own (`full`); a trial or a grace period is a short note in the top bar (`top`), which takes no room from
 * the alarms.
 */
export function LicenceBanner({ code, placement }: { code: string | undefined; placement: 'top' | 'full' }) {
  const t = useT('app');
  // A restricted site looks like what it is, by its place, icon and weight, not by its colour alone.
  const serious = code === 'restricted' || code === 'unlicensed';
  if (code === undefined || serious !== (placement === 'full')) {
    return null;
  }

  return serious ? (
    <div
      role="alert"
      data-testid="licence-banner"
      className="flex items-center gap-2 border-y-2 border-wp-state-alarm-fg bg-wp-state-alarm-bg p-2 text-sm font-semibold text-wp-state-alarm-fg"
    >
      <ShieldAlert className="h-5 w-5" aria-hidden="true" />
      {t(`shell.licence.${code}`)}
    </div>
  ) : (
    <div
      role="status"
      data-testid="licence-banner"
      title={t(`shell.licence.${code}`)}
      className="flex max-w-64 items-center gap-1 rounded bg-wp-state-warning-bg px-2 text-xs text-wp-state-warning-fg"
    >
      <Info className="h-4 w-4 shrink-0" aria-hidden="true" />
      <span className="truncate">{t(`shell.licence.${code}`)}</span>
    </div>
  );
}
