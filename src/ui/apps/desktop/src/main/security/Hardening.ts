import type { FollowedDownload } from '../system/Downloads.ts';
import { extname, normalize, resolve, sep } from 'node:path';

/** Origin of the shell's own pages (spec DSK §1.1, §6). */
export const localOrigin = 'app://local';

/** The origin of the profile currently loaded in the main window, if any. */
export type ActiveOrigin = () => string | undefined;

function parse(url: string): URL | undefined {
  try {
    return new URL(url);
  } catch {
    return undefined;
  }
}

/** Origin of a URL; `app://local` for the shell's pages (the URL parser gives custom schemes a "null" origin). */
export function originOfUrl(url: string): string | undefined {
  const parsed = parse(url);
  if (parsed === undefined) {
    return undefined;
  }
  if (parsed.protocol === 'app:') {
    return parsed.host === 'local' ? localOrigin : undefined;
  }
  return parsed.protocol === 'https:' || parsed.protocol === 'http:' ? parsed.origin : undefined;
}

/**
 * Navigation is allowed only within the active profile origin and `app://local` (spec DSK §6, DSK-U-007),
 * and a page may not navigate itself to the other one: switching between the node UI and the shell's
 * pages is done by the main process (`loadURL`, which does not raise navigation events), so a node page
 * can never open a shell page with parameters of its choosing.
 */
export function isAllowedNavigation(url: string, activeOrigin: string | undefined, currentUrl?: string): boolean {
  const origin = originOfUrl(url);
  if (origin === undefined || !(origin === localOrigin || (activeOrigin !== undefined && origin === activeOrigin))) {
    return false;
  }
  const current =
    currentUrl === undefined || currentUrl === '' || currentUrl === 'about:blank' ? undefined : originOfUrl(currentUrl);
  return current === undefined
    ? currentUrl === undefined || currentUrl === '' || currentUrl === 'about:blank'
    : current === origin;
}

