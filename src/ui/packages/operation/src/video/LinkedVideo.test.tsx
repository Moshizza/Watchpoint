import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { alarmsExtension } from '../alarms/extension.tsx';
import { alarm } from '../alarms/test-utils.ts';
import { device } from '../test-support/fixtures.ts';
import { problem, renderOperation, type HarnessOptions } from '../test-support/harness.tsx';
import { videoExtension } from './extension.tsx';
import { FakePeer, FakeSocket, installFakes, screenOf } from './fakes.ts';
import { createHead } from './recording.ts';

const raisedAt = '2026-07-14T10:15:00.000Z';
const names: Record<string, string> = { c1: 'Quay', c2: 'Gate', c3: 'Yard', c4: 'Ramp', c5: 'Roof', d1: 'Front door' };
let codes: string[];
let views: string[];
let playback: boolean;
const row = (id: string) => ({
  ...device(id, names[id] ?? id, id.startsWith('c') ? { type: { id: 'acme.dome', version: '2.0.0' } } : {}),
  tags: [],
  attributes: {},
  customFields: {},
});
const routes: NonNullable<HarnessOptions['routes']> = {
  'GET /api/v1/me/permissions': () => ({ permissions: codes }),
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': ({ url }) => ({
    items: (url.searchParams.has('id') ? url.searchParams.getAll('id').flatMap((ids) => ids.split(',')) : ['c1']).map(
      row,
    ),
    nextCursor: null,
  }),
  'GET /api/v1/devices/{id}': ({ params }) => row(params['id'] ?? ''),
  'GET /api/v1/devices/{id}/links': () => ({
    items: views.map((camera) => ({ kind: 'cameraViews', from: camera, to: 'd1' })),
    nextCursor: null,
  }),
  'GET /api/v1/types/{id}/versions/{version}': ({ params }) => ({
    ref: params,
    capabilities: params['id'] === 'acme.dome' ? { video: {} } : {},
    properties: {},
  }),
  'GET /api/v1/alarms/{id}': ({ params }) => ({
    alarm: alarm({ id: params['id'] ?? '', device: 'd1', raisedAt }),
    timeline: [],
  }),
  'GET /api/v1/video/cameras/{id}/capabilities': () => ({ live: true, subStream: true, playback }),
  'POST /api/v1/video/cameras/{id}/live': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
  'POST /api/v1/video/cameras/{id}/playback': () => ({ ticket: 'p', wsUrl: '/video/v1/ws?ticket=p' }),
};
const open = (path: string, options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [alarmsExtension, videoExtension],
    initialEntries: [path],
    ...options,
    routes: { ...routes, ...options.routes },
  });
type Harness = Awaited<ReturnType<typeof open>>;
const asked = ({ server }: Harness) =>
  server.requests
    .filter((r) => /\/(live|playback)$/.test(r.url.pathname))
    .map((r) => [...r.url.pathname.split('/').slice(-2), (r.body as { start?: string }).start]);
const players = (section: HTMLElement) => section.querySelectorAll('[data-player]');
const plays = () =>
  act(async () => {
    FakeSocket.last.onopen?.();
    await Promise.resolve();
    FakePeer.last.ontrack?.({ track: 'the track' });
    screenOf.frames += 7;
  });

beforeEach(() => {
  installFakes();
  codes = ['operate.devices.view', 'operate.alarms.view', 'video.live', 'video.playback'];
  views = ['c1', 'c2'];
  playback = true;
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-044 linked video', () => {
  it('VID-U-044 the details of an alarm show the cameras of its device, live', async () => {
    const h = await open('/alarms/a1');
    const section = await screen.findByTestId('linked-video');
    await waitFor(() => {
      expect(asked(h)).toEqual([
        ['c1', 'live', undefined],
        ['c2', 'live', undefined],
      ]);
    });
    expect(await within(section).findByText('Quay')).toBeTruthy();
    expect(within(section).getByText('Gate')).toBeTruthy();
    const result = await axe.run(section, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations.map((v) => v.id)).toEqual([]);
  });

  it('VID-U-044 the panel of a device shows them too, without an alarm there is nothing to go back to', async () => {
    const h = await open('/devices/d1');
    const section = await screen.findByTestId('linked-video');
    await waitFor(() => {
      expect(asked(h)).toHaveLength(2);
    });
    expect(within(section).queryByRole('button', { name: /10 s before/ })).toBeNull();
    h.unmount();

    // The page of a camera has a tab for it: not once more beside it.
    const camera = await open('/devices/c1');
    await waitFor(() => {
      expect(camera.server.requests.some((r) => r.url.pathname.startsWith('/api/v1/types/acme.dome'))).toBe(true);
    });
    await screen.findByRole('tab', { name: 'Video' });
    expect(screen.queryByTestId('linked-video')).toBeNull();
  });

  it('VID-U-044 a camera that is opened from another page is not shown twice either', async () => {
    const user = userEvent.setup();
    const h = await open('/devices/d1');
    await screen.findByTestId('linked-video');
    await user.type(screen.getByRole('combobox', { name: 'Global search' }), 'Quay');
    await user.click(await screen.findByRole('option', { name: /Quay/ }));
    await user.click(await screen.findByRole('tab', { name: 'Video' }));
    await waitFor(() => {
      expect(asked(h).at(-1)?.slice(0, 2)).toEqual(['c1', 'live']);
    });
    await waitFor(() => {
      expect(screen.queryByTestId('linked-video')).toBeNull();
    });
  });

  it('VID-U-044 not without the right, not without a camera, and an error is said', async () => {
    codes = ['operate.devices.view', 'operate.alarms.view'];
    const without = await open('/alarms/a1');
    await screen.findByTestId('details-title');
    await waitFor(() => {
      expect(without.server.requests.some((r) => r.url.pathname === '/api/v1/me/permissions')).toBe(true);
    });
    expect(screen.queryByTestId('linked-video')).toBeNull();
    expect(asked(without)).toEqual([]);
    without.unmount();

    codes = ['operate.devices.view', 'operate.alarms.view', 'video.live'];
    views = [];
    const none = await open('/alarms/a1');
    await waitFor(() => {
      expect(none.server.requests.some((r) => r.url.pathname.endsWith('/links'))).toBe(true);
    });
    expect(screen.queryByTestId('linked-video')).toBeNull();
    none.unmount();

    await open('/alarms/a1', {
      routes: { 'GET /api/v1/devices/{id}/links': () => problem(503, 'common.unavailable') },
    });
    expect(await screen.findByText(/^The linked cameras could not be read/)).toBeTruthy();
  });

  it('VID-U-131 four cameras play by themselves, the others when they are asked for', async () => {
    const user = userEvent.setup();
    views = ['c1', 'c2', 'c3', 'c4', 'c5'];
    const h = await open('/alarms/a1');
    const section = await screen.findByTestId('linked-video');
    await waitFor(() => {
      expect(asked(h)).toHaveLength(4);
    });
    await user.click(within(section).getByRole('button', { name: 'Show all 5 cameras' }));
    await waitFor(() => {
      expect(players(section)).toHaveLength(5);
    });
    expect(asked(h).at(-1)).toEqual(['c5', 'live', undefined]);
  });
});

