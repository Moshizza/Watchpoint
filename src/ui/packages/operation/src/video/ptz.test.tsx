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
const routes: NonNullable<HarnessOptions['routes']> = {
  'GET /api/v1/me/permissions': () => ({ permissions: codes }),
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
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
  // The one that stands still is c3.
  'GET /api/v1/video/cameras/{id}/capabilities': ({ params }) => (params['id'] === 'c3' ? { ...can, ptz: [] } : can),
  'GET /api/v1/video/cameras/{id}/presets': () => ({
    items: [
      { id: '1', name: 'Entrance' },
      { id: '2', name: 'Gate' },
      { id: '3', name: 'Car park' },
    ],
  }),
  'POST /api/v1/video/cameras/{id}/live': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
  'POST /api/v1/video/cameras/{id}/playback': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
  'POST /api/v1/video/cameras/{id}/snapshot': () => problem(503, 'video.source.failed'),
  'POST /api/v1/video/cameras/{id}/ptz/ticket': ({ params }) => ({
    ticket: 't',
    expiresAt: '2026-12-28T05:47:09.660Z',
    wsUrl: `/video/v1/ptz?ticket=${params['id'] ?? ''}`,
  }),
};
const open = (cameras: string[], options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [videoExtension],
    initialEntries: ['/video'],
    storage: {
      'wp.user-1.video.wall': JSON.stringify({
        shape: '2x2',
        columns: 5,
        rows: 3,
        tiles: cameras.map((camera) => ({ camera, stream: 'auto' })),
      }),
    },
    ...options,
    routes: { ...routes, ...options.routes },
  });
const tile = (number: number) => screen.getByTestId(`tile-${number}`);
const group = (number: number) => within(tile(number)).getAllByRole('group')[0] as HTMLElement;
const button = (name: string | RegExp, number = 1) =>
  within(tile(number)).getByRole<HTMLButtonElement>('button', { name });
const sockets = () => FakeSocket.all.filter(({ url }) => url.includes('/ptz?'));
const socket = () => sockets().at(-1) as FakeSocket;
const said = (from = socket()) => from.sent as unknown as Record<string, unknown>[];
const nobody = { type: 'state', by: null, until: null, mine: false };
const mine = () => ({ type: 'state', by: 'admin', until: new Date(Date.now() + 30_000).toISOString(), mine: true });
const benali = (seconds: number) => ({
  type: 'state',
  by: 'S. Benali',
  until: new Date(Date.now() + seconds * 1_000).toISOString(),
  mine: false,
});
const answers = async (count = 1) => {
  await waitFor(() => {
    expect(sockets()).toHaveLength(count);
  });
  act(() => {
    socket().onopen?.();
    socket().tell(nobody);
  });
};
/** Opens the wall and the controls of its first camera. */
const moving = async (cameras = ['c1'], options: HarnessOptions = {}) => {
  const user = userEvent.setup();
  const h = await open(cameras, options);
  await user.click(await within(tile(1)).findByRole('button', { name: 'Move the camera' }));
  await answers();
  return { h, user };
};
const pause = (ms: number) => act(() => new Promise((resolve) => setTimeout(resolve, ms)));
const key = (type: 'keyDown' | 'keyUp', name: string, more: object = {}) =>
  fireEvent[type](group(1), { key: name, ...more });

beforeEach(() => {
  installFakes();
  codes = ['operate.devices.view', 'video.live', 'video.playback', 'video.ptz'];
  Object.assign(HTMLElement.prototype, { setPointerCapture: vi.fn() });
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  Reflect.deleteProperty(navigator, 'getGamepads');
});

