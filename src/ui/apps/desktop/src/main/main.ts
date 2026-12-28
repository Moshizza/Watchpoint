import { randomUUID } from 'node:crypto';
import { existsSync, readFileSync, renameSync, rmSync } from 'node:fs';
import { hostname, release } from 'node:os';
import { join } from 'node:path';
import {
  app,
  type BrowserWindow,
  dialog,
  ipcMain,
  Menu,
  Notification,
  powerMonitor,
  powerSaveBlocker,
  protocol,
  safeStorage,
  screen,
  session,
  shell as electronShell,
} from 'electron';
import log from 'electron-log/main';
import type { NodeInfo, Probe } from './connect/Failover.ts';
import { Bonjour } from 'bonjour-service';
import { browseSites } from './discovery/MdnsBrowser.ts';
import { BridgeRejection, registerBridge } from './ipc/Bridge.ts';
import { events } from '../shared/bridge.ts';
import { IdleKeeper } from './idle/IdleKeeper.ts';
import { createBridgeRoutes } from './ipc/routes.ts';
import { checkAdministrator, KioskGuard, readKioskPolicy } from './kiosk/Kiosk.ts';
import { logRotation, redact, rotate } from './log/redact.ts';
import { ProfileStore } from './profiles/ProfileStore.ts';
import {
  devToolsEnabled,
  installSessionGuards,
  localOrigin,
  openExternalConfirmed,
  resolveLocalRequest,
  type ExternalLinks,
} from './security/Hardening.ts';
import { Shell, type ShellWindow } from './Shell.ts';
import { nodeJsonFiles } from './system/files.ts';
import { clientInstanceId } from './system/InstanceId.ts';
import { machinePolicyFile, policyAllowsDevTools, policyFiles, userDataOverride } from './system/policy.ts';
import { acquireSingleInstance } from './system/SingleInstance.ts';
import { followDownload } from './system/Downloads.ts';
import { mainTexts } from './texts.ts';
import { TokenVault } from './tokens/TokenVault.ts';
import { desktopSignIn, httpsPost, refuseClientCertificates } from './workstation/DesktopSignIn.ts';
import { unverifiedWorkstationName, Workstation, WorkstationStore } from './workstation/Workstation.ts';
import { refuseCertificateErrors, TrustManager } from './trust/TrustManager.ts';
import { probeSite } from './trust/TrustProbe.ts';
import { TrustPrompts } from './trust/TrustPrompts.ts';
import { electronWindow } from './windows/electronWindow.ts';
import { WindowManager } from './windows/WindowManager.ts';
import { remoteFromAppUrl, WindowSet } from './windows/WindowSet.ts';

// Composition root (spec DSK §4–§8): the only module that touches Electron's app lifecycle.

const development = !app.isPackaged;
const here = import.meta.dirname;
const userDataDir = userDataOverride(process.argv);
if (userDataDir !== undefined) {
  app.setPath('userData', userDataDir);
}
const userData = app.getPath('userData');

// Logs (spec DSK §7, §13): userData/logs/shell.log, 5 × 5 MB, every message redacted.
log.transports.file.resolvePathFn = () => join(userData, 'logs', 'shell.log');
log.transports.file.level = 'info';
log.transports.file.maxSize = logRotation.maxSize;
log.transports.file.archiveLogFn = (file) => {
  rotate(file.path, { exists: existsSync, rename: renameSync, remove: (path) => rmSync(path, { force: true }) });
};
log.transports.console.level = development ? 'debug' : false;
log.hooks.push((message) => ({
  ...message,
  data: message.data.map((part: unknown) =>
    typeof part === 'string' ? redact(part) : part instanceof Error ? redact(part.message) : part,
  ),
}));
const info = (message: string) => log.info(message);
const warn = (message: string) => log.warn(message);

// No background calls to Chromium's component updater: the shell talks to its nodes only.
app.commandLine.appendSwitch('disable-component-update');

protocol.registerSchemesAsPrivileged([
  { scheme: 'app', privileges: { standard: true, secure: true, supportFetchAPI: false, corsEnabled: false } },
]);