describe('VID-U-045 from the alarm', () => {
  it('VID-U-045 plays the recording from 10 s before the alarm, for this camera, and goes back to live', async () => {
    const user = userEvent.setup();
    const h = await open('/alarms/a1');
    const section = await screen.findByTestId('linked-video');
    await user.click(await within(section).findByRole('button', { name: /10 s before the alarm: \W?Gate/ }));
    await waitFor(() => {
      expect(asked(h).at(-1)).toEqual(['c2', 'playback', '2026-07-14T10:14:50.000Z']);
    });
    expect(section.querySelectorAll('[data-profile="recording"]')).toHaveLength(1);
    await plays();
    expect((await within(section).findByText(/^Recording, /)).textContent).toMatch(/:14:5\d/);

    await user.click(within(section).getByRole('button', { name: /Back to live: \W?Gate/ }));
    await waitFor(() => {
      expect(asked(h).at(-1)).toEqual(['c2', 'live', undefined]);
    });
    expect(section.querySelectorAll('[data-profile="recording"]')).toHaveLength(0);
  });

  it('VID-U-045 is not offered without the right or without recordings', async () => {
    codes = ['operate.devices.view', 'operate.alarms.view', 'video.live'];
    const h = await open('/alarms/a1');
    await waitFor(() => {
      expect(asked(h)).toHaveLength(2);
    });
    expect(screen.queryByRole('button', { name: /10 s before/ })).toBeNull();
    h.unmount();
    codes.push('video.playback');
    playback = false;
    const other = await open('/alarms/a1');
    await waitFor(() => {
      expect(asked(other)).toHaveLength(2);
    });
    expect(screen.queryByRole('button', { name: /10 s before/ })).toBeNull();
  });

  it('VID-U-132 a cut recording goes on where it was, not at its beginning', async () => {
    const user = userEvent.setup();
    const h = await open('/alarms/a1');
    const section = await screen.findByTestId('linked-video');
    await user.click(await within(section).findByRole('button', { name: /10 s before the alarm: \W?Gate/ }));
    await waitFor(() => {
      expect(asked(h).at(-1)?.[1]).toBe('playback');
    });
    await plays();
    await within(section).findByText(/^Recording, /);
    const now = Date.now();
    vi.spyOn(Date, 'now').mockImplementation(() => now + 20_000);
    act(() => {
      FakeSocket.last.end();
    });
    await waitFor(
      () => {
        expect(asked(h).filter((r) => r[1] === 'playback')).toHaveLength(2);
      },
      { timeout: 5_000 },
    );
    const again = Date.parse(asked(h).at(-1)?.[2] ?? '');
    expect(again).toBeGreaterThan(Date.parse('2026-07-14T10:15:09Z'));
    expect(again).toBeLessThanOrEqual(Date.parse('2026-07-14T10:15:11Z'));
  });

  it('VID-U-132 the place in a recording moves only while there are pictures, and never before its beginning', () => {
    vi.useFakeTimers({ now: 1_000_000 });
    const head = createHead('2026-07-14T10:14:50Z');
    const start = Date.parse('2026-07-14T10:14:50Z');
    vi.advanceTimersByTime(3_000);
    expect(head.at()).toBe(start);
    head.run();
    vi.advanceTimersByTime(8_000);
    head.run();
    expect(head.at()).toBe(start + 8_000);
    head.hold();
    vi.advanceTimersByTime(60_000);
    expect(head.at()).toBe(start + 8_000);
    head.back(5_000);
    expect(head.at()).toBe(start + 3_000);
    head.back(5_000);
    expect(head.at()).toBe(start);
  });
});
