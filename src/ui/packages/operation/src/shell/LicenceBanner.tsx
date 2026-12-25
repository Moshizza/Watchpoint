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
 * The licence banner of both sides: it says where the site stands and never stands in the way. A trial, where there is
 * nothing to do yet, is a small entry of the top bar (`top`); every other state has one line of its own (`full`), cut
 * when long, whole on hover (its title) and on focus.
 */
export function LicenceBanner({ code, placement }: { code: string | undefined; placement: 'top' | 'full' }) {
  const t = useT('app');
  if (code === undefined || (code === 'trial') !== (placement === 'top')) {
    return null;
  }

  const text = t(`shell.licence.${code}`);
  // A restricted site looks like what it is, by its icon, border and weight, not by its colour alone.
  const serious = code === 'restricted' || code === 'unlicensed';
  const Icon = serious ? ShieldAlert : Info;
  const colours = serious
    ? 'border-b-2 border-wp-state-alarm-fg bg-wp-state-alarm-bg font-semibold text-wp-state-alarm-fg'
    : 'border-b border-wp-border bg-wp-state-warning-bg text-wp-state-warning-fg';
  return (
    <div
      role={serious ? 'alert' : 'status'}
      data-testid="licence-banner"
      className={
        placement === 'top'
          ? 'flex max-w-64 rounded bg-wp-state-warning-bg text-xs text-wp-state-warning-fg'
          : `flex shrink-0 text-sm ${colours}`
      }
    >
      {/* A button, so that the keyboard reaches it: the whole text shows while it has the focus. */}
      <button
        type="button"
        title={text}
        className="group flex min-w-0 flex-1 items-center gap-2 px-2 py-0.5 text-start"
      >
        <Icon className="h-4 w-4 shrink-0" aria-hidden="true" />
        <span className="min-w-0 truncate group-focus:whitespace-normal">{text}</span>
      </button>
    </div>
  );
}
