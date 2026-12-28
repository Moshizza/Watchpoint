import type { OperationPlatform } from '../platform.ts';

/** Preference of a person in a browser: the notifications of the browser for alarms (WEB §4). */
export const notificationsPreference = 'alarms.browserNotifications';

/** Whether an alarm may be told with a notification: always on the desktop, in a browser only when the person wants it. */
export function mayNotify(
  platform: Pick<OperationPlatform, 'notifications'>,
  preferences: { read<T>(name: string, fallback: T): T },
): boolean {
  const { notifications } = platform;
  return (
    notifications === undefined ||
    (notifications.permission() === 'granted' && preferences.read(notificationsPreference, false))
  );
}