describe('VID-U-050 the buttons', () => {
  it('VID-U-050 move as long as they are held, and the camera is told again', async () => {
    const { h } = await moving();
    expect(h.server.requests.filter((r) => r.url.pathname.endsWith('/ptz/ticket'))).toHaveLength(1);
    fireEvent.pointerDown(button('Left'), { button: 0, pointerId: 1 });
    expect(said()).toEqual([{ action: 'move', pan: -0.5, tilt: 0, zoom: 0 }]);
    // The camera would stop 1 s after the last word.
    await pause(900);
    expect(said().length).toBeGreaterThanOrEqual(3);
    fireEvent.pointerUp(button('Left'), { pointerId: 1 });
    expect(said().at(-1)).toEqual({ action: 'stop' });
    const { length } = said();
    await pause(600);
    expect(said()).toHaveLength(length);

    fireEvent.pointerDown(button('Up'), { button: 0, pointerId: 1, shiftKey: true });
    expect(said().at(-1)).toEqual({ action: 'move', pan: 0, tilt: 1, zoom: 0 });
    fireEvent.pointerCancel(button('Up'), { pointerId: 1 });
    expect(said().at(-1)).toEqual({ action: 'stop' });
  });

  it('VID-U-050 the slider zooms and springs back', async () => {
    await moving();
    const slider = within(tile(1)).getByRole<HTMLInputElement>('slider', { name: 'Zoom' });
    fireEvent.change(slider, { target: { value: '0.7' } });
    expect(said().at(-1)).toEqual({ action: 'move', pan: 0, tilt: 0, zoom: 0.7 });
    fireEvent.pointerUp(slider);
    expect(said().at(-1)).toEqual({ action: 'stop' });
    expect(slider.value).toBe('0');
  });

  it('VID-U-050 only for a camera that moves, live, and with the right', async () => {
    const h = await open(['c1', 'c3']);
    await within(tile(1)).findByRole('button', { name: 'Move the camera' });
    await within(tile(2)).findByLabelText('Stream');
    expect(within(tile(2)).queryByRole('button', { name: 'Move the camera' })).toBeNull();
    fireEvent.click(button('Again from 10 s ago'));
    expect(within(tile(1)).queryByRole('button', { name: 'Move the camera' })).toBeNull();
    h.unmount();
    codes = ['operate.devices.view', 'video.live'];
    await open(['c1']);
    await within(tile(1)).findByLabelText('Stream');
    expect(screen.queryByRole('button', { name: 'Move the camera' })).toBeNull();
  });

  it('VID-U-050 the names are complete for somebody who does not see them', async () => {
    const { user } = await moving();
    await user.click(button('Positions'));
    const result = await axe.run(tile(1), { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations.map((v) => v.id)).toEqual([]);
  });
});

describe('VID-U-051 in the picture', () => {
  // The picture is 16:9 in a box of 400 × 400: there is black above and below it.
  const inPicture = async (features = can.ptz) => {
    await moving(['c1'], {
      routes: { 'GET /api/v1/video/cameras/{id}/capabilities': () => ({ ...can, ptz: features }) },
    });
    const video = group(1).querySelector('video') as HTMLVideoElement;
    vi.spyOn(video, 'getBoundingClientRect').mockReturnValue({ left: 0, top: 0, width: 400, height: 400 } as DOMRect);
    return screen.getByTestId('ptz-picture');
  };
  const drag = (over: Element, from: [number, number], to: [number, number]) => {
    fireEvent.pointerDown(over, { button: 0, pointerId: 1, clientX: from[0], clientY: from[1] });
    fireEvent.pointerMove(over, { pointerId: 1, clientX: to[0], clientY: to[1] });
  };

  it('VID-U-051 a click is the new middle, a rectangle the new picture', async () => {
    const over = await inPicture();
    drag(over, [300, 200], [301, 201]);
    expect(screen.queryByTestId('ptz-area')).toBeNull();
    fireEvent.pointerUp(over, { pointerId: 1, clientX: 301, clientY: 201 });
    expect(said()).toEqual([{ action: 'centre', x: 0.75, y: 0.5 }]);

    // Drawn from the lower right to the upper left, and over the edge of the picture.
    drag(over, [200, 200], [-50, 143.75]);
    expect(screen.getByTestId('ptz-area')).toBeTruthy();
    fireEvent.pointerUp(over, { pointerId: 1, clientX: -50, clientY: 143.75 });
    expect(said().at(-1)).toEqual({ action: 'area', x: 0, y: 0.25, width: 0.5, height: 0.25 });
    expect(screen.queryByTestId('ptz-area')).toBeNull();
  });

  it('VID-U-051 nothing for the black beside it, nor for what the camera cannot do', async () => {
    const over = await inPicture(['continuousMove', 'clickToCentre']);
    drag(over, [200, 20], [200, 20]);
    fireEvent.pointerUp(over, { pointerId: 1, clientX: 200, clientY: 20 });
    drag(over, [100, 150], [200, 200]);
    fireEvent.pointerUp(over, { pointerId: 1, clientX: 200, clientY: 200 });
    expect(said()).toEqual([]);
  });
});

describe('VID-U-052 the positions', () => {
  it('VID-U-052 home and the saved positions, or why there are none', async () => {
    const { h, user } = await moving();
    await user.click(button('Home position'));
    expect(said().at(-1)).toEqual({ action: 'home' });
    await user.click(button('Positions'));
    await user.click(button(/^3\. .?Car park/));
    expect(said().at(-1)).toEqual({ action: 'preset', preset: '3' });
    expect(within(tile(1)).queryByRole('button', { name: /Car park/ })).toBeNull();
    h.unmount();

    const { user: other } = await moving(['c1'], {
      routes: { 'GET /api/v1/video/cameras/{id}/presets': () => problem(503, 'video.source.failed') },
    }).catch(() => ({ user: userEvent.setup() }));
    await other.click(button('Positions'));
    expect(await within(tile(1)).findByText(/^The positions could not be read: /)).toBeTruthy();
  });
});

describe('VID-U-053 who has the camera', () => {
  it('VID-U-053 says who, for how long by the clock of the node, and what was refused', async () => {
    const { h } = await moving();
    // This computer is 5 s behind.
    h.live.serverTimeOffsetMs = 5_000;
    act(() => {
      socket().tell(benali(17));
    });
    expect(within(tile(1)).getByText(/^Controlled by .?S\. Benali.?, 1[123] s$/)).toBeTruthy();
    fireEvent.pointerDown(button('Right'), { button: 0, pointerId: 1 });
    act(() => {
      socket().tell({ type: 'error', error: 'video.ptz.locked' });
    });
    expect(within(tile(1)).getByRole('alert').textContent).toMatch(/S\. Benali.? is moving this camera/);
    // It is held on, but not asked again and again.
    const { length } = said();
    await pause(600);
    expect(said()).toHaveLength(length);
    fireEvent.pointerUp(button('Right'), { pointerId: 1 });

    act(() => {
      socket().tell(nobody);
    });
    expect(within(tile(1)).queryByRole('alert')).toBeNull();
    fireEvent.pointerDown(button('Right'), { button: 0, pointerId: 1 });
    expect(said().at(-1)).toMatchObject({ action: 'move', pan: 0.5 });
    act(() => {
      socket().tell(mine());
    });
    expect(within(tile(1)).getByText('You control this camera')).toBeTruthy();
    fireEvent.pointerUp(button('Right'), { pointerId: 1 });
  });

  it('VID-U-053 lets go when the person ends it or does not see the tile', async () => {
    const { user } = await moving();
    act(() => {
      socket().tell(mine());
    });
    await user.click(button('Move the camera'));
    expect(said()).toEqual([{ action: 'release' }]);
    expect(socket().closed).toBe(true);

    await user.click(button('Move the camera'));
    await answers(2);
    act(() => {
      screenOf.inView(false);
    });
    expect(socket().closed).toBe(true);
    expect(screen.queryByRole('button', { name: 'Left' })).toBeNull();
  });
});

describe('VID-U-144 a key that is held down', () => {
  it('VID-U-144 `p`, `f` and `Delete` held down act once', async () => {
    await open(['c1']);
    await within(tile(1)).findByRole('button', { name: 'Move the camera' });
    const held = (key: string) => {
      fireEvent.keyDown(group(1), { key });
      fireEvent.keyDown(group(1), { key, repeat: true });
    };
    held('p');
    expect(button('Move the camera').getAttribute('aria-pressed')).toBe('true');
    const requestFullscreen = vi.fn(() => Promise.resolve());
    Object.assign(group(1), { requestFullscreen });
    held('f');
    expect(requestFullscreen).toHaveBeenCalledTimes(1);
    // Held from somewhere else: this tile keeps its camera.
    fireEvent.keyDown(group(1), { key: 'Delete', repeat: true });
    expect(button('Move the camera')).toBeTruthy();
    fireEvent.keyDown(group(1), { key: 'Delete' });
    expect(button('Choose the camera of tile 1')).toBeTruthy();
  });
});

describe('VID-U-140 in the tab of a camera', () => {
  it('VID-U-140 the same controls and keys; they end with Escape, with a recording and with the tab', async () => {
    const user = userEvent.setup();
    await open([], { initialEntries: ['/devices/c1'] });
    await user.click(await screen.findByRole('tab', { name: 'Video' }));
    const move = () => screen.findByRole('button', { name: 'Move the camera' });
    await user.click(await move());
    await answers();
    // The keys are there at once.
    const picture = screen.getByRole('group', { name: 'Quay' });
    expect(document.activeElement).toBe(picture);
    fireEvent.keyDown(picture, { key: 'ArrowLeft' });
    expect(said()).toEqual([expect.objectContaining({ action: 'move', pan: -0.5 })]);
    fireEvent.keyUp(picture, { key: 'ArrowLeft' });
    fireEvent.pointerDown(screen.getByRole('button', { name: 'Up' }), { button: 0, pointerId: 1 });
    await waitFor(() => {
      expect(said().at(-1)).toMatchObject({ action: 'move', tilt: 0.5 });
    });
    const result = await axe.run(picture, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations.map((v) => v.id)).toEqual([]);
    act(() => {
      socket().tell(mine());
    });
    fireEvent.keyDown(picture, { key: 'Escape' });
    expect(said().at(-1)).toMatchObject({ action: 'release' });
    expect(screen.queryByRole('button', { name: 'Up' })).toBeNull();

    await user.click(await move());
    await answers(2);
    act(() => {
      socket().tell(mine());
    });
    await user.click(screen.getByRole('button', { name: 'Again from 30 s ago' }));
    expect(said().at(-1)).toMatchObject({ action: 'release' });
    await user.click(await screen.findByRole('button', { name: 'Back to live' }));
    expect((await move()).getAttribute('aria-pressed')).toBe('false');
    expect(sockets()).toHaveLength(2);
  });

  it('VID-U-140 not without the right, nor for a camera that stands still', async () => {
    const user = userEvent.setup();
    await open([], { initialEntries: ['/devices/c3'] });
    await user.click(await screen.findByRole('tab', { name: 'Video' }));
    await screen.findByRole('button', { name: 'Again from 30 s ago' });
    expect(screen.queryByRole('button', { name: 'Move the camera' })).toBeNull();
  });
});

describe('VID-U-137 a connection that ends', () => {
  it('VID-U-137 the zoom slider that was held then is back in the middle, and works at the next press', async () => {
    await moving();
    const slider = () => within(tile(1)).getByRole<HTMLInputElement>('slider', { name: 'Zoom' });
    fireEvent.pointerDown(slider(), { pointerId: 1 });
    fireEvent.change(slider(), { target: { value: '0.5' } });
    act(() => {
      socket().end();
    });
    expect(slider().value).toBe('0');
    await waitFor(
      () => {
        expect(sockets()).toHaveLength(2);
      },
      { timeout: 2_000 },
    );
    await answers(2);
    expect(slider().value).toBe('0');
    fireEvent.pointerDown(slider(), { pointerId: 1 });
    fireEvent.change(slider(), { target: { value: '0.3' } });
    await waitFor(() => {
      expect(said()[0]).toMatchObject({ action: 'move', zoom: 0.3 });
    });
  });

  it('VID-U-137 comes back by itself, but does not go on moving; without the right only the person asks again', async () => {
    const { user } = await moving();
    fireEvent.pointerDown(button('Left'), { button: 0, pointerId: 1 });
    act(() => {
      socket().end();
    });
    expect(within(tile(1)).getByRole('alert').textContent).toBe('The connection to the camera was interrupted.');
    expect(button('Left').disabled).toBe(true);
    await waitFor(
      () => {
        expect(sockets()).toHaveLength(2);
      },
      { timeout: 2_000 },
    );
    await answers(2);
    await pause(500);
    expect(said()).toEqual([]);

    // The browser did not tell the button, disabled meanwhile, that the hand let go: the next press counts all the same.
    fireEvent.pointerDown(button('Left'), { button: 0, pointerId: 1 });
    await waitFor(() => {
      expect(said()[0]).toMatchObject({ action: 'move', pan: -0.5 });
    });
    fireEvent.pointerUp(button('Left'), { pointerId: 1 });

    act(() => {
      socket().end('rightLost');
    });
    expect(within(tile(1)).getByRole('alert').textContent).toBe('You may not move this camera any more.');
    await pause(1_300);
    expect(sockets()).toHaveLength(2);
    await user.click(button('Try again'));
    await waitFor(() => {
      expect(sockets()).toHaveLength(3);
    });
  });
});

describe('VID-U-055 the keys', () => {
  it('VID-U-055 arrows, + and − move while they are held, digits go to positions', async () => {
    const { h } = await moving();
    group(1).focus();
    key('keyDown', 'ArrowRight');
    key('keyDown', 'ArrowRight', { repeat: true });
    expect(said()).toEqual([{ action: 'move', pan: 0.5, tilt: 0, zoom: 0 }]);
    await pause(120);
    key('keyDown', 'ArrowUp');
    expect(said().at(-1)).toEqual({ action: 'move', pan: 0.5, tilt: 0.5, zoom: 0 });
    key('keyUp', 'ArrowRight');
    key('keyUp', 'ArrowUp');
    expect(said().at(-1)).toEqual({ action: 'stop' });
    await pause(120);
    key('keyDown', '+');
    expect(said().at(-1)).toEqual({ action: 'move', pan: 0, tilt: 0, zoom: 0.5 });
    // The window loses the keys: nobody tells that they went up.
    fireEvent.blur(group(1));
    expect(said().at(-1)).toEqual({ action: 'stop' });
    // The digital zoom has no part in it.
    expect(screen.queryByTestId('mini-map')).toBeNull();
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname.endsWith('/presets'))).toBe(true);
    });
    await pause(20);
    key('keyDown', '2');
    expect(said().at(-1)).toEqual({ action: 'preset', preset: '2' });
    key('keyDown', 'Escape');
    expect(screen.queryByRole('button', { name: 'Left' })).toBeNull();
    key('keyDown', 'p');
    expect(button('Left')).toBeTruthy();
  });
});