let windows: WindowManager | undefined;

if (acquireSingleInstance(app, process.argv, () => windows?.main)) {
  app.on('window-all-closed', () => app.quit());
  refuseCertificateErrors(app, info);
  // Pages never present a client certificate; the workstation one is used by the main process (DSK §11.1).
  refuseClientCertificates({ on: (event, listener) => app.on(event, listener as never) }, info);
  // Web contents created by anything but the shell (none in part 1) get no webviews either.
  app.on('web-contents-created', (_event, contents) => {
    contents.on('will-attach-webview', (event) => event.preventDefault());
  });
  void app.whenReady().then(start);
}

async function start(): Promise<void> {
  const texts = mainTexts(app.getLocale());
  const files = nodeJsonFiles;
  const machineFile = machinePolicyFile(process.platform, process.env['ProgramData']);
  const profiles = new ProfileStore({
    files,
    userFile: join(userData, 'profiles.json'),
    policyFiles: policyFiles(process.argv, machineFile),
    newId: randomUUID,
    warn,
  });
  const vault = new TokenVault({ safeStorage, files, file: join(userData, 'tokens.bin'), warn });
  const instanceId = clientInstanceId(files, join(userData, 'instance.json'), randomUUID);
  // Workstation identity (spec DSK §11): the key is kept only where the OS really encrypts it.
  const os = process.platform === 'win32' || process.platform === 'darwin' ? process.platform : 'linux';
  const nodeJson = async (url: string, init?: { method: 'POST'; body: unknown }) => {
    const response = await session.defaultSession.fetch(url, {
      ...(init === undefined
        ? {}
        : { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(init.body) }),
      signal: AbortSignal.timeout(15_000),
      bypassCustomProtocolHandlers: true,
    });
    const text = await response.text();
    let body: unknown;
    try {
      body = text === '' ? undefined : (JSON.parse(text) as unknown);
    } catch {
      body = undefined;
    }
    return { status: response.status, body };
  };
  const workstation = new Workstation({
    store: new WorkstationStore({
      safeStorage,
      files,
      file: join(userData, 'workstation.json'),
      available: vault.persistent,
      warn,
    }),
    post: (url, body) => nodeJson(url, { method: 'POST', body }),
    machine: { name: hostname(), os, osVersion: release() },
    shellVersion: app.getVersion(),
    clientInstanceId: instanceId,
    log: info,
  });
  const prompts = new TrustPrompts({ newId: randomUUID });
  const kioskPolicy = readKioskPolicy(files, {
    machineFile,
    policyFiles: policyFiles(process.argv, machineFile),
    warn,
  });

  // The UI session: pins checked on every connection, permissions and downloads restricted.
  const uiSession = session.defaultSession;
  // Window, trust and shell refer to each other; the shell is created last.
  const late: { shell?: Shell } = {};
  const activeOrigin = () => late.shell?.activeOrigin();
  const trust = new TrustManager({
    activeProfile: () => late.shell?.activeProfile(),
    profiles: () => profiles.list(),
    log: info,
  });
  trust.install(uiSession);
  installSessionGuards(uiSession, {
    activeOrigin,
    log: info,
    onDownload: (item) => {
      followDownload(item, {
        log: info,
        onEnd: (result, name) => {
          windowSet.notify(result === 'saved' ? texts.saved : texts.notSaved, name, undefined);
        },
      });
    },
  });

  protocol.handle('app', (request) => {
    const response = resolveLocalRequest(request.url, join(here, '../renderer'));
    const body = response.file !== undefined && existsSync(response.file) ? readFileSync(response.file) : undefined;
    return body === undefined
      ? new Response(null, { status: response.status === 200 ? 404 : response.status, headers: response.headers })
      : new Response(body, { status: response.status, headers: response.headers });
  });

  const links: ExternalLinks = {
    confirm: async (url) => {
      const owner = windows?.main;
      const options = {
        type: 'question' as const,
        message: texts.openExternal,
        detail: url,
        buttons: [texts.open, texts.cancel],
        defaultId: 1,
        cancelId: 1,
        noLink: true,
      };
      const result = owner ? await dialog.showMessageBox(owner, options) : await dialog.showMessageBox(options);
      return result.response === 0;
    },
    open: (url) => electronShell.openExternal(url),
  };

  const probeNode: Probe = async (baseUrl, timeoutMs) => {
    const response = await uiSession.fetch(new URL('/api/v1/system/info', baseUrl).toString(), {
      signal: AbortSignal.timeout(timeoutMs),
      bypassCustomProtocolHandlers: true,
    });
    if (!response.ok) {
      throw new Error(`system/info answered ${String(response.status)}`);
    }
    return (await response.json()) as NodeInfo;
  };

  const devTools = devToolsEnabled({
    development,
    flag: process.argv.includes('--devtools'),
    policyAllows: policyAllowsDevTools(files, machineFile),
  });
  // Kiosk mode (spec DSK §12): full-screen windows that refuse to close; an administrator checked by the
  // node lets the shell quit.
  let exitPrompt: BrowserWindow | undefined;
  const kiosk =
    kioskPolicy &&
    new KioskGuard({
      policy: kioskPolicy,
      platform: process.platform === 'win32' || process.platform === 'darwin' ? process.platform : 'linux',
      verifyAdministrator: (login, password) =>
        checkAdministrator(
          (url, init) => uiSession.fetch(url, { ...init, bypassCustomProtocolHandlers: true }),
          activeOrigin(),
          login,
          password,
        ),
      showExitPrompt: () => {
        if (exitPrompt !== undefined && !exitPrompt.isDestroyed()) {
          exitPrompt.focus();
          return;
        }
        const prompt = windows?.createDialog('kiosk-exit');
        prompt?.on('closed', () => {
          exitPrompt = undefined;
        });
        exitPrompt = prompt;
      },
      quit: () => app.quit(),
      log: info,
    });
  if (kiosk !== undefined) {
    app.on('before-quit', (event) => {
      if (!kiosk.canQuit()) {
        event.preventDefault();
      }
    });
    powerSaveBlocker.start('prevent-display-sleep');
    info(`kiosk mode: profile ${kiosk.policy.profileId}, ${String(kiosk.policy.windows.length)} more window(s)`);
  }
  const promptContentsId = () =>
    exitPrompt === undefined || exitPrompt.isDestroyed() ? undefined : exitPrompt.webContents.id;

  windows = new WindowManager({
    preload: join(here, '../preload/preload.cjs'),
    devTools,
    texts,
    activeOrigin,
    links,
    onLoadFailed: () => void late.shell?.loadFailed(),
    // A renderer that keeps crashing: try the next node, else the offline page and its retry (§13).
    onRendererGaveUp: () => void late.shell?.loadFailed(),
    kiosk,
    log: info,
  });

  // Secondary windows, saved layouts, notifications and the sound leader (spec DSK §9).
  const manager = windows;
  const notifications = new Set<Notification>();
  const windowSet = new WindowSet({
    screen,
    files,
    file: join(userData, 'windows.json'),
    createWindow: (_kind, bounds) => electronWindow(manager.createSecondary(bounds)),
    platform: process.platform === 'win32' || process.platform === 'darwin' ? process.platform : 'linux',
    bounceDock: () => {
      app.dock?.bounce('critical');
    },
    confirmCloseAll: async () => {
      const owner = manager.main;
      const options = {
        type: 'question' as const,
        message: texts.closeAll,
        detail: texts.closeAllDetail,
        buttons: [texts.closeAllConfirm, texts.cancel],
        defaultId: 0,
        cancelId: 1,
        noLink: true,
      };
      const result = owner ? await dialog.showMessageBox(owner, options) : await dialog.showMessageBox(options);
      return result.response === 0;
    },
    showNotification: (content, onClick) => {
      if (!Notification.isSupported()) {
        info('notifications are not supported on this system');
        return;
      }
      // Silent: the operation UI plays the alarm sounds itself (UIO §9). Kept referenced until used.
      const notification = new Notification({ title: content.title, body: content.body, silent: true });
      notifications.add(notification);
      notification.on('click', () => {
        notifications.delete(notification);
        onClick();
      });
      notification.on('close', () => notifications.delete(notification));
      notification.show();
    },
    log: info,
  });
  const shellWindow: ShellWindow = {
    loadRemote: async (url) => {
      windowSet.setRemote(remoteFromAppUrl(url));
      await manager.loadRemote(url);
      // Multi-screen walls: the policy's windows, reopened each time the main window reaches a node.
      for (const wall of kiosk?.policy.windows ?? []) {
        windowSet.open(wall.route, { kind: 'workspace', monitor: wall.monitor });
      }
    },
    loadLocal: async (page) => {
      windowSet.setRemote(undefined);
      await manager.loadLocal(page);
    },
    setInsecureFlag: (insecure) => {
      manager.setInsecureFlag(insecure);
    },
  };

  // The idle lock is one for all windows of a person, and outlives them (spec DSK §9).
  const idle = new IdleKeeper({
    files,
    file: join(userData, 'idle.json'),
    changed: (userKey, state) => {
      windowSet.broadcast(events.idle, { userKey, ...state });
    },
  });
  powerMonitor.on('suspend', () => {
    windowSet.broadcast(events.power, false);
  });
  powerMonitor.on('resume', () => {
    windowSet.broadcast(events.power, true);
  });

  const current = new Shell({
    profiles,
    tokens: {
      removeProfile: (profileId) => {
        vault.removeProfile(profileId);
        idle.removeProfile(profileId);
        workstation.remove(profileId);
      },
    },
    prompts,
    window: shellWindow,
    probeNode,
    // A fresh in-memory session per probe: the untrusted first connection never touches the UI session.
    probeSite: (url) => probeSite(url, session.fromPartition(`probe-${randomUUID()}`, { cache: false })),
    timers: { setTimeout, clearTimeout: (handle) => clearTimeout(handle as NodeJS.Timeout), now: Date.now },
    development,
    developmentUrl: process.env['WATCHPOINT_DEV_URL'],
    kiosk: kiosk && { profileId: kiosk.policy.profileId, route: kiosk.policy.route },
    log: info,
  });
  late.shell = current;
  trust.onMismatch((mismatch) => current.pinMismatch(mismatch));

  registerBridge(
    ipcMain,
    createBridgeRoutes({
      info: (profileId) => {
        const workstationId = workstation.workstationId(profileId);
        const workstationName = unverifiedWorkstationName(hostname());
        return {
          shellVersion: app.getVersion(),
          platform: process.platform === 'win32' || process.platform === 'darwin' ? process.platform : 'linux',
          profileId,
          clientInstanceId: instanceId,
          ...(workstationId === undefined ? {} : { workstationId }),
          ...(workstationName === undefined ? {} : { workstationName }),
          tokensPersistent: vault.persistent,
          kiosk: kiosk !== undefined,
        };
      },
      workstation: {
        status: (profileId) => workstation.status(profileId),
        enroll: async (profileId, origin, code) => {
          const profile = profiles.get(profileId);
          return profile === undefined
            ? { state: 'notEnrolled', error: 'rejected' }
            : await workstation.enroll(profile, origin, code);
        },
        signIn: async (profileId, origin, body) => {
          const profile = profiles.get(profileId);
          const identity = workstation.identity(profileId);
          if (profile === undefined || identity === undefined) {
            return { status: 0 };
          }
          // The node's current mTLS port (system/info, DSK §11.1), asked through the UI session (pins apply).
          const port = await nodeJson(new URL('/api/v1/system/info', origin).toString())
            .then((answer) => (answer.body as { desktopSignInPort?: unknown } | undefined)?.desktopSignInPort)
            .catch(() => undefined);
          return desktopSignIn(
            {
              origin,
              port: typeof port === 'number' ? port : undefined,
              profile,
              identity,
              body,
            },
            httpsPost,
            info,
          );
        },
      },
      vault,
      idle,
      failover: (profileId) => current.failover(profileId),
      openExternal: (url) => openExternalConfirmed(url, links),
      windows: {
        open: (route, options) => {
          windowSet.open(route, {
            ...(options.kind === undefined ? {} : { kind: options.kind }),
            ...(options.monitor === undefined ? {} : { monitor: options.monitor }),
          });
        },
        restore: (userKey) => {
          // Kiosk mode: the policy fixes the windows; no saved layout comes back.
          if (kiosk === undefined) {
            windowSet.restore(userKey);
          }
        },
        bringToFront: (senderId) => {
          windowSet.bringToFront(senderId);
        },
        notify: (title, body, route) => {
          windowSet.notify(title, body, route);
        },
        isSoundLeader: (senderId) => windowSet.isSoundLeader(senderId),
      },
      local: {
        profiles: () => current.profilesView(),
        probe: (url) => current.probe(url),
        connect: (id) => current.connect(id),
        remove: (id) => {
          current.remove(id);
        },
        trustModel: () => current.trustModel(),
        acceptTrust: (promptId, name) => current.acceptTrust(promptId, name),
        rejectTrust: (promptId) => {
          current.rejectTrust(promptId);
        },
        offlineState: () => current.offlineState(),
        retryNow: () => current.retryNow(),
        about: () => ({
          shellVersion: app.getVersion(),
          electron: process.versions.electron,
          chrome: process.versions.chrome,
          node: process.versions.node,
          clientInstanceId: instanceId,
          tokensPersistent: vault.persistent,
        }),
        discover: () => browseSites(() => new Bonjour(), { log: info }),
        workstation: () => {
          const profile = current.activeProfile();
          return profile && { profileName: profile.name, ...workstation.status(profile.id) };
        },
        enrollWorkstation: async (code) => {
          const profile = current.activeProfile();
          if (profile === undefined) {
            return undefined;
          }
          const origin = await current.activeNodeOrigin();
          const status =
            origin === undefined
              ? { ...workstation.status(profile.id), error: 'unreachable' as const }
              : await workstation.enroll(profile, origin, code);
          return { profileName: profile.name, ...status };
        },
      },
      kiosk: {
        exit: (senderId, login, password) => {
          if (kiosk === undefined || senderId !== promptContentsId()) {
            throw new BridgeRejection('forbidden');
          }
          return kiosk.attemptExit(login, password);
        },
        cancel: (senderId) => {
          if (senderId === promptContentsId()) {
            exitPrompt?.close();
          }
        },
      },
    }),
    {
      // Every shell window shows the active profile's node UI or a shell page (secondary windows only the former).
      senderContext: (senderId) =>
        senderId === promptContentsId()
          ? { profileId: undefined, expectedOrigin: localOrigin }
          : windowSet.has(senderId)
            ? current.senderContext()
            : undefined,
      log: warn,
    },
  );

  Menu.setApplicationMenu(
    kiosk !== undefined
      ? null
      : Menu.buildFromTemplate([
          ...(process.platform === 'darwin' ? [{ role: 'appMenu' as const }] : []),
          {
            label: 'Watchpoint',
            submenu: [
              { label: texts.sites, click: () => void current.showPage('profiles') },
              { label: texts.about, click: () => void current.showPage('about') },
              { type: 'separator' },
              { label: texts.quit, role: 'quit' },
            ],
          },
          { role: 'editMenu' },
          {
            role: 'viewMenu',
            submenu: [
              { role: 'reload' },
              { role: 'togglefullscreen' },
              { role: 'resetZoom' },
              { role: 'zoomIn' },
              { role: 'zoomOut' },
              ...(devTools ? [{ role: 'toggleDevTools' as const }] : []),
            ],
          },
        ]),
  );

  info(`shell ${app.getVersion()} started${development ? ' (development)' : ''}`);
  windowSet.attachMain(electronWindow(windows.create()));
  await current.start();
}
