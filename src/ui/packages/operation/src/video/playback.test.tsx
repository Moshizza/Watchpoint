import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { device } from '../test-support/fixtures.ts';
import { problem, renderOperation, type HarnessOptions } from '../test-support/harness.tsx';
import { videoExtension } from './extension.tsx';
import { FakePeer, FakeSocket, installFakes, screenOf } from './fakes.ts';

const names: Record<string, string> = { c1: 'Quay', c2: 'Gate', c3: 'Yard' };
const row = (id: string) => ({
  ...device(id, names[id] ?? id, { type: { id: 'acme.dome', version: '2.0.0' } }),
  tags: [],
  attributes: {},
  customFields: {},
});
let codes: string[];
/** As a node answers (simulated camera). */
const can = {
  live: true,
  subStream: true,
  playback: true,
  playbackSpeeds: [0.5, 2, 4, 8],
  ptz: ['continuousMove', 'presets', 'home', 'clickToCentre', 'areaZoom'],
  exportFormats: ['application/zip'],
  exportPassword: false,
  bookmarks: true,
  audio: false,
  snapshot: true,
};
const ticket = () => ({
  ticket: 't',
  expiresAt: '2026-12-28T04:49:51.609Z',
  wsUrl: '/video/v1/ws?ticket=t',
  profile: 'main',
  codec: 'h264',
  audio: false,
});
const routes: NonNullable<HarnessOptions['routes']> = {
  'GET /api/v1/me/permissions': () => ({ permissions: codes }),
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
  'GET /api/v1/devices': ({ url }) => ({
    items: url.searchParams
      .getAll('id')
      .flatMap((ids) => ids.split(','))
      .map(row),
    nextCursor: null,
  }),
  'GET /api/v1/devices/{id}': ({ params }) => row(params['id'] ?? ''),
  'GET /api/v1/devices/{id}/links': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/types/{id}/versions/{version}': ({ params }) => ({
    ref: params,
    capabilities: { video: {} },
    properties: {},
  }),
  'GET /api/v1/video/cameras/{id}/capabilities': () => can,
  'GET /api/v1/video/cameras/{id}/timeline': ({ url }) => {
    const from = url.searchParams.get('from') ?? '';
    const later = (minutes: number) => new Date(Date.parse(from) + minutes * 60_000).toISOString();
    return {
      recordings: [{ from, to: later(55) }],
      motion: [{ from: later(20), to: later(21) }],
      // Nobody marks what is not recorded yet: one of the last 45 minutes, whatever the time is.
      bookmarks: [later(10), later(40)]
        .filter((at) => Date.parse(at) <= Date.now())
        .map((at) => ({ at, duration: null, text: 'Lorry' })),
    };
  },
  'POST /api/v1/video/cameras/{id}/live': ticket,
  'POST /api/v1/video/cameras/{id}/playback': ticket,
};
const wallOf = (...cameras: string[]) => ({
  'wp.user-1.video.wall': JSON.stringify({
    shape: '2x2',
    columns: 5,
    rows: 3,
    tiles: cameras.map((camera) => ({ camera, stream: 'auto' })),
  }),
});
const open = (options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [videoExtension],
    initialEntries: ['/video'],
    ...options,
    routes: { ...routes, ...options.routes },
  });
type Harness = Awaited<ReturnType<typeof open>>;
const requests = ({ server }: Harness) =>
  server.requests
    .filter((r) => r.url.pathname.endsWith('/playback'))
    .map((r) => {
      const { start, speed } = r.body as { start: string; speed: number };
      return { camera: r.url.pathname.split('/').at(-2), at: Date.parse(start), speed };
    });
const plays = (socket = FakeSocket.last) =>
  act(async () => {
    socket.onopen?.();
    await Promise.resolve();
    FakePeer.last.ontrack?.({ track: 'the track' });
    screenOf.frames += 7;
  });
const tile = (number: number) => screen.getByTestId(`tile-${number}`);
const button = (name: string | RegExp, within_: HTMLElement = screen.getByTestId('playback')) =>
  within(within_).getByRole('button', { name });
