import { EventEmitter } from 'node:events';
import { describe, expect, it } from 'vitest';
import {
  devToolsEnabled,
  guardWebContents,
  installSessionGuards,
  isAllowedNavigation,
  isPermissionAllowed,
  localPageCsp,
  openExternalConfirmed,
  resolveLocalRequest,
  secureWebPreferences,
  type DownloadItemLike,
  type NavigationEventLike,
  type WebContentsLike,
} from './Hardening.ts';

const site = 'https://wp1.site.local:8443';

function fakeContents(currentUrl: string) {
  const emitter = new EventEmitter();
  let openHandler: ((d: { url: string }) => { action: string }) | undefined;
  const contents = {
    on: (event: string, listener: (...args: unknown[]) => void) => emitter.on(event, listener),
    setWindowOpenHandler: (h: (d: { url: string }) => { action: string }) => {
      openHandler = h;
    },
    getURL: () => currentUrl,
  } as unknown as WebContentsLike;
  const navigate = (kind: string, url: string, isMainFrame?: boolean) => {
    let prevented = false;
    const event: NavigationEventLike = {
      url,
      preventDefault: () => (prevented = true),
      ...(isMainFrame === undefined ? {} : { isMainFrame }),
    };
    emitter.emit(kind, event, url);
    return prevented;
  };
  return { contents, emitter, navigate, open: (url: string) => openHandler?.({ url }) };
}

function links(answer: boolean) {
  const asked: string[] = [];
  const opened: string[] = [];
  return {
    asked,
    opened,
    confirm: (url: string) => {
      asked.push(url);
      return Promise.resolve(answer);
    },
    open: (url: string) => {
      opened.push(url);
      return Promise.resolve();
    },
  };
}
const flush = () => new Promise((r) => setTimeout(r, 0));

describe('navigation guard', () => {
  it('DSK-U-007 allows the profile origin and app://local only, and no switching between them from a page', () => {
    expect(isAllowedNavigation(`${site}/app/desktop/#/explore`, site, `${site}/app/desktop/`)).toBe(true);
    expect(isAllowedNavigation('app://local/offline.html', site, 'app://local/profiles.html')).toBe(true);
    expect(isAllowedNavigation('https://wp1.site.local/app/', site, `${site}/app/`)).toBe(false); // other port
    expect(isAllowedNavigation('http://wp1.site.local:8443/', site, `${site}/`)).toBe(false); // other scheme
    expect(isAllowedNavigation('https://evil.example/', site, `${site}/`)).toBe(false);
    expect(isAllowedNavigation('file:///etc/passwd', site, `${site}/`)).toBe(false);
    expect(isAllowedNavigation('app://other/x.html', site, 'app://local/a.html')).toBe(false);
    expect(isAllowedNavigation('javascript:alert(1)', site, `${site}/`)).toBe(false);
    // A node page cannot open a shell page (nor the reverse) by navigating.
    expect(isAllowedNavigation('app://local/trust.html', site, `${site}/app/desktop/`)).toBe(false);
    expect(isAllowedNavigation(`${site}/app/desktop/`, site, 'app://local/profiles.html')).toBe(false);
    expect(isAllowedNavigation(`${site}/`, undefined, '')).toBe(false);
  });

  it('DSK-U-007 will-navigate, will-frame-navigate and will-redirect are prevented outside the allowed origin', async () => {
    const l = links(false);
    const { contents, navigate } = fakeContents(`${site}/app/desktop/`);
    guardWebContents(contents, { activeOrigin: () => site, links: l });
    expect(navigate('will-navigate', `${site}/app/desktop/#/devices/1`)).toBe(false);
    expect(navigate('will-navigate', 'https://evil.example/')).toBe(true);
    expect(navigate('will-frame-navigate', 'https://evil.example/frame')).toBe(true);
    expect(navigate('will-redirect', 'https://evil.example/r')).toBe(true);
    expect(navigate('will-redirect', `${site}/app/desktop/next`)).toBe(false);
    await flush();
    expect(l.asked).toEqual(['https://evil.example/', 'https://evil.example/frame']);
  });

  it('DSK-U-037 lets a frame in the node page go to https elsewhere, and offers nothing it asks for to the system', async () => {
    const l = links(true);
    const { contents, navigate } = fakeContents(`${site}/app/desktop/`);
    guardWebContents(contents, { activeOrigin: () => site, links: l });
    for (const kind of ['will-frame-navigate', 'will-redirect']) {
      expect(navigate(kind, 'https://intranet.example/wiki', false)).toBe(false);
      for (const url of [
        'http://intranet.example/wiki',
        `${site}/api/v1/me`,
        'https://user@intranet.example/',
        'app://local/trust.html',
        'mailto:someone@example.org',
        'file:///etc/passwd',
      ]) {
        expect(navigate(kind, url, false), `${kind} ${url}`).toBe(true);
      }
      // The main frame is guarded as before.
      expect(navigate(kind, 'https://intranet.example/wiki', true)).toBe(true);
    }
    await flush();
    expect(l.asked.every((url) => url === 'https://intranet.example/wiki')).toBe(true);
    // A frame of a shell page goes nowhere.
    const local = fakeContents('app://local/profiles.html');
    guardWebContents(local.contents, { activeOrigin: () => site, links: links(false) });
    expect(local.navigate('will-frame-navigate', 'https://intranet.example/', false)).toBe(true);
  });

  it('DSK-U-008 external links open in the system browser only after confirmation, http(s) only', async () => {
    const yes = links(true);
    expect(await openExternalConfirmed('https://vendor.example/manual?x=1', yes)).toBe(true);
    expect(yes.opened).toEqual(['https://vendor.example/manual?x=1']);
    const no = links(false);
    expect(await openExternalConfirmed('https://vendor.example/', no)).toBe(false);
    expect(no.opened).toEqual([]);
    const any = links(true);
    for (const url of [
      'file:///etc/passwd',
      'smb://share/x',
      'ms-settings:privacy',
      'javascript:alert(1)',
      'https://user:pw@x.example/',
    ]) {
      expect(await openExternalConfirmed(url, any)).toBe(false);
    }
    expect(any.asked).toEqual([]);

    const l = links(true);
    const { contents, open } = fakeContents(`${site}/app/desktop/`);
    guardWebContents(contents, { activeOrigin: () => site, links: l });
    expect(open('https://vendor.example/doc')).toEqual({ action: 'deny' });
    expect(open(`${site}/app/desktop/#/alarms`)).toEqual({ action: 'deny' });
    await flush();
    expect(l.opened).toEqual(['https://vendor.example/doc']);
  });
});

