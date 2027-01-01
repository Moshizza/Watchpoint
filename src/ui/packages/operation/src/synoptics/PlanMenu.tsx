import { useT } from '@watchpoint/i18n';
import { BareButton, copyText, ProblemToast } from '@watchpoint/ui';
import { useEffect, useLayoutEffect, useRef } from 'react';

import { useAcknowledge } from '../alarms/actions.ts';
import { useAlarms } from '../alarms/AlarmsContext.tsx';
import { isUnacknowledged } from '../alarms/model.ts';
import { useAlarmText } from '../alarms/text.ts';
import { useOperation } from '../app/context.tsx';
import type { OperationPlatform } from '../platform.ts';
import { within } from './keyboard.ts';

/**
 * The address of a route of this application: the route after `#`, where it is read at a start. Without the query,
 * which names a profile of this machine.
 */
function linkTo(platform: OperationPlatform, route: string): string {
  return platform.linkTo?.(route) ?? `${window.location.origin}${window.location.pathname}#${route}`;
}

export interface MenuAt {
  readonly device: string;
  /** Pixels from the top left of the drawing and its list. */
  readonly x: number;
  readonly y: number;
}

/** The context menu of a device on a plan (spec SYN §7.3): right click, long press or the menu key. */
export function PlanMenu({ plan, at, onClose }: { plan: string; at: MenuAt; onClose: () => void }) {
  const t = useT('app');
  const { platform, extensions } = useOperation();
  const menu = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    // Its size is known only once it is there; near an edge it is moved back into the drawing.
    const element = menu.current;
    const frame = element?.offsetParent;
    if (element !== null && frame instanceof HTMLElement) {
      element.style.left = `${String(within(at.x, element.offsetWidth, frame.clientWidth))}px`;
      element.style.top = `${String(within(at.y, element.offsetHeight, frame.clientHeight))}px`;
    }
  });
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
  const entry =
    'block min-h-10 w-full rounded px-3 text-start focus:bg-wp-primary focus:text-wp-primary-fg enabled:hover:bg-wp-primary enabled:hover:text-wp-primary-fg disabled:opacity-50';
  const open = platform.openInNewWindow?.bind(platform);
  return (
    <div
      ref={menu}
      role="menu"
      aria-label={t('synoptics.menu')}
      className="absolute z-20 rounded-lg border border-wp-border bg-wp-surface p-1.5 text-sm shadow-lg"
      style={{ left: at.x, top: at.y }}
    >
      {/* Alarms are a part of their own: without it there are none to acknowledge. */}
      {extensions.some((e) => e.id === 'alarms') ? (
        <Acknowledge device={at.device} className={entry} onClose={onClose} />
      ) : null}
      <BareButton
        role="menuitem"
        className={entry}
        onClick={() => {
          // A failed copy is said: else one pastes what was copied before.
          void copyText(linkTo(platform, `/synoptics/${plan}?focus=${at.device}`)).then((done) => {
            if (!done) {
              ProblemToast.error(t('synoptics.copyFailed'));
            }
          });
          onClose();
        }}
      >
        {t('synoptics.copyLink')}
      </BareButton>
      {open === undefined ? null : (
        <BareButton
          role="menuitem"
          className={entry}
          onClick={() => {
            open(`/devices/${at.device}`);
            onClose();
          }}
        >
          {t('synoptics.newWindow')}
        </BareButton>
      )}
    </div>
  );
}

function Acknowledge(props: { device: string; className: string; onClose: () => void }) {
  const t = useT('app');
  const { t: tAlarm } = useAlarmText();
  const { live } = useAlarms();
  const { acknowledgeMany } = useAcknowledge();
  const open = [...live.items.values()].filter((a) => a.device === props.device && isUnacknowledged(a));
  // Each alarm says whether this person may acknowledge it (ALM): only those are counted and sent.
  const waiting = open.filter((a) => a.mayAcknowledge).map((a) => a.id);
  const refused = open.length > 0 && waiting.length === 0;
  return (
    <BareButton
      role="menuitem"
      className={props.className}
      disabled={waiting.length === 0}
      title={refused ? tAlarm('alarms.refused.acknowledge') : undefined}
      onClick={() => {
        void acknowledgeMany(waiting);
        props.onClose();
      }}
    >
      {t('synoptics.acknowledge', { count: waiting.length })}
      {refused ? <span className="block text-wp-text-muted">{tAlarm('alarms.refused.acknowledge')}</span> : null}
    </BareButton>
  );
}