/** Plays the recording of the camera's own page from 30 s ago. */
const onPage = async (options: HarnessOptions = {}) => {
  const user = userEvent.setup();
  const h = await open({ initialEntries: ['/devices/c1'], ...options });
  await user.click(await screen.findByRole('tab', { name: 'Video' }));
  await user.click(await screen.findByRole('button', { name: 'Again from 30 s ago' }));
  await waitFor(() => {
    expect(requests(h)).toHaveLength(1);
  });
  return { h, user };
};
const slider = () => screen.getByRole('slider', { name: /^Time line of/ });
const lineIs = (width: number) =>
  vi.spyOn(slider(), 'getBoundingClientRect').mockReturnValue({ left: 0, width, top: 0, height: 64 } as DOMRect);
const range = () => ({
  from: Number(slider().getAttribute('aria-valuemin')) * 1000,
  to: Number(slider().getAttribute('aria-valuemax')) * 1000,
});

beforeEach(() => {
  installFakes();
  codes = ['operate.devices.view', 'video.live', 'video.playback'];
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-049 instant replay', () => {
  it('VID-U-049 a live tile goes back 10 s, once more from there, and is live again', async () => {
    const user = userEvent.setup();
    const h = await open({ storage: wallOf('c1', 'c2') });
    const back = await within(tile(1)).findByRole('button', { name: 'Again from 10 s ago' });
    expect(screen.queryByTestId('playback')).toBeNull();
    const before = Date.now();
    await user.click(back);
    await waitFor(() => {
      expect(requests(h)).toHaveLength(1);
    });
    const [first] = requests(h);
    expect(first).toMatchObject({ camera: 'c1', speed: 1 });
    expect(Math.abs((first?.at ?? 0) - (before - 10_000))).toBeLessThan(2_000);
    // The bar is for the tile; the other one stays live.
    expect(screen.getByRole('region', { name: /^Recording of .?Quay/ })).toBeTruthy();
    expect(tile(2).querySelector('[data-profile="recording"]')).toBeNull();

    await user.click(button('Again from 30 s ago', tile(1)));
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    expect(Math.abs((requests(h)[1]?.at ?? 0) - ((first?.at ?? 0) - 30_000))).toBeLessThan(100);

    await user.click(button('Back to live', tile(1)));
    expect(screen.queryByTestId('playback')).toBeNull();
    expect(tile(1).querySelector('[data-profile="recording"]')).toBeNull();
  });

  it('VID-U-049 not without the right, and not for a camera without recordings', async () => {
    codes = ['operate.devices.view', 'video.live'];
    const without = await open({ storage: wallOf('c1') });
    await within(tile(1)).findByLabelText('Stream');
    expect(screen.queryByRole('button', { name: /^Again from/ })).toBeNull();
    without.unmount();

    codes = ['operate.devices.view', 'video.live', 'video.playback'];
    await open({
      storage: wallOf('c1'),
      routes: { 'GET /api/v1/video/cameras/{id}/capabilities': () => ({ ...can, playback: false }) },
    });
    await within(tile(1)).findByLabelText('Stream');
    expect(screen.queryByRole('button', { name: /^Again from/ })).toBeNull();
  });
});

describe('VID-U-047 the controls', () => {
  it('VID-U-047 another speed is a new request from the same place; only what the camera can is offered', async () => {
    const { h, user } = await onPage();
    const speed = screen.getByLabelText('Speed');
    expect(
      within(speed)
        .getAllByRole('option')
        .map((o) => o.textContent),
    ).toEqual(['0.5×', '1×', '2×', '4×', '8×']);
    await user.selectOptions(speed, '4×');
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    const [first, second] = requests(h);
    expect(second).toMatchObject({ at: first?.at, speed: 4 });
  });

  it('VID-U-047 goes to a time in the zone of the site', async () => {
    const { h, user } = await onPage({
      routes: {
        'GET /api/v1/site': () => ({
          id: 's',
          name: { default: 'Main' },
          defaultTimezone: 'Asia/Kolkata',
          version: 1,
        }),
      },
    });
    await user.click(button('Go to a time…'));
    fireEvent.change(screen.getByTestId('datetime-native-input'), { target: { value: '2026-01-05T10:00' } });
    await user.click(button('Go'));
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    expect(new Date(requests(h)[1]?.at ?? 0).toISOString()).toBe('2026-01-05T04:30:00.000Z');
    expect(screen.queryByTestId('datetime-native-input')).toBeNull();
  });
});

