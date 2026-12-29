import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { alarmsExtension } from '../alarms/extension.tsx';
import { alarm } from '../alarms/test-utils.ts';
import type { OperationPlatform } from '../platform.ts';
import { kioskCloseMs } from '../shell/popups.tsx';
import { device } from '../test-support/fixtures.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { FakePeer, FakeSocket, installFakes, screenOf } from '../video/fakes.ts';
// What a node answered (AUT-I-028), not written by hand.
import answers from './answers.testdata.json';
import { automationsExtension } from './extension.tsx';
import { retryMs } from './ScreenPanels.tsx';

const real = answers.screen;
const [gate] = real.cameras as [(typeof real.cameras)[number]];
const plain = (node: Element | null | undefined) => (node?.textContent ?? '').replace(/[\u2066-\u2069]/g, '');
const panels = () => screen.queryAllByTestId('automation-screen');
/** What the node says of each run: the time it has is from now on. */
let shown: Record<string, () => Response | object>;
const lasting = (ms: number, change: object = {}) => ({
  ...real,
  at: new Date().toISOString(),
  until: new Date(Date.now() + ms).toISOString(),
  ...change,
});

async function start(options: { platform?: Partial<OperationPlatform>; routes?: Record<string, Handler> } = {}) {
  const h = await renderOperation({
    signedIn: true,
    extensions: [automationsExtension, alarmsExtension],
    initialEntries: ['/explore'],
    storage: { 'wp.user-1.alarms.popupBand': '"critical"' },
    ...(options.platform === undefined ? {} : { platform: options.platform }),
    routes: {
      'GET /api/v1/me/permissions': () => ({ permissions: ['operate.devices.view', 'video.live'] }),
      'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices/{id}': ({ params }) => device(params['id'] ?? '', 'Front door'),
      'GET /api/v1/automation-screens/{run}/{number}': ({ params }) =>
        shown[params['run'] ?? '']?.() ?? problem(404, 'aut.screen.not_found'),
      'GET /api/v1/video/cameras/{id}/capabilities': () => ({ live: true, subStream: true, snapshot: true }),
      'POST /api/v1/video/cameras/{id}/live': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
      ...options.routes,
    },
  });
  await waitFor(() => {
    expect(h.live.subscriptions.get('popups')).toBeDefined();
  });
  act(() => {
    h.live.emitSnapshot('popups', [], 1);
  });
  let sequence = 10;
  return {
    ...h,
    /** An automation shows something, or no longer. */
    popup: (automation: string, run: string, removed = false) => {
      act(() => {
        h.live.emitDelta(
          'popups',
          { kind: 'automation', id: automation, occasion: `${run}/2`, removed, restored: false },
          sequence++,
        );
      });
    },
  };
}

