import { Button, cn, IconButton, PriorityBars } from '@watchpoint/ui';
import { X } from 'lucide-react';
import { useEffect, useMemo, useRef, useState } from 'react';
import { TabLink } from '../shell/TabLink.tsx';
import { usePopups, type Popup } from '../shell/popups.tsx';
import { useAlarms, useAlarmSource } from './AlarmsContext.tsx';
import { groundOf } from './ground.ts';
import { useAlarmDetail } from './hooks.ts';
import { bandRank, defaultBands, isUnacknowledged, type AlarmItem } from './model.ts';
import { useAlarmText } from './text.ts';

/** The cards on the screen at once; the others are counted (UIO §9.2). */
export const maxAlarmPopups = 3;

function Card({ alarm, onOpen, onClose }: { alarm: AlarmItem; onOpen(): void; onClose(): void }) {
  const { t, title, band, time } = useAlarmText();
  const { siteZone } = useAlarms();
  const { name } = useAlarmSource(alarm.device);
  const words = title(alarm);
  return (
    <article
      aria-label={t('alarms.popup.notification', { band: band(alarm.band), title: words })}
      data-testid="alarm-popup"
      data-band={alarm.band}
      className={cn(
        'flex flex-col gap-2 rounded-lg border p-3 text-wp-text shadow-lg',
        isUnacknowledged(alarm) ? groundOf(alarm.band) : 'border-wp-control bg-wp-surface',
      )}
    >
      <div className="flex items-start gap-2">
        <p className="min-w-0 flex-1 font-bold" dir="auto">
          {words}
        </p>
        <IconButton
          label={t('alarms.popup.close', { title: words })}
          variant="quiet"
          size="sm"
          className="-me-1 -mt-1 text-wp-text"
          onClick={onClose}
        >
          <X aria-hidden="true" />
        </IconButton>
      </div>
      <p className="flex flex-wrap items-center gap-x-3 text-xs">
        <span className="inline-flex items-center gap-2 font-semibold">
          <PriorityBars band={alarm.band} />
          {band(alarm.band)}
        </span>
        {alarm.device === null ? null : <span dir="auto">{name}</span>}
        <time dateTime={alarm.raisedAt}>{time(alarm.raisedAt, siteZone)}</time>
      </p>
      <Button size="sm" className="self-start" onClick={onOpen}>
        {t('alarms.popup.open')}
      </Button>
    </article>
  );
}

/** An alarm that is closed already is in no live list: one is read when its closing is the occasion. */
function ClosedCard({ popup, onOpen, onClose }: { popup: Popup; onOpen(raisedAt: string): void; onClose(): void }) {
  const alarm = useAlarmDetail(popup.id).data?.alarm;
  return alarm === undefined ? null : <Card alarm={alarm} onOpen={() => onOpen(alarm.raisedAt)} onClose={onClose} />;
}

/**
 * The alarms that a rule puts on the screen of this person (ALM §14): the most urgent ones as cards, the others as a count for each band. A card goes when somebody acknowledges
 * the alarm, when it is closed, and when its details are open here.
 */
export function AlarmPopups() {
  const { t, title, band } = useAlarmText();
  const { up, close } = usePopups('alarm');
  const { live, open, openId } = useAlarms();
  const shown = useMemo(
    () =>
      up
        .flatMap((popup) => {
          const alarm = live.items.get(popup.id);
          return alarm === undefined ? [] : [{ popup, alarm }];
        })
        .sort((a, b) => a.alarm.priority - b.alarm.priority || a.alarm.raisedAt.localeCompare(b.alarm.raisedAt)),
    [up, live.items],
  );
  const closed = up.filter((popup) => popup.occasion === 'closed' && !live.items.has(popup.id));

  useEffect(() => {
    const seen = up.filter((popup) => popup.id === openId);
    if (seen.length > 0) {
      close(seen);
    }
  }, [up, openId, close]);

  // Each is said once: the most urgent band at once, the others when the reader has finished its sentence.
  const said = useRef(new Set<string>());
  const [words, setWords] = useState({ now: '', soon: '' });
  useEffect(() => {
    const fresh = shown.filter(
      ({ popup }) => popup.id !== openId && !said.current.has(`${popup.id}/${popup.occasion}`),
    );
    if (fresh.length === 0) {
      return;
    }
    for (const { popup } of fresh) {
      said.current.add(`${popup.id}/${popup.occasion}`);
    }
    const first = fresh[0]?.alarm;
    if (first === undefined) {
      return;
    }
    const text = t('alarms.popup.announce', {
      band: band(first.band),
      title: title(first),
      others: fresh.length - 1,
    });
    // The same words twice would not be read again.
    setWords((before) => {
      const next = before.now === text || before.soon === text ? `${text}\u00a0` : text;
      return bandRank(first.band) === 0 ? { now: next, soon: '' } : { now: '', soon: next };
    });
  }, [shown, openId, t, band, title]);

  const rest = shown.slice(maxAlarmPopups);
  const counts = [...new Set([...defaultBands.map((b) => b.name as string), ...rest.map(({ alarm }) => alarm.band)])]
    .map((name) => ({ name, count: rest.filter(({ alarm }) => alarm.band === name).length }))
    .filter(({ count }) => count > 0);
  const show = (popup: Popup, raisedAt?: string) => {
    close([popup]);
    open(popup.id, raisedAt);
  };
  return (
    <>
      <div role="alert" className="sr-only">
        {words.now}
      </div>
      <div role="status" className="sr-only">
        {words.soon}
      </div>
      {shown.slice(0, maxAlarmPopups).map(({ popup, alarm }) => (
        <Card key={popup.id} alarm={alarm} onOpen={() => show(popup)} onClose={() => close([popup])} />
      ))}
      {closed.slice(0, Math.max(0, maxAlarmPopups - shown.length)).map((popup) => (
        <ClosedCard
          key={popup.id}
          popup={popup}
          onOpen={(raisedAt) => show(popup, raisedAt)}
          onClose={() => close([popup])}
        />
      ))}
      {rest.length === 0 ? null : (
        <div
          data-testid="alarm-popups-more"
          className="flex flex-wrap items-center gap-2 rounded-lg border border-wp-control bg-wp-surface p-3 text-sm text-wp-text shadow-lg"
        >
          <TabLink to="/alarms" className="min-w-0 flex-1 underline">
            {t('alarms.popup.more', { count: rest.length })}
          </TabLink>
          <Button size="sm" onClick={() => close(up)}>
            {t('alarms.popup.closeAll')}
          </Button>
          <ul className="flex w-full flex-wrap gap-x-3 text-xs text-wp-text-muted">
            {counts.map(({ name, count }) => (
              <li key={name}>{t('alarms.popup.inBand', { band: band(name), count })}</li>
            ))}
          </ul>
        </div>
      )}
    </>
  );
}