describe('VID-U-133 pause', () => {
  it('VID-U-133 ends the stream, keeps the picture and goes on from there with a new request', async () => {
    const drawn = vi.fn();
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({ drawImage: drawn } as never);
    const { h, user } = await onPage();
    await plays();
    const player = () => document.querySelector('[data-player]') as HTMLElement;
    await waitFor(() => {
      expect(player().dataset['player']).toBe('playing');
    });
    const { last } = FakeSocket;
    // The picture is taken before the stream ends.
    drawn.mockImplementation(() => {
      expect(last.closed).toBe(false);
    });
    await user.click(button('Pause'));
    expect(player().dataset['player']).toBe('paused');
    expect(drawn).toHaveBeenCalledTimes(1);
    expect(last.closed).toBe(true);
    expect(screen.getByTestId<HTMLCanvasElement>('paused-picture').width).toBe(640);
    expect(within(player()).getByText(/^Paused, /)).toBeTruthy();

    await user.click(button('Play'));
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    expect(screen.queryByTestId('paused-picture')).toBeNull();
    const [first, second] = requests(h);
    expect(second?.at).toBeGreaterThanOrEqual(first?.at ?? Infinity);
    expect((second?.at ?? 0) - (first?.at ?? 0)).toBeLessThan(5_000);
  });
});

