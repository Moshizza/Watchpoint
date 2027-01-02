import { useApiMutation } from '@watchpoint/api-client/react';
import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from 'react';
import { useOperation } from '../app/context.tsx';
import { usePermissions } from '../permissions/permissions.ts';
import type { SoundHandle } from '../platform.ts';
import { useLocked } from '../shared/locked.ts';
import { usePreferences } from '../shared/preferences.ts';
import { useLiveStatus } from '../shell/useLiveStatus.ts';
import { useAlarms } from './AlarmsContext.tsx';
import { mayNotify } from './notify.ts';
import { bandRank, isUnacknowledged, type AlarmItem } from './model.ts';
import { createSoundLeader, leaderChannel, type SoundLeader } from './soundLeader.ts';
import { useAlarmText } from './text.ts';
import { createTitleFlash, type TitleFlash } from './titleFlash.ts';

/** Permission for "Mute 5 min" (UIO §9). */
export const muteAlarmsPermission = 'alarms.mute';
const muteMs = 5 * 60_000;
const silentBands = new Set(['info']);

/**
 * Whether this window plays the sounds and pop-ups of its client instance (UIO §9, one leader per instance): the
 * host's decision when it makes one (desktop main process), otherwise an election over the window channel.
 */
function useSoundLeadership(rank: number): boolean {
  const { platform } = useOperation();
  const host = platform.soundLeadership;
  const leader = useRef<SoundLeader>(undefined);
  const mine = useRef(rank);
  useEffect(() => {
    if (mine.current !== rank) {
      mine.current = rank;
      leader.current?.update();
    }
  }, [rank]);
  const subscribe = useCallback(
    (listener: () => void) => {
      if (host !== undefined) {
        return host.subscribe(listener);
      }
      const created = createSoundLeader({ channel: leaderChannel(platform), rank: () => mine.current });
      leader.current = created;
      const off = created.subscribe(listener);
      listener();
      const leave = () => created.leave();
      // Back from the browser's page cache.
      const back = () => created.update();
      window.addEventListener('pagehide', leave);
      window.addEventListener('pageshow', back);
      return () => {
        window.removeEventListener('pagehide', leave);
        window.removeEventListener('pageshow', back);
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

/**
 * Which window should tell of the alarms, 0 the best: one that gets them, then one that may play sounds (a browser lets a tab
 * play nothing until somebody clicked in it), then one that is seen.
 */
function alarmRank(window: { hears: boolean; unlocked: boolean; visible: boolean }): number {
  return window.hears ? (window.unlocked ? 0 : 2) + (window.visible ? 0 : 1) : 4;
}

const subscribeVisibility = (listener: () => void) => {
  document.addEventListener('visibilitychange', listener);
  return () => document.removeEventListener('visibilitychange', listener);
};

/** Whether the window is on screen; false in a hidden browser tab. */
const useVisible = () => useSyncExternalStore(subscribeVisibility, () => document.visibilityState !== 'hidden');

/** Web browsers block audio until the user interacts with the page (UIO §9 autoplay banner). */
function useAudioUnlocked(): [boolean, () => void] {
  const { platform } = useOperation();
  const [unlocked, setUnlocked] = useState(platform.kind !== 'web');
  useEffect(() => {
    if (unlocked) {
      return undefined;
    }
    const unlock = () => setUnlocked(true);
    // Not when the button goes down: the banner goes away, the page moves up, and the click would end on something else.
    window.addEventListener('click', unlock, { once: true, capture: true });
    window.addEventListener('keydown', unlock, { once: true });
    return () => {
      window.removeEventListener('click', unlock, { capture: true });
      window.removeEventListener('keydown', unlock);
    };
  }, [unlocked]);
  const unlock = useCallback(() => setUnlocked(true), []);
  return [unlocked, unlock];
}

/** What the sound controls show and do (UIO §9). */
export interface AlarmSound {
  /** The browser lets nothing play until the user interacts with the page. */
  blocked: boolean;
  unlock(): void;
  /** When the mute ends, or `undefined` while not muted. */
  mutedUntil: number | undefined;
  canMute: boolean;
  mute(): void;
  unmute(): void;
}

const AlarmSoundContext = createContext<AlarmSound | undefined>(undefined);

export function useAlarmSound(): AlarmSound {
  const value = useContext(AlarmSoundContext);
  if (value === undefined) {
    throw new Error('AlarmAlerts is missing');
  }
  return value;
}

/**
 * Alarm sounds, pop-ups and the mute state (UIO §9), mounted once by the alarms provider; the controls are
 * `AlarmSoundControls.tsx`. Only new alarms (after the first snapshot) sound or pop up; the critical sound loops while
 * any critical alarm the user may see is unacknowledged.
 */
export function AlarmAlerts(props: { children: ReactNode }) {
  const { platform } = useOperation();
  const { live, open } = useAlarms();
  const permissions = usePermissions();
  const preferences = usePreferences();
  const text = useAlarmText();
  const [unlocked, unlock] = useAudioUnlocked();
  const visible = useVisible();
  const { status } = useLiveStatus();
  const leader = useSoundLeadership(alarmRank({ hears: live.ready && status === 'connected', unlocked, visible }));
  const [mutedUntil, setMutedUntil] = useState(() => preferences.read<number>('alarms.mutedUntil', 0));
  const [now, setNow] = useState(() => Date.now());
  const muted = mutedUntil > now;
  const audible = leader && unlocked && !muted;
  const seen = useRef<Set<string>>(undefined);
  const loop = useRef<SoundHandle>(undefined);

  // Muted or unmuted in another window: this one may be the one that plays.
  useEffect(() => {
    const read = () => {
      setNow(Date.now());
      setMutedUntil(preferences.read<number>('alarms.mutedUntil', 0));
    };
    window.addEventListener('storage', read);
    return () => window.removeEventListener('storage', read);
  }, [preferences]);

  // The title of a hidden tab tells of an alarm until somebody looks at the tab, or another one does the telling.
  const flash = useRef<TitleFlash>(undefined);
  useEffect(() => {
    const created = createTitleFlash(document);
    flash.current = created;
    return () => created.stop();
  }, []);
  useEffect(() => {
    if (visible || !leader) {
      flash.current?.stop();
    }
  }, [visible, leader]);

  // Wake up when the mute ends.
  useEffect(() => {
    if (!muted) {
      return undefined;
    }
    const timer = setTimeout(() => setNow(Date.now()), mutedUntil - now);
    return () => clearTimeout(timer);
  }, [muted, mutedUntil, now]);

  const locked = useLocked();
  const lockedTitle = text.t('alarms.popup.locked');
  useEffect(() => {
    if (locked) {
      flash.current?.change(lockedTitle);
    }
  }, [locked, lockedTitle]);

  // New alarms: one sound for the most urgent band, one pop-up for the most urgent alarm at or above the threshold.
  const latest = useRef({ audible, leader, platform, open, text, preferences, locked });
  useEffect(() => {
    latest.current = { audible, leader, platform, open, text, preferences, locked };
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
        return;
      }
      // Who reads the notification or the title of a locked screen is not known.
      const title = current.locked
        ? words.t('alarms.popup.locked')
        : words.t('alarms.popup.notification', { band: words.band(alarm.band), title: words.title(alarm) });
      if (hidden) {
        flash.current?.start(title);
      }
      if (hidden && host.showOsNotification !== undefined && mayNotify(host, current.preferences)) {
        host.showOsNotification(title, current.locked ? '' : words.state(alarm.state), `/alarms/${alarm.id}`);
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

  // The sound goes off at once, whatever the service says; it is told for the audit only (ALM §7.6).
  const { mutate: tellMuted } = useApiMutation('POST', '/api/v1/alarms/sound/mute');
  const mute = useCallback(() => {
    const until = Date.now() + muteMs;
    preferences.write('alarms.mutedUntil', until);
    setNow(Date.now());
    setMutedUntil(until);
    // Its own key: a press after an answer that was lost is another one, not a repeat.
    tellMuted({ body: { durationSeconds: muteMs / 1000 }, headers: { 'Idempotency-Key': crypto.randomUUID() } });
  }, [preferences, tellMuted]);
  const unmute = useCallback(() => {
    preferences.write('alarms.mutedUntil', 0);
    setMutedUntil(0);
  }, [preferences]);
  const canMute = permissions.has(muteAlarmsPermission);
  const sound = useMemo<AlarmSound>(
    () => ({
      blocked: !unlocked,
      unlock,
      mutedUntil: muted ? mutedUntil : undefined,
      canMute,
      mute,
      unmute,
    }),
    [unlocked, unlock, muted, mutedUntil, canMute, mute, unmute],
  );
  return <AlarmSoundContext.Provider value={sound}>{props.children}</AlarmSoundContext.Provider>;
}
