import { contextBridge, ipcRenderer } from 'electron';
import { channels, events, type IdleState, type WatchpointDesktopBridge } from '../shared/bridge.ts';
import type { ShellPagesApi } from '../shared/shell.ts';

/**
 * Preload (spec DSK §7): runs sandboxed with context isolation, exposes only typed functions that
 * forward to `ipcRenderer.invoke` (never `ipcRenderer` itself). The node UI gets `watchpointDesktop`;
 * the shell's own pages get `watchpointShell`. Main checks the sender's origin and arguments again.
 */
const invoke = (channel: string, ...args: unknown[]) => ipcRenderer.invoke(channel, ...args);

/** Subscribes to a main → page event; the page sees the checked value only, never the IPC event. */
function listen<T>(channel: string, accept: (value: unknown) => value is T, listener: (value: T) => void): () => void {
  const handler = (_event: unknown, value: unknown) => {
    if (accept(value)) {
      listener(value);
    }
  };
  ipcRenderer.on(channel, handler);
  return () => {
    ipcRenderer.removeListener(channel, handler);
  };
}

const isBoolean = (value: unknown): value is boolean => typeof value === 'boolean';
const isRoute = (value: unknown): value is string => typeof value === 'string' && value.startsWith('/');
const isIdle = (value: unknown): value is IdleState & { userKey: string } => {
  const state = value as Partial<IdleState & { userKey: string }> | null;
  return typeof state?.userKey === 'string' && typeof state.last === 'number' && typeof state.locked === 'boolean';
};
const windowKind = (): 'main' | 'panel' | 'workspace' => {
  const kind = new URLSearchParams(window.location.search).get('window');
  return kind === 'panel' || kind === 'workspace' ? kind : 'main';
};

if (window.location.protocol === 'app:') {
  const api: ShellPagesApi = {
    profiles: () => invoke(channels.profilesList),
    probe: (url) => invoke(channels.profilesProbe, url),
    connect: (id) => invoke(channels.profilesConnect, id),
    remove: (id) => invoke(channels.profilesRemove, id),
    trustModel: () => invoke(channels.trustModel),
    acceptTrust: (promptId, name) => invoke(channels.trustAccept, promptId, name),
    rejectTrust: (promptId) => invoke(channels.trustReject, promptId),
    offlineState: () => invoke(channels.offlineState),
    retryNow: () => invoke(channels.offlineRetry),
    about: () => invoke(channels.about),
    discover: () => invoke(channels.profilesDiscover),
    workstation: () => invoke(channels.workstationView),
    enrollWorkstation: (code) => invoke(channels.workstationEnrollLocal, code),
    kioskExit: (login, password) => invoke(channels.kioskExit, login, password),
    kioskCancel: async () => {
      await invoke(channels.kioskCancel);
    },
  };
  contextBridge.exposeInMainWorld('watchpointShell', api);
} else {
  const bridge: WatchpointDesktopBridge = {
    getInfo: () => invoke(channels.getInfo),
    tokens: {
      load: (userKey) => invoke(channels.tokensLoad, userKey),
      save: async (userKey, token) => {
        await invoke(channels.tokensSave, userKey, token);
      },
    },
    failover: async () => {
      await invoke(channels.failover);
    },
    openExternal: async (url) => {
      await invoke(channels.openExternal, url);
    },
    windows: {
      open: async (route, options) => {
        await invoke(channels.windowsOpen, route, options);
      },
      restore: async (userKey) => {
        await invoke(channels.windowsRestore, userKey);
      },
      bringToFront: async () => {
        await invoke(channels.windowsFront);
      },
      kind: windowKind,
    },
    notify: async (title, body, route) => {
      await invoke(channels.notify, title, body, route);
    },
    sound: {
      isLeader: () => invoke(channels.soundLeader),
      onLeaderChange: (listener) => listen(events.soundLeader, isBoolean, listener),
    },
    idle: {
      load: (userKey) => invoke(channels.idleLoad, userKey),
      input: async (userKey, at) => {
        await invoke(channels.idleInput, userKey, at);
      },
      lock: (userKey, last) => invoke(channels.idleLock, userKey, last),
      open: async (userKey, at) => {
        await invoke(channels.idleOpen, userKey, at);
      },
      onChange: (listener) =>
        listen(events.idle, isIdle, ({ userKey, last, locked }) => {
          listener(userKey, { last, locked });
        }),
      onPower: (listener) => listen(events.power, isBoolean, listener),
    },
    onNavigate: (listener) => listen(events.navigate, isRoute, listener),
    workstation: {
      status: () => invoke(channels.workstationStatus),
      enroll: (code) => invoke(channels.workstationEnroll, code),
      signIn: (body) => invoke(channels.workstationSignIn, body),
    },
  };
  contextBridge.exposeInMainWorld('watchpointDesktop', bridge);
}