describe('VID-U-046 the time line on the screen', () => {
  it('VID-U-046 shows recordings, motion and bookmarks, wider and closer', async () => {
    const { h, user } = await onPage();
    await waitFor(() => {
      expect(screen.getAllByTestId('timeline-recording').length).toBeGreaterThan(0);
    });
    expect(screen.getAllByTestId('timeline-motion').length).toBeGreaterThan(0);
    const { from, to } = range();
    expect(to - from).toBe(3_600_000);
    await user.click(button('Show a longer time'));
    expect(range().to - range().from).toBe(4 * 3_600_000);
    await user.click(button('Show a shorter time'));
    await user.click(button('Show a shorter time'));
    expect(range().to - range().from).toBe(15 * 60_000);
    // Looking around asks for no picture.
    await user.click(button('Earlier'));
    expect(requests(h)).toHaveLength(1);
    const result = await axe.run(screen.getByTestId('playback'), { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations.map((v) => v.id)).toEqual([]);
  });

  it('VID-U-046 a bookmark says what it is, and goes there', async () => {
    const { h, user } = await onPage();
    const [mark] = await screen.findAllByRole('button', { name: /^Bookmark, .*: \W?Lorry\W?$/ });
    await user.click(mark as HTMLElement);
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    expect((requests(h)[1]?.at ?? 0) % 1_800_000).toBe(600_000);
  });

  it('VID-U-046 says why there is nothing', async () => {
    const { h } = await onPage({
      routes: {
        'GET /api/v1/video/cameras/{id}/timeline': () => ({ recordings: [], motion: [], bookmarks: [] }),
      },
    });
    expect(await screen.findByText('Nothing was recorded in this time.')).toBeTruthy();
    h.unmount();
    await onPage({
      routes: { 'GET /api/v1/video/cameras/{id}/timeline': () => problem(503, 'video.source.failed') },
    });
    expect(await screen.findByText(/^The recordings could not be read: \W?The video system/)).toBeTruthy();
  });
});

describe('VID-U-134 a jump on the line', () => {
  it('VID-U-134 is asked for when the pointer lets go, once', async () => {
    const { h } = await onPage();
    lineIs(1000);
    const { from } = range();
    fireEvent.pointerDown(slider(), { clientX: 100, button: 0, buttons: 1, pointerId: 1 });
    for (const clientX of [150, 200, 250]) {
      fireEvent.pointerMove(slider(), { clientX, buttons: 1, pointerId: 1 });
    }
    expect(requests(h)).toHaveLength(1);
    fireEvent.pointerUp(slider(), { clientX: 250, pointerId: 1 });
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    expect(Math.abs((requests(h)[1]?.at ?? 0) - (from + 900_000))).toBeLessThan(1_000);
  });

  it('VID-U-134 with the keys when they rest; Escape forgets it', async () => {
    const { h, user } = await onPage();
    act(() => {
      slider().focus();
    });
    await user.keyboard('{ArrowLeft}{ArrowLeft}{Escape}');
    await user.keyboard('{ArrowLeft}{ArrowLeft}{ArrowLeft}');
    expect(requests(h)).toHaveLength(1);
    await waitFor(
      () => {
        expect(requests(h)).toHaveLength(2);
      },
      { timeout: 2_000 },
    );
    const [first, second] = requests(h);
    expect(Math.abs((first?.at ?? 0) - (second?.at ?? 0) - 180_000)).toBeLessThan(100);
  });
});

describe('VID-U-048 tiles in step', () => {
  it('VID-U-048 what one does all do, each with a request of its own', async () => {
    const user = userEvent.setup();
    const h = await open({ storage: wallOf('c1', 'c2', 'c3') });
    for (const number of [1, 2]) {
      await user.click(await within(tile(number)).findByRole('button', { name: 'Again from 30 s ago' }));
    }
    await waitFor(() => {
      expect(requests(h)).toHaveLength(2);
    });
    // The first one goes to where the bar's tile is.
    await user.click(await screen.findByRole('checkbox', { name: 'Keep the 2 recordings in step' }));
    await waitFor(() => {
      expect(requests(h)).toHaveLength(3);
    });
    expect(requests(h)[2]).toMatchObject({ camera: 'c1', at: requests(h)[1]?.at });

    await user.selectOptions(screen.getByLabelText('Speed'), '2×');
    await waitFor(() => {
      expect(requests(h)).toHaveLength(5);
    });
    const [a, b] = requests(h).slice(3);
    expect([a?.camera, b?.camera].sort()).toEqual(['c1', 'c2']);
    expect(a?.at).toBe(b?.at);
    expect([a?.speed, b?.speed]).toEqual([2, 2]);
    // The third one is live and stays so.
    expect(tile(3).querySelector('[data-profile="recording"]')).toBeNull();
  });

  it('VID-U-048 a tile that is emptied or gets another camera is live again; one that is moved keeps its recording', async () => {
    const user = userEvent.setup();
    await open({ storage: wallOf('c1', 'c2') });
    await user.click(await within(tile(1)).findByRole('button', { name: 'Again from 30 s ago' }));
    expect(tile(1).querySelector('[data-profile="recording"]')).toBeTruthy();
    const data = new Map<string, string>();
    const dataTransfer = {
      setData: (type: string, value: string) => void data.set(type, value),
      getData: (type: string) => data.get(type) ?? '',
      get types() {
        return [...data.keys()];
      },
    };
    const name = within(tile(1)).getAllByText('Quay').at(-1) as Element;
    fireEvent.dragStart(name, { dataTransfer });
    fireEvent.dragOver(tile(2), { dataTransfer });
    fireEvent.drop(tile(2), { dataTransfer });
    await waitFor(() => {
      expect(tile(2).querySelector('[data-profile="recording"]')).toBeTruthy();
    });
    expect(tile(1).querySelector('[data-profile="recording"]')).toBeNull();
    await user.click(button('Remove from the tile', tile(2)));
    expect(screen.queryByTestId('playback')).toBeNull();
  });
});