describe('session guards', () => {
  it('DSK-U-009 permission handler allows notifications, media playback and fullscreen from the profile origin only', () => {
    for (const permission of ['notifications', 'fullscreen', 'media']) {
      expect(isPermissionAllowed(permission, `${site}/app/desktop/`, site)).toBe(true);
      expect(isPermissionAllowed(permission, 'https://evil.example/', site)).toBe(false);
      expect(isPermissionAllowed(permission, `${site}/`, undefined)).toBe(false);
    }
    for (const permission of [
      'geolocation',
      'clipboard-read',
      'clipboard-sanitized-write',
      'openExternal',
      'midi',
      'pointerLock',
      'display-capture',
      'hid',
      'serial',
      'usb',
    ]) {
      expect(isPermissionAllowed(permission, `${site}/`, site)).toBe(false);
    }
    // DSK-U-038: copying is for the node's own page; a frame inside it, another origin and reading stay refused.
    expect(isPermissionAllowed('clipboard-sanitized-write', `${site}/app/desktop/`, site, [], true)).toBe(true);
    expect(isPermissionAllowed('clipboard-sanitized-write', `${site}/app/desktop/`, site, [], false)).toBe(false);
    expect(isPermissionAllowed('clipboard-sanitized-write', 'https://evil.example/', site, [], true)).toBe(false);
    expect(isPermissionAllowed('clipboard-read', `${site}/`, site, [], true)).toBe(false);
    expect(isPermissionAllowed('media', `${site}/`, site, ['audio'])).toBe(false);
    expect(isPermissionAllowed('media', `${site}/`, site, ['video'])).toBe(false);
  });

  it('DSK-U-009 handlers installed on the session apply the policy; devices never; downloads from the profile origin only', () => {
    const session = new EventEmitter() as EventEmitter & Record<string, unknown>;
    let request: ((c: unknown, p: string, cb: (g: boolean) => void, d: object) => void) | undefined;
    let check: ((c: unknown, p: string, o: string, d: object) => boolean) | undefined;
    let device: (() => boolean) | undefined;
    installSessionGuards(
      Object.assign(session, {
        setPermissionRequestHandler: (h: typeof request) => (request = h),
        setPermissionCheckHandler: (h: typeof check) => (check = h),
        setDevicePermissionHandler: (h: typeof device) => (device = h),
      }) as never,
      { activeOrigin: () => site },
    );
    const answers: boolean[] = [];
    request?.({}, 'notifications', (g) => answers.push(g), { requestingUrl: `${site}/app/desktop/` });
    request?.({}, 'media', (g) => answers.push(g), { requestingUrl: `${site}/app/desktop/`, mediaTypes: ['video'] });
    request?.({}, 'geolocation', (g) => answers.push(g), { requestingUrl: `${site}/app/desktop/` });
    expect(answers).toEqual([true, false, false]);
    expect(check?.({}, 'notifications', site, {})).toBe(true);
    expect(check?.({}, 'media', site, { mediaType: 'audio' })).toBe(false);
    expect(device?.()).toBe(false);

    const download = (url: string) => {
      let prevented = false;
      let dialog = false;
      const item = { getURL: () => url, setSaveDialogOptions: () => (dialog = true) } as unknown as DownloadItemLike;
      session.emit('will-download', { preventDefault: () => (prevented = true) }, item);
      return { prevented, dialog };
    };
    expect(download(`${site}/api/v1/reports/1.pdf`)).toEqual({ prevented: false, dialog: true });
    expect(download('https://evil.example/x.exe')).toEqual({ prevented: true, dialog: false });
  });

  it('DSK-U-010 webview attach is prevented and webviews are disabled in web preferences', () => {
    const { contents, emitter } = fakeContents(`${site}/`);
    guardWebContents(contents, { activeOrigin: () => site, links: links(false) });
    let prevented = false;
    emitter.emit('will-attach-webview', { preventDefault: () => (prevented = true) });
    expect(prevented).toBe(true);
    const prefs = secureWebPreferences({ preload: '/p.js', devTools: false });
    expect(prefs).toMatchObject({
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
      webSecurity: true,
      allowRunningInsecureContent: false,
      webviewTag: false,
      spellcheck: false,
      devTools: false,
    });
  });

  it('DSK-U-010 devtools only in development, or with --devtools when the policy allows it', () => {
    expect(devToolsEnabled({ development: false, flag: true, policyAllows: false })).toBe(false);
    expect(devToolsEnabled({ development: false, flag: false, policyAllows: true })).toBe(false);
    expect(devToolsEnabled({ development: false, flag: true, policyAllows: true })).toBe(true);
    expect(devToolsEnabled({ development: true, flag: false, policyAllows: false })).toBe(true);
  });
});

