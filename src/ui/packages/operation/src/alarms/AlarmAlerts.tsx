import { useCallback, useEffect, useRef, useState, useSyncExternalStore } from 'react';
import { useOperation } from '../app/context.tsx';
import { usePermissions } from '../permissions/permissions.ts';
import type { SoundHandle } from '../platform.ts';
import { usePreferences } from '../shared/preferences.ts';
import { useAlarms } from './AlarmsContext.tsx';
import { bandRank, isUnacknowledged, type AlarmItem } from './model.ts';
import { createSoundLeader, leaderChannel, type SoundLeader } from './soundLeader.ts';
import { useAlarmText } from './text.ts';

/** Permission for "Mute 5 min" (UIO §9). */
export const muteAlarmsPermission = 'alarms.mute';
const muteMs = 5 * 60_000;
const silentBands = new Set(['info']);

/**
 * Whether this window plays the sounds and pop-ups of its client instance (UIO §9, one leader per instance): the
 * host's decision when it makes one (desktop main process), otherwise an election over the window channel.
 */
function useSoundLeadership(): boolean {
  const { platform } = useOperation();
  const host = platform.soundLeadership;
  const leader = useRef<SoundLeader>(undefined);
  const subscribe = useCallback(
    (listener: () => void) => {
      if (host !== undefined) {
        return host.subscribe(listener);
      }
      const created = createSoundLeader({ channel: leaderChannel(platform) });
      leader.current = created;
      const off = created.subscribe(listener);
      listener();
      return () => {
        off();
        created.dispose();
        leader.current = undefined;
      };
    },
    [platform, host],
  );
  return useSyncExternalStore(subscribe, () =>
    host !== undefined ? host.isLeader() : (leader.current?.isLeader() ?? false),
  );
}

/** Web browsers block audio until the user interacts with the page (UIO §9 autoplay banner). */
function useAudioUnlocked(): [boolean, () => void] {
  const { platform } = useOperation();
  const [unlocked, setUnlocked] = useState(platform.kind !== 'web');
  useEffect(() => {
    if (unlocked) {
      return undefined;
    }
    const unlock = () => setUnlocked(true);
    window.addEventListener('pointerdown', unlock, { once: true });
    window.addEventListener('keydown', unlock, { once: true });
    return () => {
      window.removeEventListener('pointerdown', unlock);
      window.removeEventListener('keydown', unlock);
    };
  }, [unlocked]);
  return [unlocked, () => setUnlocked(true)];
}

/**
 * Alarm sounds, pop-ups and the mute control (UIO §9), mounted once by the alarms provider. Only new alarms (after the
 * first snapshot) sound or pop up; the critical sound loops while any critical alarm the user may see is unacknowledged.
 */
export function AlarmAlerts() {
  const { platform } = useOperation();
  const { live, open } = useAlarms();
  const permissions = usePermissions();
  const preferences = usePreferences();
  const text = useAlarmText();
  const leader = useSoundLeadership();
  const [unlocked, unlock] = useAudioUnlocked();
  const [mutedUntil, setMutedUntil] = useState(() => preferences.read<number>('alarms.mutedUntil', 0));
  const [now, setNow] = useState(() => Date.now());
  const muted = mutedUntil > now;
  const audible = leader && unlocked && !muted;
  const seen = useRef<Set<string>>(undefined);
  const loop = useRef<SoundHandle>(undefined);

  // Wake up when the mute ends.
  useEffect(() => {
    if (!muted) {
      return undefined;
    }
    const timer = setTimeout(() => setNow(Date.now()), mutedUntil - now);
    return () => clearTimeout(timer);
  }, [muted, mutedUntil, now]);

  // New alarms: one sound for the most urgent band, one pop-up for the most urgent alarm at or above the threshold.
  const latest = useRef({ audible, leader, platform, open, text, preferences });
  useEffect(() => {
    latest.current = { audible, leader, platform, open, text, preferences };
  });
  useEffect(() => {
    if (!live.ready) {
      return;
    }
    const previous = seen.current;
    seen.current = new Set(live.items.keys());
    if (previous === undefined) {
      return;
    }
    const fresh = [...live.items.values()]
      .filter((alarm) => !previous.has(alarm.id) && isUnacknowledged(alarm))
      .sort((a, b) => bandRank(a.band) - bandRank(b.band) || a.priority - b.priority);
    const first = fresh[0];
    const current = latest.current;
    if (first === undefined || !current.leader) {
      return;
    }
    if (first.band === 'critical') {
      // A new critical alarm restarts the loop (the loop effect below starts it when it is not running yet).
      if (loop.current !== undefined) {
        loop.current.stop();
        loop.current = current.platform.playSound('critical', true);
      }
    } else if (current.audible && !silentBands.has(first.band)) {
      current.platform.playSound(first.band, false);
    }
    const threshold = current.preferences.read<string>('alarms.popupBand', 'high');
    if (bandRank(first.band) <= bandRank(threshold)) {
      popUp(first);
    }
    function popUp(alarm: AlarmItem) {
      const { platform: host, text: words } = current;
      const hidden = typeof document !== 'undefined' && document.visibilityState === 'hidden';
      if (host.kind === 'desktop') {
        host.bringToFront?.();
        current.open(alarm.id);
      } else if (hidden && host.showOsNotification !== undefined) {
        host.showOsNotification(
          words.t('alarms.popup.notification', { band: words.band(alarm.band), title: words.title(alarm) }),
          words.state(alarm.state),
          `/alarms/${alarm.id}`,
        );
      } else {
        current.open(alarm.id);
      }
    }
  }, [live]);

  // The critical loop: while a critical alarm is unacknowledged; restarted by each new critical alarm.
  const criticalPending = [...live.items.values()].some((a) => a.band === 'critical' && isUnacknowledged(a));
  const looping = audible && criticalPending;
  useEffect(() => {
    if (!looping) {
      return undefined;
    }
    loop.current = platform.playSound('critical', true);
    return () => {
      loop.current?.stop();
      loop.current = undefined;
    };
  }, [looping, platform]);

  const mute = () => {
    const until = Date.now() + muteMs;
    preferences.write('alarms.mutedUntil', until);
    setNow(Date.now());
    setMutedUntil(until);
  };
  const unmute = () => {
    preferences.write('alarms.mutedUntil', 0);
    setMutedUntil(0);
  };
  const canMute = permissions.has(muteAlarmsPermission);
  if (unlocked && !muted && !canMute) {
    return null;
  }
  return (
    <div
      data-testid="alarm-sound-bar"
      role="status"
      style={{ position: 'fixed', insetBlockEnd: 8, insetInlineEnd: 8, display: 'flex', gap: 8, zIndex: 50 }}
    >
      {!unlocked && (
        <button type="button" data-testid="alarm-sound-enable" onClick={unlock}>
          {text.t('alarms.sound.enable')}
        </button>
      )}
      {muted ? (
        <span data-testid="alarm-muted">
          {text.t('alarms.sound.muted', { time: new Date(mutedUntil).toLocaleTimeString(text.culture) })}{' '}
          {canMute && (
            <button type="button" data-testid="alarm-unmute" onClick={unmute}>
              {text.t('alarms.sound.unmute')}
            </button>
          )}
        </span>
      ) : (
        canMute && (
          <button type="button" data-testid="alarm-mute" onClick={mute}>
            {text.t('alarms.sound.mute')}
          </button>
        )
      )}
    </div>
  );
}
