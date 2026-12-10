import type { BrowserWindow } from 'electron';
import type { WindowEvent, WindowLike } from './WindowSet.ts';

/** A `BrowserWindow` seen through `WindowLike` (spec DSK §9). */
export function electronWindow(window: BrowserWindow): WindowLike {
  const contentsId = window.webContents.id;
  return {
    id: window.id,
    contentsId,
    loadURL: async (url) => {
      try {
        await window.loadURL(url);
      } catch {
        // Reported through did-fail-load.
      }
    },
    getBounds: () => window.getBounds(),
    setBounds: (bounds) => {
      window.setBounds(bounds);
    },
    isMinimized: () => window.isMinimized(),
    isVisible: () => window.isVisible(),
    isFocused: () => window.isFocused(),
    isDestroyed: () => window.isDestroyed(),
    restore: () => {
      window.restore();
    },
    show: () => {
      window.show();
    },
    focus: () => {
      window.focus();
    },
    flashFrame: (flag) => {
      window.flashFrame(flag);
    },
    close: () => {
      window.close();
    },
    send: (channel, ...args) => {
      if (!window.isDestroyed() && !window.webContents.isDestroyed()) {
        window.webContents.send(channel, ...args);
      }
    },
    on: (event: WindowEvent, listener) => {
      // Typed per event by Electron; every event used here takes no argument we need.
      (window.on as (name: string, handler: () => void) => void)(event, listener);
    },
    onClose: (listener) => {
      window.on('close', (event) => {
        listener(() => {
          event.preventDefault();
        });
      });
    },
  };
}
