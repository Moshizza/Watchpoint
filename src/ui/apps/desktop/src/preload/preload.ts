import { contextBridge, ipcRenderer } from 'electron';
import { channels, type WatchpointDesktopBridge } from '../shared/bridge.ts';
import type { ShellPagesApi } from '../shared/shell.ts';

/**
 * Preload (spec DSK §7): runs sandboxed with context isolation, exposes only typed functions that
 * forward to `ipcRenderer.invoke` (never `ipcRenderer` itself). The node UI gets `watchpointDesktop`;
 * the shell's own pages get `watchpointShell`. Main checks the sender's origin and arguments again.
 */
const invoke = (channel: string, ...args: unknown[]) => ipcRenderer.invoke(channel, ...args);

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
  };
  contextBridge.exposeInMainWorld('watchpointDesktop', bridge);
}