describe('app://local protocol', () => {
  it('DSK-U-007 serves packaged pages only, with the local CSP; no traversal, no other hosts', () => {
    const root = '/opt/watchpoint/local';
    expect(resolveLocalRequest('app://local/trust.html', root)).toMatchObject({
      status: 200,
      file: '/opt/watchpoint/local/trust.html',
    });
    expect(resolveLocalRequest('app://local/', root)).toMatchObject({
      status: 200,
      file: '/opt/watchpoint/local/profiles.html',
    });
    expect(resolveLocalRequest('app://local/assets/a.js', root).headers['Content-Security-Policy']).toBe(localPageCsp);
    // The URL parser already folds `..` and `%2e%2e` segments: what remains can only point inside the root.
    for (const url of ['app://local/../../etc/passwd.html', 'app://local/%2e%2e/%2e%2e/etc/passwd.html']) {
      expect(resolveLocalRequest(url, root).file?.startsWith(`${root}/`)).toBe(true);
    }
    for (const url of [
      'app://local/../../etc/passwd',
      'app://local/..%2f..%2fsecret.html',
      'app://local/..%5c..%5csecret.html',
      'app://local/a%00.html',
      'app://other/trust.html',
      'app://local/secret.txt',
      'https://local/trust.html',
    ]) {
      expect(resolveLocalRequest(url, root).status).not.toBe(200);
    }
    expect(localPageCsp).toContain("connect-src 'none'");
  });
});
