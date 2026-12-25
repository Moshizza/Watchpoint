import { useT } from '@watchpoint/i18n';
import { useEffect, useRef } from 'react';

import { useAcknowledge } from '../alarms/actions.ts';
import { useAlarms } from '../alarms/AlarmsContext.tsx';
import { isUnacknowledged } from '../alarms/model.ts';
import { useOperation } from '../app/context.tsx';

export interface MenuAt {
  readonly device: string;
  /** Pixels from the top left of the drawing and its list. */
  readonly x: number;
  readonly y: number;
}

/** The context menu of a device on a plan (spec SYN §7.3): right click, long press or the menu key. */
export function PlanMenu({ at, onClose }: { at: MenuAt; onClose: () => void }) {
  const t = useT('app');
  const { platform, extensions } = useOperation();
  const menu = useRef<HTMLDivElement>(null);
  useEffect(() => {
    menu.current?.querySelector('button')?.focus();
  }, [at]);
  useEffect(() => {
    const away = (event: Event) => {
      if (event instanceof KeyboardEvent ? event.key === 'Escape' : !menu.current?.contains(event.target as Node)) {
        onClose();
      }
    };
    document.addEventListener('keydown', away);
    document.addEventListener('pointerdown', away);
    return () => {
      document.removeEventListener('keydown', away);
      document.removeEventListener('pointerdown', away);
    };
  }, [onClose]);
  const entry = 'block w-full px-3 py-1 text-start hover:bg-wp-surface-raised disabled:opacity-50';
  const open = platform.openInNewWindow?.bind(platform);
  return (
    <div
      ref={menu}
      role="menu"
      aria-label={t('synoptics.menu')}
      className="absolute z-20 rounded border border-wp-border bg-wp-surface py-1 text-sm shadow-lg"
      style={{ left: at.x, top: at.y }}
    >
      {/* Alarms are a part of their own: without it there are none to acknowledge. */}
      {extensions.some((e) => e.id === 'alarms') ? (
        <Acknowledge device={at.device} className={entry} onClose={onClose} />
      ) : null}
      {open === undefined ? null : (
        <button
          type="button"
          role="menuitem"
          className={entry}
          onClick={() => {
            open(`/devices/${at.device}`);
            onClose();
          }}
        >
          {t('synoptics.newWindow')}
        </button>
      )}
    </div>
  );
}

function Acknowledge(props: { device: string; className: string; onClose: () => void }) {
  const t = useT('app');
  const { live } = useAlarms();
  const { acknowledgeMany } = useAcknowledge();
  const waiting = [...live.items.values()]
    .filter((a) => a.device === props.device && isUnacknowledged(a))
    .map((a) => a.id);
  return (
    <button
      type="button"
      role="menuitem"
      className={props.className}
      disabled={waiting.length === 0}
      onClick={() => {
        void acknowledgeMany(waiting);
        props.onClose();
      }}
    >
      {t('synoptics.acknowledge', { count: waiting.length })}
    </button>
  );
}
