import type { LiveClient } from '@watchpoint/live';

/** A tab hidden for this long gets only what tells of alarms (spec WEB §6). */
export const hiddenMs = 60_000;
/** Everything else that changes all the time; `alarms` and `system` go on. */
export const pausedTopics = ['devices', 'aggregates', 'events'];

export function pauseWhileHidden(
  page: Pick<Document, 'visibilityState' | 'addEventListener'>,
  live: Pick<LiveClient, 'pause' | 'resume'>,
): void {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const look = () => {
    clearTimeout(timer);
    if (page.visibilityState === 'hidden') {
      timer = setTimeout(() => {
        live.pause(pausedTopics);
      }, hiddenMs);
    } else {
      live.resume();
    }
  };
  page.addEventListener('visibilitychange', look);
  look();
}
