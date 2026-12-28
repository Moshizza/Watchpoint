import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { alarmsExtension } from '../alarms/extension.tsx';
import { alarm } from '../alarms/test-utils.ts';
import { device } from '../test-support/fixtures.ts';
import { renderOperation, type HarnessOptions } from '../test-support/harness.tsx';
import { videoExtension } from './extension.tsx';
import { FakePeer, FakeSocket, installFakes, screenOf } from './fakes.ts';

const names: Record<string, string> = { c1: 'Quay', c2: 'Gate', c3: 'Yard', d1: 'Front door', d2: 'Cupboard' };
const row = (id: string) => ({
  ...device(id, names[id] ?? id, id.startsWith('c') ? { type: { id: 'acme.dome', version: '2.0.0' } } : {}),
  tags: [],
  attributes: {},
  customFields: {},
});
let codes: string[];
let subStream: boolean;
const routes: NonNullable<HarnessOptions['routes']> = {
  'GET /api/v1/me/permissions': () => ({ permissions: codes }),
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': ({ url }) => ({
    items: (url.searchParams.has('id')
      ? url.searchParams.getAll('id').flatMap((ids) => ids.split(','))
      : ['c1', 'c2', 'c3']
    ).map(row),
    nextCursor: null,
  }),
  'GET /api/v1/devices/{id}': ({ params }) => row(params['id'] ?? ''),
  'GET /api/v1/devices/{id}/links': ({ params }) => ({
    items:
      params['id'] === 'd1'
        ? [
            { kind: 'cameraViews', from: 'c2', to: 'd1' },
            { kind: 'cameraViews', from: 'c3', to: 'd1' },
            { kind: 'controls', from: 'c1', to: 'd1' },
          ]
        : [],
    nextCursor: null,
  }),
  'GET /api/v1/types/{id}/versions/{version}': ({ params }) => ({
    ref: params,
    capabilities: params['id'] === 'acme.dome' ? { video: {} } : {},
    properties: {},
  }),
  'GET /api/v1/video/cameras/{id}/capabilities': () => ({ live: true, subStream }),
  'POST /api/v1/video/cameras/{id}/live': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
};
const tileOf = (camera: string) => ({ camera, stream: 'auto' });
const wallOf = (...cameras: string[]) => ({
  'wp.user-1.video.wall': JSON.stringify({ shape: '2x2', columns: 5, rows: 3, tiles: cameras.map(tileOf) }),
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
const asked = ({ server }: Harness) =>
  server.requests
    .filter((r) => r.url.pathname.endsWith('/live'))
    .map((r) => [r.url.pathname.split('/').at(-2), (r.body as { profile: string }).profile]);
const tile = (number: number) => screen.getByTestId(`tile-${number}`);
const cameraIn = (number: number, name: string) =>
  within(tile(number)).findByRole('group', { name: new RegExp(`^Tile ${number}: \\W?${name}\\W?$`) });

const box = { left: 0, top: 0, width: 400, height: 200 } as DOMRect;

/** At the upper right corner; jsdom gives a wheel event no place. */
const turnWheel = (over: Element) =>
  fireEvent(
    over,
    Object.assign(new MouseEvent('wheel', { bubbles: true, cancelable: true, clientX: 400, clientY: 0 }), {
      deltaY: -100,
    }),
  );

/** A drag as the browser does it: the types are known on the way, the data at the end. */
function drag(from: Element, to: Element) {
  const data = new Map<string, string>();
  const dataTransfer = {
    setData: (type: string, value: string) => void data.set(type, value),
    getData: (type: string) => data.get(type) ?? '',
    get types() {
      return [...data.keys()];
    },
    effectAllowed: 'all',
    dropEffect: 'none',
  };
  fireEvent.dragStart(from, { dataTransfer });
  const taken = !fireEvent.dragOver(to, { dataTransfer });
  if (taken) {
    fireEvent.drop(to, { dataTransfer });
  }
  fireEvent.dragEnd(from, { dataTransfer });
  return taken;
}

beforeEach(() => {
  installFakes();
  codes = ['operate.devices.view', 'operate.alarms.view', 'video.live'];
  subStream = true;
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-039 the stream of a tile', () => {
  it('VID-U-039 follows its size, and the hand is stronger', async () => {
    const h = await open({ storage: wallOf('c1') });
    const group = await cameraIn(1, 'Quay');
    await waitFor(() => {
      expect(asked(h)).toEqual([['c1', 'sub']]);
    });
    const video = group.querySelector('video') as Element;
    act(() => {
      screenOf.resize(video, 1280, 720);
    });
    await waitFor(() => {
      expect(asked(h).at(-1)).toEqual(['c1', 'main']);
    });
    // Without a size it is not shown: no reason for another stream.
    act(() => {
      screenOf.resize(video, 0, 0);
    });
    await userEvent.selectOptions(within(group).getByLabelText('Stream'), 'Small stream');
    await waitFor(() => {
      expect(asked(h)).toEqual([
        ['c1', 'sub'],
        ['c1', 'main'],
        ['c1', 'sub'],
      ]);
    });
  });
});

describe('VID-U-040 layouts', () => {
  it('VID-U-040 a layout is kept under its name, every change at once, and goes when it is deleted', async () => {
    const user = userEvent.setup();
    const h = await open({ storage: wallOf('c1') });
    await cameraIn(1, 'Quay');
    await user.click(screen.getByRole('button', { name: 'Save as…' }));
    await user.type(screen.getByLabelText('Name of the layout'), 'Harbour{Enter}');
    await waitFor(() => {
      expect(screen.getByLabelText<HTMLSelectElement>('Layout').selectedOptions[0]?.textContent).toBe('Harbour');
    });
    await user.selectOptions(screen.getByLabelText('Tiles'), 'Custom');
    await user.selectOptions(screen.getByLabelText('Columns'), '3');
    await user.selectOptions(screen.getByLabelText('Rows'), '2');
    expect(screen.getAllByTestId(/^tile-/)).toHaveLength(6);

    // The wall that is not saved is another one.
    await user.selectOptions(screen.getByLabelText('Layout'), 'Not saved');
    await waitFor(() => {
      expect(screen.getAllByTestId(/^tile-/)).toHaveLength(4);
    });
    await user.selectOptions(screen.getByLabelText('Layout'), 'Harbour');
    await waitFor(() => {
      expect(screen.getAllByTestId(/^tile-/)).toHaveLength(6);
    });
    await user.click(screen.getByRole('button', { name: 'Delete layout' }));
    const dialog = await screen.findByRole('alertdialog').catch(() => screen.getByRole('dialog'));
    await user.click(within(dialog).getAllByRole('button').at(-1) as HTMLElement);
    await waitFor(() => {
      expect(screen.queryByRole('option', { name: 'Harbour' })).toBeNull();
    });
    expect(h.container.querySelectorAll('[data-testid^=tile-]')).toHaveLength(4);
  });
});

describe('VID-U-041 cameras are dragged', () => {
  it('VID-U-041 from the search and between tiles', async () => {
    const user = userEvent.setup();
    await open({ storage: wallOf('c1') });
    await cameraIn(1, 'Quay');
    await user.type(screen.getByRole('combobox', { name: 'Global search' }), 'Gate');
    expect(drag(await screen.findByRole('option', { name: /Gate/ }), tile(3))).toBe(true);
    await cameraIn(3, 'Gate');
    drag(within(tile(1)).getAllByText('Quay').at(-1) as Element, tile(4));
    await cameraIn(4, 'Quay');
    expect(within(tile(1)).getByRole('button', { name: 'Choose the camera of tile 1' })).toBeTruthy();
    // Something else, e.g. a file, is not taken.
    expect(drag(document.body, tile(1))).toBe(false);
  });

  it('VID-U-041 the alarm of a door brings the cameras of the door; without one it is said', async () => {
    const h = await open({ extensions: [alarmsExtension, videoExtension] });
    await waitFor(() => {
      expect(h.live.subscriptions.get('alarms')).toBeDefined();
    });
    act(() => {
      h.live.emitSnapshot(
        'alarms',
        [
          alarm({ id: 'a1', device: 'd1', titleKey: 'alarms.title', titleArgs: { name: 'Door forced' } }),
          alarm({ id: 'a2', device: 'd2', titleKey: 'alarms.title', titleArgs: { name: 'Cupboard open' } }),
        ],
        1,
      );
    });
    const row = async (text: string) => (await screen.findByText(new RegExp(text))).closest('[draggable]') as Element;
    drag(await row('Door forced'), tile(1));
    await cameraIn(1, 'Gate');
    await cameraIn(2, 'Yard');
    drag(await row('Cupboard open'), tile(3));
    expect(await screen.findByText('This is no camera, and none is linked to it.')).toBeTruthy();
  });

  it('VID-U-041 without a mouse the camera is chosen from a list', async () => {
    const user = userEvent.setup();
    const h = await open();
    await user.click(await screen.findByRole('button', { name: 'Choose the camera of tile 2' }));
    expect(document.activeElement).toBe(screen.getByLabelText('Search cameras'));
    await user.click(await screen.findByRole('button', { name: 'Yard' }));
    await cameraIn(2, 'Yard');
    const list = h.server.requests.find((r) => r.url.searchParams.has('capability'));
    expect(list?.url.searchParams.get('capability')).toBe('video');
  });
});

describe('VID-U-042 full screen and zoom', () => {
  it('VID-U-042 the wheel and the keys zoom, the mini-map says where, and the tile fills the screen', async () => {
    await open({ storage: wallOf('c1') });
    const group = await cameraIn(1, 'Quay');
    const video = await waitFor(() => group.querySelector('video') as HTMLVideoElement);
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue(box);
    expect(within(group).queryByTestId('mini-map')).toBeNull();
    turnWheel(video);
    expect(video.style.transform).toMatch(/^scale\(1\.2000\) translate\(-16\.66\d%, (-)?0\.000%\)$/);
    expect(within(group).getByTestId('mini-map')).toBeTruthy();
    fireEvent.keyDown(group, { key: '0' });
    expect(video.style.transform).toBe('none');

    const requestFullscreen = vi.fn(() => Promise.resolve());
    Object.assign(group, { requestFullscreen });
    fireEvent.keyDown(group, { key: 'f' });
    expect(requestFullscreen).toHaveBeenCalledTimes(1);
    Object.defineProperty(document, 'fullscreenElement', { value: group, configurable: true });
    fireEvent(document, new Event('fullscreenchange'));
    expect(within(group).getByRole('button', { name: 'Leave full screen' })).toBeTruthy();
    Reflect.deleteProperty(document, 'fullscreenElement');
  });
});

describe('VID-U-043 what a tile offers', () => {
  it('VID-U-043 no choice of streams for a camera with one, and no wall without the right', async () => {
    subStream = false;
    const h = await open({ storage: wallOf('c1') });
    const group = await cameraIn(1, 'Quay');
    await waitFor(() => {
      expect(asked(h)).toEqual([['c1', 'main']]);
    });
    expect(within(group).queryByLabelText('Stream')).toBeNull();
    fireEvent.keyDown(group, { key: 'Delete' });
    expect(within(tile(1)).getByRole('button', { name: 'Choose the camera of tile 1' })).toBeTruthy();
    h.unmount();

    codes = ['operate.devices.view'];
    const other = await open({ initialEntries: ['/explore'] });
    await waitFor(() => {
      expect(other.server.requests.some((r) => r.url.pathname === '/api/v1/me/permissions')).toBe(true);
    });
    expect(screen.queryByRole('button', { name: 'Video' })).toBeNull();
  });
});

describe('VID-U-057 right to left', () => {
  it('VID-U-057 the tiles begin at the right; the picture and the mini-map stay as they are', async () => {
    const h = await open({ culture: 'ar', storage: wallOf('c1') });
    await waitFor(() => {
      expect(h.container.querySelector('video')).not.toBeNull();
    });
    expect(document.documentElement.dir).toBe('rtl');
    const video = h.container.querySelector('video') as HTMLVideoElement;
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue(box);
    turnWheel(video);
    // The right side of the picture, as in every language.
    expect(video.style.transform).toContain('translate(-16.6');
    expect((screen.getByTestId('mini-map').firstElementChild as HTMLElement).style.left).toMatch(/^16\.6/);
    expect(screen.getByTestId('wall').innerHTML).not.toMatch(/\b(left|right|ml|mr|pl|pr)-\d/);
  });
});

describe('VID-U-058 for everyone', () => {
  it('VID-U-058 tiles and their buttons have names, and the tile is reached with the keyboard', async () => {
    const h = await open({ storage: wallOf('c1', 'c2') });
    const group = await cameraIn(1, 'Quay');
    expect(group.tabIndex).toBe(0);
    expect(within(group).getByRole('toolbar', { name: /^Tools of .?Quay/ })).toBeTruthy();
    const result = await axe.run(h.container.querySelector('section') as Element, {
      rules: { 'color-contrast': { enabled: false } },
    });
    expect(result.violations.map((v) => v.id)).toEqual([]);
  });
});

describe('VID-U-130 the lock', () => {
  it('VID-U-130 ends every player, and they begin again after it', async () => {
    const user = userEvent.setup();
    const h = await open({ storage: wallOf('c1', 'c2'), idleLockMs: 400 });
    await waitFor(() => {
      expect(FakeSocket.all).toHaveLength(2);
    });
    await act(async () => {
      FakeSocket.last.onopen?.();
      await Promise.resolve();
      FakePeer.last.ontrack?.({ track: 'the track' });
    });
    await screen.findByRole('dialog', { name: 'Session locked' }, { timeout: 2_000 });
    // They end one step after the screen is locked.
    await waitFor(() => {
      expect(FakeSocket.all.map((s) => s.closed)).toEqual([true, true]);
    });
    expect([...h.container.querySelectorAll('video')].map((v) => v.srcObject ?? null)).toEqual([null, null]);
    act(() => {
      screenOf.inView(true);
    });
    expect(FakeSocket.all).toHaveLength(2);
    await user.type(screen.getByLabelText('Password'), 'secret{Enter}');
    await waitFor(() => {
      expect(FakeSocket.all).toHaveLength(4);
    });
  });
});