/** An http(s) URL that may be offered to the system browser; other schemes (file:, custom protocols…) never are. */
export function externalTarget(url: string): string | undefined {
  const parsed = parse(url);
  if (
    parsed === undefined ||
    (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') ||
    parsed.username !== '' ||
    parsed.password !== ''
  ) {
    return undefined;
  }
  return parsed.toString();
}

export interface NavigationEventLike {
  preventDefault(): void;
  readonly url?: string;
  /** `false` for a navigation of a frame inside the page. */
  readonly isMainFrame?: boolean;
}

/** The part of Electron's `WebContents` the guards use. */
export interface WebContentsLike {
  on(
    event: 'will-navigate' | 'will-redirect' | 'will-frame-navigate',
    listener: (event: NavigationEventLike, url?: string) => void,
  ): unknown;
  on(event: 'will-attach-webview', listener: (event: { preventDefault(): void }) => void): unknown;
  setWindowOpenHandler(handler: (details: { url: string }) => { action: 'deny' } | { action: 'allow' }): void;
  getURL(): string;
}

/**
 * A frame inside the node's page may show another site (a plan's web page widget, spec SYN §4): https only and never the
 * node's own origin. Which sites those are is the node's `frame-src`; this guard does not know the list.
 */
export function isAllowedFrame(url: string, activeOrigin: string | undefined, pageUrl: string): boolean {
  const parsed = parse(url);
  return (
    parsed?.protocol === 'https:' &&
    parsed.username === '' &&
    parsed.password === '' &&
    activeOrigin !== undefined &&
    originOfUrl(pageUrl) === activeOrigin &&
    parsed.origin !== activeOrigin
  );
}

export interface ExternalLinks {
  /** Asks the user whether to open `url` in the system browser. */
  confirm(url: string): Promise<boolean>;
  open(url: string): Promise<void>;
}

/** Opens an external link after confirmation; returns whether it was opened (spec DSK §6, DSK-U-008). */
export async function openExternalConfirmed(url: string, links: ExternalLinks): Promise<boolean> {
  const target = externalTarget(url);
  if (target === undefined || !(await links.confirm(target))) {
    return false;
  }
  await links.open(target);
  return true;
}

/**
 * Navigation guards of a window (spec DSK §6): in-app navigation stays on the profile origin and
 * `app://local`; other http(s) links go to the system browser after confirmation; `window.open` is
 * always denied in part 1 (shell windows come in part 2); webviews are never attached.
 */
export function guardWebContents(
  contents: WebContentsLike,
  options: { activeOrigin: ActiveOrigin; links: ExternalLinks; log?: (message: string) => void },
): void {
  const onNavigate = (event: NavigationEventLike, legacyUrl?: string) => {
    const url = event.url ?? legacyUrl ?? '';
    if (event.isMainFrame === false) {
      // Nothing a frame asks for is offered to the system: no browser, no other program.
      if (!isAllowedFrame(url, options.activeOrigin(), contents.getURL())) {
        event.preventDefault();
        options.log?.(`frame navigation blocked to ${originOfUrl(url) ?? 'a non-web URL'}`);
      }
      return;
    }
    if (isAllowedNavigation(url, options.activeOrigin(), contents.getURL())) {
      return;
    }
    event.preventDefault();
    options.log?.(`navigation blocked to ${originOfUrl(url) ?? 'a non-web URL'}`);
    void openExternalConfirmed(url, options.links);
  };
  contents.on('will-navigate', onNavigate);
  contents.on('will-frame-navigate', onNavigate);
  contents.on('will-redirect', (event, legacyUrl) => {
    const url = event.url ?? legacyUrl ?? '';
    const allowed =
      event.isMainFrame === false
        ? isAllowedFrame(url, options.activeOrigin(), contents.getURL())
        : isAllowedNavigation(url, options.activeOrigin(), contents.getURL());
    if (!allowed) {
      event.preventDefault();
      options.log?.(`redirect blocked to ${originOfUrl(url) ?? 'a non-web URL'}`);
    }
  });
  contents.setWindowOpenHandler(({ url }) => {
    if (originOfUrl(url) !== options.activeOrigin() && originOfUrl(url) !== localOrigin) {
      void openExternalConfirmed(url, options.links);
    }
    return { action: 'deny' };
  });
  contents.on('will-attach-webview', (event) => {
    event.preventDefault();
    options.log?.('webview attach prevented');
  });
}

const allowedPermissions = new Set(['notifications', 'media', 'fullscreen']);

/**
 * Permission policy (spec DSK §6, DSK-U-009): notifications, media and fullscreen, for the active
 * profile origin only. `media` covers playback only: any capture (`audio`/`video` media types, i.e.
 * microphone or camera) is denied until the intercom feature (M6+).
 */
export function isPermissionAllowed(
  permission: string,
  requestingUrl: string | undefined,
  activeOrigin: string | undefined,
  mediaTypes: readonly string[] = [],
  isMainFrame = false,
): boolean {
  // Writing text to the clipboard ("copy link"): for the node's page itself, never a frame inside it.
  const copies = permission === 'clipboard-sanitized-write' && isMainFrame;
  if (!(allowedPermissions.has(permission) || copies) || activeOrigin === undefined) {
    return false;
  }
  if (requestingUrl === undefined || originOfUrl(requestingUrl) !== activeOrigin) {
    return false;
  }
  return permission !== 'media' || mediaTypes.length === 0;
}

/** The part of Electron's `Session` the policy installs itself on. */
export interface SessionGuardsTarget {
  setPermissionRequestHandler(
    handler: (
      webContents: unknown,
      permission: string,
      callback: (granted: boolean) => void,
      details: { requestingUrl?: string; mediaTypes?: string[]; isMainFrame?: boolean },
    ) => void,
  ): void;
  setPermissionCheckHandler(
    handler: (
      webContents: unknown,
      permission: string,
      requestingOrigin: string,
      details: { mediaType?: string; isMainFrame?: boolean },
    ) => boolean,
  ): void;
  setDevicePermissionHandler(handler: () => boolean): void;
  on(event: 'will-download', listener: (event: { preventDefault(): void }, item: DownloadItemLike) => void): unknown;
}

export interface DownloadItemLike extends FollowedDownload {
  setSaveDialogOptions(options: object): void;
}

/** Permissions, device access and downloads for the session (spec DSK §6). */
export function installSessionGuards(
  target: SessionGuardsTarget,
  options: {
    activeOrigin: ActiveOrigin;
    log?: (message: string) => void;
    /** A download of the node that began. */
    onDownload?: (item: DownloadItemLike) => void;
  },
): void {
  target.setPermissionRequestHandler((_contents, permission, callback, details) => {
    const granted = isPermissionAllowed(
      permission,
      details.requestingUrl,
      options.activeOrigin(),
      details.mediaTypes ?? [],
      details.isMainFrame,
    );
    if (!granted) {
      options.log?.(`permission ${permission} denied`);
    }
    callback(granted);
  });
  target.setPermissionCheckHandler((_contents, permission, requestingOrigin, details) =>
    isPermissionAllowed(
      permission,
      requestingOrigin,
      options.activeOrigin(),
      details.mediaType ? [details.mediaType].filter((t) => t !== 'unknown') : [],
      details.isMainFrame,
    ),
  );
  // HID, serial, USB, Bluetooth: never.
  target.setDevicePermissionHandler(() => false);
  target.on('will-download', (event, item) => {
    const active = options.activeOrigin();
    if (active === undefined || originOfUrl(item.getURL()) !== active) {
      event.preventDefault();
      options.log?.('download blocked from another origin');
      return;
    }
    // Without a save path Electron asks where to save: the user chooses (spec DSK §6).
    item.setSaveDialogOptions({});
    options.onDownload?.(item);
  });
}

/** `BrowserWindow` web preferences (spec DSK §6). */
export function secureWebPreferences(options: { preload: string; devTools: boolean }) {
  return {
    preload: options.preload,
    contextIsolation: true,
    sandbox: true,
    nodeIntegration: false,
    nodeIntegrationInWorker: false,
    nodeIntegrationInSubFrames: false,
    webSecurity: true,
    allowRunningInsecureContent: false,
    webviewTag: false,
    navigateOnDragDrop: false,
    spellcheck: false,
    devTools: options.devTools,
  } as const;
}

/** DevTools only in development, or with `--devtools` when the local policy file allows it (spec DSK §6). */
export function devToolsEnabled(options: { development: boolean; flag: boolean; policyAllows: boolean }): boolean {
  return options.development || (options.flag && options.policyAllows);
}

/** Content Security Policy of the shell's local pages: no network at all, only packaged scripts and styles. */
export const localPageCsp =
  "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";

const contentTypes: Record<string, string> = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.woff2': 'font/woff2',
};

