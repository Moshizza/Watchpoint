import { useT } from '@watchpoint/i18n';
import { useDeviceState } from '@watchpoint/live';
import { useEffect, useRef, type ReactNode } from 'react';

import { CommandButton } from '../commands/CommandButton.tsx';
import { DeviceCommands } from '../commands/DeviceCommands.tsx';
import { useAvailableCommands } from '../commands/hooks.ts';
import { DeviceSummaryCard } from '../device/DeviceSummaryCard.tsx';
import type { Action } from './actions.ts';

type Shown = Extract<Action, { kind: 'device' | 'command' }>;

/** The card of a device with its commands, or the one command of a button, over the drawing (spec SYN §7.3). */
export function PlanPopover({ action, onClose }: { action: Shown; onClose: () => void }) {
  const t = useT('app');
  const card = useRef<HTMLDivElement>(null);
  useEffect(() => {
    card.current?.focus();
  }, [action]);
  useEffect(() => {
    // A key pressed in a confirmation above the card is that dialog's: it is handled before it arrives here.
    const escape = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && !event.defaultPrevented && card.current?.contains(event.target as Node) === true) {
        onClose();
      }
    };
    document.addEventListener('keydown', escape);
    return () => {
      document.removeEventListener('keydown', escape);
    };
  }, [onClose]);
  return (
    <div
      ref={card}
      role="dialog"
      aria-label={t('synoptics.card')}
      tabIndex={-1}
      className="absolute end-2 top-2 z-10 flex max-h-[90%] w-72 flex-col gap-2 overflow-auto rounded border border-wp-border bg-wp-surface p-2 shadow-lg"
    >
      <button type="button" className="self-end px-2" aria-label={t('synoptics.closeCard')} onClick={onClose}>
        ×
      </button>
      <Named device={action.device}>
        {(name) =>
          action.kind === 'device' ? (
            <>
              <DeviceSummaryCard id={action.device} />
              <DeviceCommands deviceId={action.device} deviceName={name} />
            </>
          ) : (
            <OneCommand action={action} name={name} />
          )
        }
      </Named>
    </div>
  );
}

function Named({ device, children }: { device: string; children: (name: string) => ReactNode }) {
  return children(useDeviceState(device)?.displayName ?? device);
}

/** The button of the plan: only for a command the server says the caller may run, run the way it is everywhere. */
function OneCommand({ action, name }: { action: Extract<Action, { kind: 'command' }>; name: string }) {
  const t = useT('app');
  const query = useAvailableCommands(action.device);
  const available = query.data?.find((c) => c.command === action.command);
  if (available === undefined) {
    return <p role="status">{query.data === undefined ? t('synoptics.loading') : t('synoptics.notAllowed')}</p>;
  }
  return (
    <>
      <h2 className="font-semibold">{name}</h2>
      <CommandButton
        deviceId={action.device}
        deviceName={name}
        available={available}
        preset={action.arguments}
        {...(action.confirm === '' ? {} : { note: action.confirm })}
      />
    </>
  );
}
