import { useQuery } from '@tanstack/react-query';
import { useApiClient } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { IconButton } from '@watchpoint/ui';
import { useDeviceState } from '@watchpoint/live';
import { X } from 'lucide-react';
import { useEffect, useRef, type ReactNode } from 'react';

import { BulkCommands } from '../commands/BulkCommands.tsx';
import { CommandButton } from '../commands/CommandButton.tsx';
import { DeviceCommands } from '../commands/DeviceCommands.tsx';
import { useAvailableCommands } from '../commands/hooks.ts';
import { DeviceSummaryCard } from '../device/DeviceSummaryCard.tsx';
import { deviceTitle, type DeviceRow } from '../shared/names.ts';
import type { Page } from '../shared/queries.ts';
import type { Action } from './actions.ts';
import { PlanAutomation } from './PlanAutomation.tsx';

type Shown = Extract<Action, { kind: 'device' | 'command' | 'group' | 'automation' }>;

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
      className="absolute end-2 top-2 z-10 flex max-h-[90%] w-72 flex-col gap-2 overflow-auto rounded-lg border border-wp-border bg-wp-surface p-3 shadow-lg"
    >
      <IconButton label={t('synoptics.closeCard')} variant="quiet" size="sm" className="self-end" onClick={onClose}>
        <X aria-hidden="true" />
      </IconButton>
      {action.kind === 'group' ? (
        <GroupCommand action={action} />
      ) : action.kind === 'automation' ? (
        <PlanAutomation action={action} />
      ) : (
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
      )}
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

/** The most devices one group button commands. */
const groupLimit = 200;

/**
 * The devices a group button stands for, as the caller sees them now, and its one command through the same panel as a
 * selection in the device list: the confirmation says how many devices.
 */
function GroupCommand({ action }: { action: Extract<Action, { kind: 'group' }> }) {
  const t = useT('app');
  const api = useApiClient();
  const { culture } = useCulture();
  const { location, types, tags } = action.group;
  const found = useQuery({
    queryKey: ['synoptic-group', location, types, tags],
    queryFn: async () => {
      const rows: DeviceRow[] = [];
      for (const type of types) {
        const query = new URLSearchParams({ type, limit: '200' });
        if (location !== undefined) {
          query.set('location', location);
        }
        if (tags[0] !== undefined) {
          query.set('tag', tags[0]);
        }
        const page = (await api.request('GET', `/api/v1/devices?${query.toString()}`)) as Page<DeviceRow>;
        rows.push(...page.items);
        if (page.nextCursor !== null) {
          return { rows, more: true };
        }
      }
      return { rows, more: false };
    },
    gcTime: 0,
    // Several tags have no one meaning for a list of devices yet: nothing is commanded on a guess.
    enabled: tags.length <= 1,
  });
  if (tags.length > 1) {
    return <p role="status">{t('synoptics.groupNotSupported')}</p>;
  }
  if (found.data === undefined) {
    return <p role="status">{found.error === null ? t('synoptics.loading') : t('synoptics.notRead')}</p>;
  }
  if (found.data.more || found.data.rows.length > groupLimit) {
    return <p role="status">{t('synoptics.groupTooLarge', { count: groupLimit })}</p>;
  }
  return found.data.rows.length === 0 ? (
    <p role="status">{t('synoptics.noDevices')}</p>
  ) : (
    <BulkCommands
      devices={found.data.rows.map((d) => ({ id: d.id, name: deviceTitle(d, culture) }))}
      only={action.command}
      preset={action.arguments}
      {...(action.confirm === '' ? {} : { note: action.confirm })}
    />
  );
}
