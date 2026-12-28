import { describe, expect, it } from 'vitest';
import { channels } from '../../shared/bridge.ts';
import { registerBridge, type InvokeEventLike, type SenderContext } from './Bridge.ts';
import { createBridgeRoutes, type BridgeServices } from './routes.ts';

const site = 'https://wp1.site.local:8443';
const profileId = '11111111-1111-4111-8111-111111111111';
const promptId = '22222222-2222-4222-8222-222222222222';

function setup() {
  const handlers = new Map<string, (event: InvokeEventLike, ...args: unknown[]) => unknown>();
  const calls: string[] = [];
  const tokens = new Map<string, string>();
  const services: BridgeServices = {
    info: (id) => ({
      shellVersion: '1.0.0',
      platform: 'linux',
      profileId: id,
      clientInstanceId: 'c',
      tokensPersistent: true,
    }),
    vault: {
      load: (id, key) => tokens.get(`${id}/${key}`),
      save: (id, key, token) => {
        calls.push(`save ${id}/${key}=${token ?? '∅'}`);
        if (token === undefined) {
          tokens.delete(`${id}/${key}`);
        } else {
          tokens.set(`${id}/${key}`, token);
        }
      },
    },
    failover: (id) => {
      calls.push(`failover ${id}`);
      return Promise.resolve();
    },
    openExternal: (url) => {
      calls.push(`external ${url}`);
      return Promise.resolve(true);
    },
    windows: {
      open: (route, options) => {
        calls.push(`open ${route} ${JSON.stringify(options)}`);
      },
      restore: (userKey) => {
        calls.push(`restore ${userKey}`);
      },
      bringToFront: (sender) => {
        calls.push(`front ${String(sender)}`);
      },
      notify: (title, body, route) => {
        calls.push(`notify ${title}|${body}|${route ?? '∅'}`);
      },
      isSoundLeader: (sender) => sender === 1,
    },
    idle: {
      load: (id, user) => ({ last: 1, locked: `${id}/${user}` === `${profileId}/u1` }),
      input: (id, user, at) => calls.push(`idle input ${id} ${user} ${String(at)}`),
      lock: (_id, _user, last) => ({ last, locked: true }),
      open: (id, user, at) => calls.push(`idle open ${id} ${user} ${String(at)}`),
    },
    local: {
      profiles: () => [],
      probe: () => Promise.resolve({}),
      connect: () => Promise.resolve(),
      remove: () => undefined,
      trustModel: () => undefined,
      acceptTrust: (id, name) => {
        calls.push(`accept ${id} ${name}`);
        return Promise.resolve({});
      },
      rejectTrust: () => undefined,
      offlineState: () => ({}),
      retryNow: () => Promise.resolve(),
      about: () => ({}),
      discover: () => Promise.resolve([]),
      workstation: () => undefined,
      enrollWorkstation: (code) => {
        calls.push(`enroll local ${code}`);
        return Promise.resolve(undefined);
      },
    },
    workstation: {
      status: (id) => ({ state: 'notEnrolled', profile: id }),
      enroll: (id, origin, code) => {
        calls.push(`enroll ${id} ${origin} ${code}`);
        return Promise.resolve({ state: 'enrolled' });
      },
      signIn: (id, origin, body) => {
        calls.push(`signIn ${id} ${origin} ${body.login}`);
        return Promise.resolve({ status: 200 });
      },
    },
    kiosk: {
      exit: (sender, login) => {
        calls.push(`kiosk exit ${String(sender)} ${login}`);
        return Promise.resolve('denied');
      },
      cancel: (sender) => {
        calls.push(`kiosk cancel ${String(sender)}`);
      },
    },
  };
  // Window 1 shows the node UI of the profile; window 2 shows a shell page.
  const windows = new Map<number, SenderContext>([
    [1, { profileId, expectedOrigin: site }],
    [2, { profileId: undefined, expectedOrigin: 'app://local' }],
  ]);
  const logs: string[] = [];
  registerBridge({ handle: (channel, listener) => handlers.set(channel, listener) }, createBridgeRoutes(services), {
    senderContext: (id) => windows.get(id),
    log: (m) => logs.push(m),
  });
  const invoke = (channel: string, sender: number, url: string, ...args: unknown[]) => {
    const handler = handlers.get(channel);
    if (handler === undefined) {
      throw new Error(`no handler for ${channel}`);
    }
    return Promise.resolve().then(() =>
      handler({ sender: { id: sender }, senderFrame: { url, parent: null } }, ...args),
    );
  };
  return { handlers, invoke, calls, tokens, logs };
}

