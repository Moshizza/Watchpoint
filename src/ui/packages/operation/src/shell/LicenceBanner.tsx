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

/** The licence banner of both sides: it says where the site stands and never stands in the way. */
export function LicenceBanner() {
  const t = useT('app');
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
  // A restricted site looks like what it is, by its icon, its border and its weight, not by its colour alone.
  const serious = code === 'restricted' || code === 'unlicensed';
  const Icon = serious ? ShieldAlert : Info;
  return code === undefined ? null : (
    <div
      role={serious ? 'alert' : 'status'}
      data-testid="licence-banner"
      className={
        serious
          ? 'flex items-center gap-2 border-y-2 border-wp-state-alarm-fg bg-wp-state-alarm-bg p-2 text-sm font-semibold text-wp-state-alarm-fg'
          : 'flex items-center gap-2 border-t border-wp-border bg-wp-state-warning-bg p-2 text-sm text-wp-state-warning-fg'
      }
    >
      <Icon className={serious ? 'h-5 w-5' : 'h-4 w-4'} aria-hidden="true" />
      {t(`shell.licence.${code}`)}
    </div>
  );
}
