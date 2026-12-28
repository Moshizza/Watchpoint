import { ProblemToast } from '@watchpoint/ui';
import { Bell, BellOff, MessageSquare, MessageSquareOff, Volume2, VolumeX } from 'lucide-react';
import { useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useAlarmSound } from './AlarmAlerts.tsx';
import { usePreferences } from '../shared/preferences.ts';
import { mayNotify, notificationsPreference } from './notify.ts';
import { useAlarmText } from './text.ts';

const button =
  'inline-flex shrink-0 cursor-pointer items-center gap-2 whitespace-nowrap rounded border border-wp-border ' +
  'bg-wp-bg px-2 py-1 text-sm text-wp-text hover:bg-wp-surface-raised ' +
  'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-wp-text';

function MuteButton(props: { compact?: boolean }) {
  const { mute } = useAlarmSound();
  const { t } = useAlarmText();
  const label = t('alarms.sound.mute');
  return (
    <button type="button" data-testid="alarm-mute" className={button} title={label} onClick={mute}>
      <BellOff size={16} className="shrink-0" aria-hidden="true" />
      {/* A narrow top bar keeps the icon; the name stays for assistive technology. */}
      <span className={props.compact === true ? 'sr-only lg:not-sr-only' : undefined}>{label}</span>
    </button>
  );
}

/** Top bar: "Mute 5 min" while the sounds play; a muted or blocked state is the strip's instead. */
export function AlarmSoundTopBar() {
  const { blocked, mutedUntil, canMute } = useAlarmSound();
  if (blocked || mutedUntil !== undefined || !canMute) {
    return null;
  }
  return (
    <div data-testid="alarm-sound-bar">
      <MuteButton compact />
    </div>
  );
}

/** Web: the notifications of the browser for alarms while the tab is hidden. The browser asks only after a click here (WEB §4). */
export function AlarmNotifyButton() {
  const { platform } = useOperation();
  const preferences = usePreferences();
  const { t } = useAlarmText();
  const [on, setOn] = useState(() => mayNotify(platform, preferences));
  const { notifications } = platform;
  if (notifications === undefined || notifications.permission() === 'unsupported') {
    return null;
  }
  const label = t('alarms.notify.label');
  const toggle = async () => {
    if (on) {
      preferences.write(notificationsPreference, false);
      setOn(false);
      return;
    }
    const known = notifications.permission();
    const answer = known === 'default' ? await notifications.ask() : known;
    if (answer === 'granted') {
      preferences.write(notificationsPreference, true);
      setOn(true);
    } else if (answer !== 'default') {
      ProblemToast.error(t(answer === 'denied' ? 'alarms.notify.blocked' : 'alarms.notify.unsupported'));
    }
  };
  const Icon = on ? MessageSquare : MessageSquareOff;
  return (
    <button
      type="button"
      data-testid="alarm-notify"
      className={button}
      aria-pressed={on}
      title={label}
      onClick={() => void toggle()}
    >
      <Icon size={16} className="shrink-0" aria-hidden="true" />
      <span className="sr-only">{label}</span>
    </button>
  );
}

/**
 * The strip under the top bar while the sounds are muted or blocked (UIO §9): in the layout, so it covers nothing, and
 * outside the scrolling content, so it cannot leave the screen. A panel window has no top bar: the strip holds "Mute
 * 5 min" there.
 */
export function AlarmSoundStrip() {
  const { blocked, unlock, mutedUntil, canMute, unmute } = useAlarmSound();
  const { layout } = useOperation();
  const { t, culture } = useAlarmText();
  const warning = blocked || mutedUntil !== undefined;
  const panelMute = !warning && canMute && layout === 'panel';
  return (
    // Always mounted: a live region announces only the changes made inside it.
    <div role="status" className="shrink-0">
      {panelMute && (
        <div data-testid="alarm-sound-bar" className="flex justify-end border-b border-wp-border px-4 py-1">
          <MuteButton />
        </div>
      )}
      {warning && (
        <div
          data-testid="alarm-sound-bar"
          className={
            'flex flex-wrap items-center justify-center gap-x-4 gap-y-1 border-b-2 border-wp-state-warning ' +
            'bg-wp-state-warning-bg px-4 py-2 text-sm font-semibold text-wp-state-warning-fg'
          }
        >
          {blocked && (
            <span className="inline-flex items-center gap-2">
              <VolumeX size={20} className="shrink-0" aria-hidden="true" />
              <button type="button" data-testid="alarm-sound-enable" className={button} onClick={unlock}>
                <Volume2 size={16} className="shrink-0" aria-hidden="true" />
                {t('alarms.sound.enable')}
              </button>
            </span>
          )}
          {mutedUntil === undefined ? (
            canMute && <MuteButton />
          ) : (
            <span data-testid="alarm-muted" className="inline-flex flex-wrap items-center gap-2">
              <BellOff size={20} className="shrink-0" aria-hidden="true" />
              <span>{t('alarms.sound.muted', { time: new Date(mutedUntil).toLocaleTimeString(culture) })}</span>
              {canMute && (
                <button type="button" data-testid="alarm-unmute" className={button} onClick={unmute}>
                  <Bell size={16} className="shrink-0" aria-hidden="true" />
                  {t('alarms.sound.unmute')}
                </button>
              )}
            </span>
          )}
        </div>
      )}
    </div>
  );
}
