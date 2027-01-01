import { Button, IconButton, ProblemToast } from '@watchpoint/ui';
import { Bell, BellOff, MessageSquare, MessageSquareOff, Volume2, VolumeX } from 'lucide-react';
import { useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useAlarmSound } from './AlarmAlerts.tsx';
import { usePreferences } from '../shared/preferences.ts';
import { mayNotify, notificationsPreference } from './notify.ts';
import { useAlarmText } from './text.ts';

function MuteButton(props: { compact?: boolean }) {
  const { mute } = useAlarmSound();
  const { t } = useAlarmText();
  const label = t('alarms.sound.mute');
  return (
    <Button
      data-testid="alarm-mute"
      variant={props.compact === true ? 'quiet' : 'secondary'}
      size="sm"
      className="text-wp-text"
      title={label}
      icon={<BellOff aria-hidden="true" />}
      onClick={mute}
    >
      {/* A narrow top bar keeps the icon; the name stays for assistive technology. */}
      <span className={props.compact === true ? 'sr-only lg:not-sr-only' : undefined}>{label}</span>
    </Button>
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
    <IconButton
      label={label}
      data-testid="alarm-notify"
      variant="quiet"
      size="sm"
      aria-pressed={on}
      onClick={() => void toggle()}
    >
      <Icon aria-hidden="true" />
    </IconButton>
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
              <Button data-testid="alarm-sound-enable" size="sm" icon={<Volume2 aria-hidden="true" />} onClick={unlock}>
                {t('alarms.sound.enable')}
              </Button>
            </span>
          )}
          {mutedUntil === undefined ? (
            canMute && <MuteButton />
          ) : (
            <span data-testid="alarm-muted" className="inline-flex flex-wrap items-center gap-2">
              <BellOff size={20} className="shrink-0" aria-hidden="true" />
              <span>{t('alarms.sound.muted', { time: new Date(mutedUntil).toLocaleTimeString(culture) })}</span>
              {canMute && (
                <Button data-testid="alarm-unmute" size="sm" icon={<Bell aria-hidden="true" />} onClick={unmute}>
                  {t('alarms.sound.unmute')}
                </Button>
              )}
            </span>
          )}
        </div>
      )}
    </div>
  );
}
