import type { NotificationAnswer, OperationAppProps, OperationPlatform } from '@watchpoint/operation';

/** What this needs of the browser's window; `Notification` is absent in some browsers. */
export interface NotifyingWindow {
  readonly Notification?: typeof Notification | undefined;
  focus(): void;
  addEventListener(type: 'pagehide', listener: () => void): void;
}

export interface BrowserNotifications {
  platform: Required<Pick<OperationPlatform, 'showOsNotification' | 'notifications'>>;
  /** The routes of clicked notifications. */
  navigation: NonNullable<OperationAppProps['navigation']>;
  /** Takes back what is on the screen: it belongs to a person who signed out, or to a page that is gone. */
  closeAll(): void;
}

/** The notifications of the browser (spec WEB §4): a click brings the tab to the front and opens the route. */
export function createNotifications(browser: NotifyingWindow): BrowserNotifications {
  const listeners = new Set<(route: string) => void>();
  const shown = new Set<Notification>();
  // Chrome on Android has the name and refuses the constructor.
  let refused = false;
  const permission = (): NotificationAnswer =>
    browser.Notification === undefined || refused ? 'unsupported' : browser.Notification.permission;
  const closeAll = () => {
    shown.forEach((notification) => notification.close());
    shown.clear();
  };
  browser.addEventListener('pagehide', closeAll);
  return {
    platform: {
      notifications: {
        permission,
        ask: async () => {
          if (permission() === 'default') {
            await browser.Notification?.requestPermission();
          }
          return permission();
        },
      },
      showOsNotification: (title, body, route) => {
        if (permission() !== 'granted' || browser.Notification === undefined) {
          return;
        }
        let notification: Notification;
        try {
          // One for an alarm, whichever tab shows it.
          notification = new browser.Notification(title, { body, ...(route === undefined ? {} : { tag: route }) });
        } catch {
          refused = true;
          return;
        }
        shown.add(notification);
        notification.onclose = () => shown.delete(notification);
        notification.onclick = () => {
          browser.focus();
          notification.close();
          if (route !== undefined) {
            listeners.forEach((listener) => listener(route));
          }
        };
      },
    },
    navigation: {
      subscribe: (listener) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
    },
    closeAll,
  };
}