export interface LocalResponse {
  status: number;
  headers: Record<string, string>;
  file?: string;
}

/**
 * Resolves an `app://local/…` request to a packaged file (spec DSK §6 "Protocols"): host must be
 * `local`, the path must stay inside the pages folder, only known file types are served, and every
 * response carries the local CSP.
 */
export function resolveLocalRequest(requestUrl: string, root: string): LocalResponse {
  const headers = { 'Content-Security-Policy': localPageCsp, 'X-Content-Type-Options': 'nosniff' };
  const parsed = parse(requestUrl);
  if (parsed === undefined || parsed.protocol !== 'app:' || parsed.host !== 'local') {
    return { status: 404, headers };
  }
  let path: string;
  try {
    path = decodeURIComponent(parsed.pathname);
  } catch {
    return { status: 400, headers };
  }
  // Plain names only: no dot-dot segments, encoded separators, backslashes or NUL, whatever normalisation would make of them.
  if (
    /%2f|%5c/i.test(parsed.pathname) ||
    !/^\/[A-Za-z0-9._/-]*$/.test(path) ||
    path.split('/').some((segment) => segment === '..' || segment === '.')
  ) {
    return { status: 400, headers };
  }
  const base = resolve(root);
  const file = resolve(base, `.${normalize(path === '/' ? '/profiles.html' : path)}`);
  if (!file.startsWith(base + sep)) {
    return { status: 404, headers };
  }
  const type = contentTypes[extname(file).toLowerCase()];
  if (type === undefined) {
    return { status: 404, headers };
  }
  return { status: 200, headers: { ...headers, 'Content-Type': type }, file };
}