describe('VID-U-054 the joystick', () => {
  let pad: { index: number; id: string; axes: number[]; buttons: { pressed: boolean }[] };
  let looks = 0;
  /** The joystick was read, and more than once since now: not a time, which is another one on a busy machine. */
  const looked = async () => {
    const before = looks;
    await waitFor(() => {
      expect(looks).toBeGreaterThan(before + 2);
    });
  };
  const plugIn = async (axes = [0, 0, 0]) => {
    pad = { index: 0, id: 'Stick', axes, buttons: Array.from({ length: 12 }, () => ({ pressed: false })) };
    Object.assign(navigator, {
      getGamepads: () => {
        looks += 1;
        return [null, pad];
      },
    });
    vi.spyOn(document, 'hasFocus').mockReturnValue(true);
    act(() => {
      window.dispatchEvent(new Event('gamepadconnected'));
    });
    await looked();
  };
  const press = async (index: number) => {
    pad.buttons[index] = { pressed: true };
    await looked();
    pad.buttons[index] = { pressed: false };
    await looked();
  };

  it('VID-U-054 moves the camera of the tile that was used, not more than 10 times a second', async () => {
    await open(['c1', 'c2']);
    await within(tile(1)).findByRole('button', { name: 'Move the camera' });
    await plugIn();
    // In the dead zone nothing begins.
    pad.axes = [0.09, 0, 0];
    await looked();
    expect(sockets()).toHaveLength(0);
    pad.axes = [1, -0.55, 0];
    await answers();
    await looked();
    // Pushed away from the person the camera looks up.
    expect(said()[0]).toEqual({ action: 'move', pan: 1, tilt: 0.5, zoom: 0 });
    const since = Date.now();
    for (let n = 0; n < 10; n++) {
      pad.axes = [0.5 + n / 40, 0, 0];
      await pause(50);
    }
    expect(said().length).toBeLessThanOrEqual((Date.now() - since) / 100 + 3);
    pad.axes = [0.05, 0, 0];
    await looked();
    expect(said().at(-1)).toEqual({ action: 'stop' });
    await press(1);
    await waitFor(() => {
      expect(said().at(-1)).toEqual({ action: 'preset', preset: '2' });
    });

    // The next camera, while the stick is held: it moves only after the stick was in the middle.
    pad.axes = [1, 0, 0];
    await looked();
    await press(9);
    expect(document.activeElement).toBe(group(2));
    expect(sockets()).toHaveLength(1);
    expect(said().at(-1)).toEqual({ action: 'stop' });
    pad.axes = [0, 0, 0];
    await looked();
    pad.axes = [0, 0, 1];
    await answers(2);
    expect(socket().url).toContain('ticket=c2');
    expect(sockets()[0]?.closed).toBe(true);
    await looked();
    expect(said()[0]).toEqual({ action: 'move', pan: 0, tilt: 0, zoom: 1 });

    // Another window has the person now.
    vi.spyOn(document, 'hasFocus').mockReturnValue(false);
    await looked();
    expect(said().at(-1)).toEqual({ action: 'stop' });
  });

  it('VID-U-054 a button takes a picture of the tile that was used', async () => {
    const h = await open(['c1', 'c2']);
    fireEvent.focus(await within(tile(2)).findByRole('group', { name: /^Tile 2/ }));
    await within(tile(2)).findByRole('button', { name: 'Take a picture' });
    await plugIn();
    await press(10);
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/video/cameras/c2/snapshot')).toBe(true);
    });
    expect(screen.getByRole('dialog', { name: /^Picture of .?Gate/ })).toBeTruthy();
  });

  it('VID-U-054 a throttle that rests at its end moves nothing; the axes are chosen and kept', async () => {
    const h = await open(['c1']);
    await within(tile(1)).findByRole('button', { name: 'Move the camera' });
    await plugIn([0, 0, -1, 0]);
    await looked();
    expect(sockets()).toHaveLength(0);

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Joystick' }));
    const zoom = within(screen.getByRole('group', { name: 'Zoom' }));
    await user.selectOptions(zoom.getByLabelText('Axis'), 'Axis 4');
    await user.click(zoom.getByLabelText('Reversed'));
    pad.axes = [0, 0, -1, 1];
    await waitFor(() => {
      expect(zoom.getByRole('meter').getAttribute('value')).toBe('-1');
    });
    // Trying it out moves no camera.
    expect(sockets()).toHaveLength(0);
    await press(4);
    await user.click((await screen.findAllByRole('button', { name: 'Use button 5' }))[0] as HTMLElement);
    expect(JSON.parse(h.storage.get('wp.user-1.video.joystick') ?? '')).toEqual({
      pan: { axis: 0, inverted: false },
      tilt: { axis: 1, inverted: true },
      zoom: { axis: 3, inverted: true },
      nextCamera: 4,
      snapshot: 10,
    });
    const result = await axe.run(screen.getByRole('region', { name: 'Joystick' }), {
      rules: { 'color-contrast': { enabled: false } },
    });
    expect(result.violations.map((v) => v.id)).toEqual([]);
  });
});