beforeEach(() => {
  installFakes();
  shown = { r1: () => lasting(300_000) };
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('what an automation shows', () => {
  it('AUT-U-221 text, name and live cameras come up beside the work, said once, without the focus, below an alarm', async () => {
    shown['r1'] = () => lasting(300_000, { hidden: 2 });
    const h = await start();
    const focused = document.activeElement;
    h.popup('a', 'r1');
    await waitFor(() => {
      expect(panels()).toHaveLength(1);
    });
    const [panel] = panels() as [HTMLElement];
    expect(plain(panel)).toMatch(/^Film it .*Look at the gate.*Camera 0001.*2 more cameras that you may not see$/);
    expect(document.activeElement).toBe(focused);
    await waitFor(() => {
      expect(panel.querySelector('[data-player="connecting"]')).not.toBeNull();
    });
    await act(async () => {
      FakeSocket.last.onopen?.();
      await Promise.resolve();
      FakePeer.last.ontrack?.({ track: 'the track' });
      screenOf.frames += 7;
    });
    await waitFor(() => {
      expect(panel.querySelector('[data-player="playing"]')).not.toBeNull();
    });
    const area = screen.getByTestId('popups');
    const said = 'The automation Film it shows one camera. Look at the gate';
    expect(within(area).getAllByRole('status').map(plain)).toContain(said);
    expect((await axe.run(area, { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([]);

    // An alarm that comes later stands above it.
    act(() => {
      h.live.emitSnapshot('alarms', [alarm({ id: 'x', titleKey: 'alarms.title', titleArgs: { name: 'Fire' } })], 1);
      h.live.emitDelta('popups', { kind: 'alarm', id: 'x', occasion: 'raised', removed: false, restored: false }, 90);
    });
    const card = await screen.findByTestId('alarm-popup');
    expect(card.compareDocumentPosition(panel) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    // Closed here, its stream ends and it does not come back for the same step.
    fireEvent.click(within(panel).getByRole('button', { name: /^Close what the automation/ }));
    expect(panels()).toHaveLength(0);
    expect(FakeSocket.last.closed).toBe(true);
    h.popup('a', 'r1');
    expect(panels()).toHaveLength(0);
  });

  it('AUT-U-222 it goes when its time is over, when the right ends, and for a later one of the same automation', async () => {
    // The clock of the node is an hour ahead of this one, and counts.
    const ahead = 3_600_000;
    shown = {
      r1: () => lasting(ahead + 300_000, { text: 'first' }),
      r2: () => lasting(ahead + 300_000, { text: 'second' }),
      short: () => lasting(ahead + 300, { text: 'short', cameras: [] }),
    };
    const h = await start();
    h.live.serverTimeOffsetMs = ahead;
    h.popup('a', 'r1');
    await screen.findByText('first');
    h.popup('a', 'r2');
    await screen.findByText('second');
    expect(panels()).toHaveLength(1);

    // The text alone, for its own time.
    h.popup('b', 'short');
    await screen.findByText('short');
    await waitFor(() => {
      expect(screen.queryByText('short')).toBeNull();
    });
    expect(panels()).toHaveLength(1);

    // A right ends: asked again, first with fewer cameras, then not at all.
    shown['r2'] = () => lasting(ahead + 300_000, { text: 'second', cameras: [], hidden: 1 });
    act(() => {
      h.live.changeRights();
    });
    await waitFor(() => {
      expect(plain(panels()[0])).toContain('One more camera that you may not see');
    });
    expect(screen.queryByTestId('screen-camera')).toBeNull();
    shown = {};
    act(() => {
      h.live.changeRights();
    });
    await waitFor(() => {
      expect(panels()).toHaveLength(0);
    });
  });

  it('AUT-U-229 a request that fails is made again until the node answers; only what is not there ends it', async () => {
    const failures = [() => problem(503, 'http.503'), () => Promise.reject(new TypeError('no network'))];
    let asked = 0;
    const h = await start({
      routes: {
        'GET /api/v1/automation-screens/{run}/{number}': ({ params }) => {
          asked += 1;
          return params['run'] === 'gone'
            ? problem(404, 'aut.screen.not_found')
            : (failures.shift()?.() ?? lasting(300_000, { cameras: [] }));
        },
      },
    });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    h.popup('a', 'r1');
    for (const count of [1, 2]) {
      await waitFor(() => {
        expect(asked).toBe(count);
      });
      expect(panels()).toHaveLength(0);
      await act(() => vi.advanceTimersByTimeAsync(retryMs));
    }
    await waitFor(() => {
      expect(plain(panels()[0])).toContain('Look at the gate');
    });
    expect(asked).toBe(3);

    h.popup('b', 'gone');
    await waitFor(() => {
      expect(asked).toBe(4);
    });
    await act(() => vi.advanceTimersByTimeAsync(5 * retryMs));
    expect(asked).toBe(4);
    expect(panels()).toHaveLength(1);
  });

  it('AUT-U-225 the three newest are there, and an older one comes back when one is closed', async () => {
    shown = Object.fromEntries(['1', '2', '3', '4'].map((n) => [n, () => lasting(300_000, { text: `Text ${n}` })]));
    const h = await start();
    for (const n of ['1', '2', '3', '4']) {
      h.popup(`automation-${n}`, n);
    }
    const texts = () => panels().map((panel) => /Text \d/.exec(plain(panel))?.[0]);
    await waitFor(() => {
      expect(texts()).toEqual(['Text 4', 'Text 3', 'Text 2']);
    });
    fireEvent.click(within(panels()[0] as HTMLElement).getByRole('button', { name: /^Close/ }));
    await waitFor(() => {
      expect(texts()).toEqual(['Text 3', 'Text 2', 'Text 1']);
    });
  });

  it('AUT-U-226 without a stream left there is one picture of now, and the reason', async () => {
    let taken = 0;
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:still');
    const h = await start({
      routes: {
        'POST /api/v1/video/cameras/{id}/live': () => problem(429, 'video.limit.reached'),
        'POST /api/v1/video/cameras/{id}/snapshot': () => {
          taken += 1;
          return { id: 'f1', name: 'now.jpg' };
        },
        'GET /api/v1/files/{id}/content': () => new Response('x', { headers: { 'Content-Type': 'image/jpeg' } }),
      },
    });
    h.popup('a', 'r1');
    const still = await screen.findByTestId('screen-still');
    expect(still.getAttribute('src')).toBe('blob:still');
    expect(plain(screen.getByTestId('screen-camera'))).toContain('Trying again');
    // The player asks again by itself: the same picture stays.
    const asked = () => h.server.requests.filter((r) => r.url.pathname.endsWith('/live')).length;
    await waitFor(
      () => {
        expect(asked()).toBeGreaterThan(1);
      },
      { timeout: 5_000 },
    );
    expect(screen.getByTestId('screen-still')).toBe(still);
    expect(taken).toBe(1);
    expect(gate.name).toBe('Camera 0001');
  });

  it('AUT-U-227 in kiosk mode, where nobody closes it, it stays for the time of the automation and then goes by itself', async () => {
    shown['r1'] = () => lasting(kioskCloseMs + 30_000, { cameras: [] });
    const h = await start({ platform: { kind: 'desktop', kiosk: true } });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    h.popup('a', 'r1');
    await waitFor(() => {
      expect(panels()).toHaveLength(1);
    });
    act(() => {
      vi.advanceTimersByTime(kioskCloseMs + 10_000);
    });
    expect(panels()).toHaveLength(1);
    act(() => {
      vi.advanceTimersByTime(20_000);
    });
    expect(panels()).toHaveLength(0);
  });
});
