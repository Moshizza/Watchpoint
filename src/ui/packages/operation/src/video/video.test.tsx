import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { device } from '../test-support/fixtures.ts';
import { problem, renderOperation, type HarnessOptions } from '../test-support/harness.tsx';
import { videoExtension } from './extension.tsx';
import { FakePeer, FakeSocket, installFakes, screenOf } from './fakes.ts';

const camera = {
  ...device('c1', 'Quay', { type: { id: 'acme.dome', version: '2.0.0' } }),
  tags: [],
  attributes: {},
  customFields: {},
};
const door = { ...device('d1', 'Front door'), tags: [], attributes: {}, customFields: {} };
let codes: string[];
const routes: NonNullable<HarnessOptions['routes']> = {
  'GET /api/v1/me/permissions': () => ({ permissions: codes }),
  'GET /api/v1/devices/{id}': ({ params }) => (params['id'] === 'c1' ? camera : door),
  'GET /api/v1/types/{id}/versions/{version}': ({ params }) => ({
    ref: params,
    capabilities: params['id'] === 'acme.dome' ? { health: {}, video: {} } : { health: {} },
    properties: {},
  }),
  'POST /api/v1/video/cameras/{id}/live': () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' }),
};
const open = (id: string, options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [videoExtension],
    initialEntries: [`/devices/${id}`],
    ...options,
    routes: { ...routes, ...options.routes },
  });
const plays = async () => {
  await waitFor(() => {
    expect(FakeSocket.all).not.toHaveLength(0);
  });
  await act(async () => {
    FakeSocket.last.onopen?.();
    await Promise.resolve();
    FakePeer.last.ontrack?.({ track: 'the track' });
    screenOf.frames += 7;
  });
  await screen.findByText('Live', undefined, { timeout: 3_000 });
};

beforeEach(() => {
  installFakes();
  codes = ['operate.devices.view', 'video.live'];
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-128 the tab of a camera', () => {
  it('VID-U-128 is there for a type with video, whoever made it, and for who may watch', async () => {
    const { unmount } = await open('c1');
    expect(await screen.findByRole('tab', { name: 'Video' })).toBeTruthy();
    unmount();

    const other = await open('d1');
    await waitFor(() => {
      expect(other.server.requests.some((r) => r.url.pathname.startsWith('/api/v1/types/door.sensor'))).toBe(true);
    });
    expect(screen.queryByRole('tab', { name: 'Video' })).toBeNull();
    other.unmount();

    codes = ['operate.devices.view'];
    await open('c1');
    await screen.findByRole('tab', { name: 'Overview' });
    expect(screen.queryByRole('tab', { name: 'Video' })).toBeNull();
  });

  it('VID-U-128 stays when the right goes while it is open, says why, and tries again when asked', async () => {
    const { live, server } = await open('c1');
    await userEvent.click(await screen.findByRole('tab', { name: 'Video' }));
    await plays();
    codes = ['operate.devices.view'];
    act(() => {
      FakeSocket.last.end('rightLost');
      live.changeRights();
    });
    await waitFor(() => {
      expect(server.requests.filter((r) => r.url.pathname === '/api/v1/me/permissions').length).toBeGreaterThan(1);
    });
    expect(await screen.findByText('You may not watch this camera any more.')).toBeTruthy();
    expect(screen.getByRole('tab', { name: 'Video' }).getAttribute('aria-selected')).toBe('true');
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    await plays();
  });
});

describe('VID-U-129 the player ends with what shows it', () => {
  const ends = async (harness: Awaited<ReturnType<typeof open>>, end: () => Promise<unknown>) => {
    await userEvent.click(await screen.findByRole('tab', { name: 'Video' }));
    await plays();
    expect(FakeSocket.last.url).toBe('wss://wp.test/video/v1/ws?ticket=t');
    const element = harness.container.querySelector('video');
    await end();
    await waitFor(() => {
      expect(harness.container.querySelector('video')).toBeNull();
    });
    expect([FakeSocket.last.closed, element?.srcObject]).toEqual([true, null]);
  };

  it('VID-U-129 another tab', async () => {
    const harness = await open('c1');
    await ends(harness, () => userEvent.click(screen.getByRole('tab', { name: 'Overview' })));
  });

  it('VID-U-129 a sign-out', async () => {
    const harness = await open('c1');
    await ends(harness, () => act(() => harness.auth.signOut()));
  });
});

describe('VID-U-036 the texts over the picture', () => {
  it.each([
    ['en', 'Video', 'The camera does not answer.', 'Trying again…'],
    ['fr', 'Vidéo', 'La caméra ne répond pas.', 'Nouvelle tentative…'],
    ['ar', 'الفيديو', undefined, 'جارٍ المحاولة من جديد…'],
  ] as const)('VID-U-036 are plain, in %s', async (culture, tab, offline, again) => {
    const { container } = await open('c1', {
      culture,
      routes: { 'POST /api/v1/video/cameras/{id}/live': () => problem(503, 'video.camera.offline') },
    });
    await userEvent.click(await screen.findByRole('tab', { name: tab }));
    expect(await screen.findByText(again)).toBeTruthy();
    if (offline !== undefined) {
      expect(screen.getByText(offline)).toBeTruthy();
    }
    expect(container.textContent).not.toContain('video.');
    const figure = container.querySelector('figure') as HTMLElement;
    expect((await axe.run(figure, { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([]);
  });
});