describe('VID-U-138 a paused recording', () => {
  it('VID-U-138 its picture goes when the person may not see it any more, not when the node does not answer', async () => {
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({ drawImage: vi.fn() } as never);
    let answer = (): object => ({ recordings: [], motion: [], bookmarks: [] });
    const h = await open(['c1'], { routes: { 'GET /api/v1/video/cameras/{id}/timeline': () => answer() } });
    fireEvent.click(await within(tile(1)).findByRole('button', { name: 'Again from 30 s ago' }));
    await waitFor(() => {
      expect(FakeSocket.all.length).toBeGreaterThan(1);
    });
    await act(async () => {
      FakeSocket.last.onopen?.();
      await Promise.resolve();
      FakePeer.last.ontrack?.({ track: 'the track' });
      screenOf.frames += 7;
    });
    await waitFor(() => {
      expect(group(1).querySelector('[data-player="playing"]')).toBeTruthy();
    });
    fireEvent.click(within(screen.getByTestId('playback')).getByRole('button', { name: 'Pause' }));
    expect(screen.getByTestId('paused-picture')).toBeTruthy();

    answer = () => problem(503, 'video.source.failed');
    act(() => {
      h.live.changeRights();
    });
    await pause(50);
    expect(screen.getByTestId('paused-picture')).toBeTruthy();

    answer = () => problem(403, 'common.forbidden');
    act(() => {
      h.live.changeRights();
    });
    await waitFor(() => {
      expect(screen.queryByTestId('paused-picture')).toBeNull();
    });
    expect(within(group(1)).getByRole('alert')).toBeTruthy();
  });
});