describe('IPC bridge', () => {
  it('DSK-U-011 node UI channels answer the profile origin of the sending window only', async () => {
    const { invoke, tokens } = setup();
    tokens.set(`${profileId}/session`, 'r1');
    expect(await invoke(channels.tokensLoad, 1, `${site}/app/desktop/`, 'session')).toBe('r1');
    expect(await invoke(channels.getInfo, 1, `${site}/app/desktop/#/x`)).toMatchObject({ profileId });
    for (const url of [
      'https://evil.example/',
      'https://wp1.site.local/',
      'http://wp1.site.local:8443/',
      'app://local/profiles.html',
      'file:///x',
      '',
    ]) {
      await expect(invoke(channels.tokensLoad, 1, url, 'session')).rejects.toThrow('forbidden');
    }
    // The shell's pages cannot read tokens either, nor can an unknown window.
    await expect(invoke(channels.tokensLoad, 2, 'app://local/profiles.html', 'session')).rejects.toThrow('forbidden');
    await expect(invoke(channels.tokensLoad, 99, `${site}/app/desktop/`, 'session')).rejects.toThrow('forbidden');
  });

  it('DSK-U-039 the idle lock is of the profile of the window, and a wrong time is refused', async () => {
    const { invoke, calls } = setup();
    const page = `${site}/app/desktop/`;
    expect(await invoke(channels.idleLoad, 1, page, 'u1')).toEqual({ last: 1, locked: true });
    expect(await invoke(channels.idleLock, 1, page, 'u1', 5)).toEqual({ last: 5, locked: true });
    await invoke(channels.idleInput, 1, page, 'u1', 6);
    await invoke(channels.idleOpen, 1, page, 'u1', 7);
    expect(calls).toEqual([`idle input ${profileId} u1 6`, `idle open ${profileId} u1 7`]);
    await expect(invoke(channels.idleOpen, 1, page, 'u1', 'now')).rejects.toThrow();
    await expect(invoke(channels.idleOpen, 2, 'app://local/profiles.html', 'u1', 7)).rejects.toThrow('forbidden');
  });

  it('DSK-U-011 shell page channels answer app://local only; the node UI cannot accept a certificate', async () => {
    const { invoke, calls, logs } = setup();
    expect(await invoke(channels.trustAccept, 2, 'app://local/trust.html', promptId, 'Main')).toEqual({});
    await expect(invoke(channels.trustAccept, 1, `${site}/app/desktop/`, promptId, 'Main')).rejects.toThrow(
      'forbidden',
    );
    await expect(invoke(channels.profilesProbe, 1, `${site}/app/desktop/`, 'https://x')).rejects.toThrow('forbidden');
    expect(calls).toEqual([`accept ${promptId} Main`]);
    expect(logs.some((l) => l.includes('refused from https://wp1.site.local:8443'))).toBe(true);
  });

  it('DSK-U-031 DSK-U-032 workstation channels answer the node UI of the profile, with checked arguments', async () => {
    const { invoke, calls } = setup();
    const page = `${site}/app/desktop/`;
    expect(await invoke(channels.workstationStatus, 1, page)).toEqual({ state: 'notEnrolled', profile: profileId });
    expect(await invoke(channels.workstationEnroll, 1, page, 'ABCD-EFGH-JK00')).toEqual({ state: 'enrolled' });
    const body = { login: 'op', password: 'pw', clientKind: 'desktop', clientInstanceId: 'c', workstationId: null };
    expect(await invoke(channels.workstationSignIn, 1, page, body)).toEqual({ status: 200 });
    // Shell pages and other origins get nothing; bodies are strict.
    await expect(invoke(channels.workstationEnroll, 2, 'app://local/profiles.html', 'X')).rejects.toThrow('forbidden');
    await expect(invoke(channels.workstationSignIn, 1, 'https://evil.example/', body)).rejects.toThrow('forbidden');
    for (const bad of [{ ...body, clientKind: 'web' }, { ...body, extra: 1 }, { ...body, password: '' }, 'op:pw']) {
      await expect(invoke(channels.workstationSignIn, 1, page, bad)).rejects.toThrow('invalid arguments');
    }
    await expect(invoke(channels.workstationEnroll, 1, page, 'x'.repeat(41))).rejects.toThrow('invalid arguments');
    expect(calls).toEqual([`enroll ${profileId} ${site} ABCD-EFGH-JK00`, `signIn ${profileId} ${site} op`]);
  });

  it('DSK-U-033 the kiosk exit channels answer shell pages only, with a login and a password', async () => {
    const { invoke, calls } = setup();
    expect(await invoke(channels.kioskExit, 2, 'app://local/kiosk-exit.html', 'admin', 'pw')).toBe('denied');
    await expect(invoke(channels.kioskExit, 1, `${site}/app/desktop/`, 'admin', 'pw')).rejects.toThrow('forbidden');
    await expect(invoke(channels.kioskExit, 2, 'app://local/kiosk-exit.html', 'admin', '')).rejects.toThrow(
      'invalid arguments',
    );
    await expect(invoke(channels.kioskExit, 2, 'app://local/kiosk-exit.html', 'admin')).rejects.toThrow(
      'invalid arguments',
    );
    await invoke(channels.kioskCancel, 2, 'app://local/kiosk-exit.html');
    expect(calls).toEqual(['kiosk exit 2 admin', 'kiosk cancel 2']);
  });

  it('DSK-U-011 messages from subframes and frameless senders are refused', async () => {
    const { handlers } = setup();
    const handler = handlers.get(channels.getInfo);
    await expect(
      Promise.resolve().then(() => handler?.({ sender: { id: 1 }, senderFrame: { url: `${site}/`, parent: {} } })),
    ).rejects.toThrow('forbidden');
    await expect(Promise.resolve().then(() => handler?.({ sender: { id: 1 }, senderFrame: null }))).rejects.toThrow(
      'forbidden',
    );
  });

  it('DSK-U-012 malformed arguments are rejected before any handler runs', async () => {
    const { invoke, calls } = setup();
    const node = `${site}/app/desktop/`;
    for (const args of [
      [],
      [42],
      ['bad key!'],
      ['x'.repeat(101)],
      [{ toString: () => 'session' }],
      ['session', 'extra'],
    ]) {
      await expect(invoke(channels.tokensLoad, 1, node, ...args)).rejects.toThrow('invalid arguments');
    }
    for (const args of [
      ['session', 7],
      ['session', 'x'.repeat(8193)],
      ['session', ''],
      ['session', 'r', 'extra'],
    ]) {
      await expect(invoke(channels.tokensSave, 1, node, ...args)).rejects.toThrow('invalid arguments');
    }
    await expect(invoke(channels.openExternal, 1, node, 'x'.repeat(2049))).rejects.toThrow('invalid arguments');
    await expect(invoke(channels.trustAccept, 2, 'app://local/trust.html', 'not-a-uuid', 'x')).rejects.toThrow(
      'invalid arguments',
    );
    await expect(invoke(channels.failover, 1, node, 'extra')).rejects.toThrow('invalid arguments');
    expect(calls).toEqual([]);
    await invoke(channels.tokensSave, 1, node, 'session', 'r2');
    await invoke(channels.tokensSave, 1, node, 'session', undefined);
    await invoke(channels.failover, 1, node);
    expect(calls).toEqual([`save ${profileId}/session=r2`, `save ${profileId}/session=∅`, `failover ${profileId}`]);
  });

  it('DSK-U-012 only declared channels are registered', () => {
    const { handlers } = setup();
    expect([...handlers.keys()].sort()).toEqual(Object.values(channels).sort());
    expect(handlers.has('wp:eval')).toBe(false);
  });

  it('DSK-U-021 window, notification and sound channels: node UI only, validated, sender window passed', async () => {
    const { invoke, calls } = setup();
    const ui = `${site}/app/desktop/?profile=${profileId}`;
    await invoke(channels.windowsOpen, 1, ui, '/alarms', { kind: 'panel', monitor: 1 });
    await invoke(channels.windowsOpen, 1, ui, '/devices/d1?tab=alarms', undefined);
    await invoke(channels.windowsRestore, 1, ui, 'user-1');
    await invoke(channels.windowsFront, 1, ui);
    await invoke(channels.notify, 1, ui, 'Critical alarm', 'Active', '/alarms/a1');
    await invoke(channels.notify, 1, ui, 'Critical alarm', '');
    expect(await invoke(channels.soundLeader, 1, ui)).toBe(true);
    expect(calls).toEqual([
      'open /alarms {"kind":"panel","monitor":1}',
      'open /devices/d1?tab=alarms {}',
      'restore user-1',
      'front 1',
      'notify Critical alarm|Active|/alarms/a1',
      'notify Critical alarm||∅',
    ]);
    for (const args of [
      ['alarms'],
      ['https://evil.example/'],
      ['//evil.example/x'.replace('//', '/\\')],
      ['/alarms#x'],
      ['//evil.example/x'],
      ['/a b'],
      ['/alarms', { kind: 'dialog' }],
      ['/alarms', { monitor: -1 }],
      ['/alarms', { monitor: 1.5 }],
      ['/alarms', { kind: 'panel', url: 'https://evil.example/' }],
    ]) {
      await expect(invoke(channels.windowsOpen, 1, ui, ...args)).rejects.toThrow('invalid arguments');
    }
    await expect(invoke(channels.notify, 1, ui, '', 'body')).rejects.toThrow('invalid arguments');
    await expect(invoke(channels.notify, 1, ui, 'x'.repeat(201), 'body')).rejects.toThrow('invalid arguments');
    await expect(invoke(channels.windowsOpen, 2, 'app://local/profiles.html', '/alarms')).rejects.toThrow('forbidden');
    await expect(invoke(channels.notify, 2, 'app://local/profiles.html', 'x', 'y')).rejects.toThrow('forbidden');
  });
});
