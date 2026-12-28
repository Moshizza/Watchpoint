import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { device } from '../test-support/fixtures.ts';
import { problem, renderOperation, type HarnessOptions } from '../test-support/harness.tsx';
import { decodeExport } from './exports.ts';
import { videoExtension } from './extension.tsx';
import { installFakes } from './fakes.ts';

const names: Record<string, string> = { c1: 'Quay', c2: 'Gate' };
const row = (id: string) => ({
  ...device(id, names[id] ?? id, { type: { id: 'acme.dome', version: '2.0.0' } }),
  tags: [],
  attributes: {},
  customFields: {},
});
const can = {
  live: true,
  subStream: true,
  playback: true,
  playbackSpeeds: [0.5, 2, 4, 8],
  ptz: [],
  exportFormats: ['application/zip'],
  exportPassword: false,
  bookmarks: true,
  audio: false,
  snapshot: true,
};
/** As a node answered in VID-I-025. */
const asked = {
  id: 'e1',
  cameras: ['c1'],
  from: '2026-12-28T06:37:00.000Z',
  to: '2026-12-28T06:42:00.000Z',
  format: 'application/zip',
  hasPassword: false,
  reason: 'Theft at the gate',
  state: 'awaitingApproval',
  progress: 0,
  requestedAt: '2026-12-28T06:58:08.131Z',
  finishedAt: null as string | null,
  fileId: null as string | null,
  fileName: null as string | null,
  size: null as number | null,
  sha256: null as string | null,
  error: null as string | null,
  requestedBy: { id: 'u2', name: 'G. Martin' },
  decidedBy: null as { id: string; name: string } | null,
  decisionReason: null as string | null,
  approvalExpiresAt: '2026-12-28T10:56:38.573Z' as string | null,
};
const ready = {
  ...asked,
  id: 'e2',
  state: 'ready',
  progress: 100,
  finishedAt: '2026-12-28T06:58:10.857Z',
  fileId: 'f1',
  fileName: 'Camera 0001 2026-12-28 06-37-00.zip',
  size: 20406,
  sha256: 'da9830c4a6f00643d06406d910a577c6113c9ab6b676d2686d0e1193361ba135',
  decidedBy: { id: 'u3', name: 'admin' },
  approvalExpiresAt: null,
};
const refusal = (status: number, code: string, errors: object[] = []) =>
  new Response(JSON.stringify({ status, code, args: {}, errors }), {
    status,
    headers: { 'content-type': 'application/problem+json' },
  });
let codes: string[];
let limits: Partial<typeof can>;
const ticket = () => ({ ticket: 't', wsUrl: '/video/v1/ws?ticket=t' });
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
  'GET /api/v1/video/cameras/{id}/capabilities': () => ({ ...can, ...limits }),
  'GET /api/v1/video/cameras/{id}/timeline': () => ({ recordings: [], motion: [], bookmarks: [] }),
  'POST /api/v1/video/cameras/{id}/live': ticket,
  'POST /api/v1/video/cameras/{id}/playback': ticket,
  'POST /api/v1/video/cameras/{id}/snapshot': () => ({ id: 'p1', name: 'Quay 1.png' }),
  'POST /api/v1/video/cameras/{id}/playback/snapshot': () => ({ id: 'p2', name: 'Quay 2.png' }),
  'POST /api/v1/files/{id}/ticket': ({ url }) => ({
    url: `${url.pathname.replace('/ticket', '/content')}?ticket=abc`,
    expiresAt: '2026-12-28T07:00:00.000Z',
  }),
  'GET /api/v1/files/{id}/content': () =>
    new Response(new Uint8Array([1, 2, 3]), { headers: { 'content-type': 'image/png' } }),
  'POST /api/v1/video/cameras/{id}/bookmarks': () => new Response(null, { status: 204 }),
  'GET /api/v1/video/exports': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/video/exports/approvals': () => ({ items: [] }),
};
const open = (options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [videoExtension],
    initialEntries: ['/video'],
    storage: {
      'wp.user-1.video.wall': JSON.stringify({
        shape: '2x2',
        columns: 5,
        rows: 3,
        tiles: ['c1', 'c2'].map((camera) => ({ camera, stream: 'auto' })),
      }),
    },
    ...options,
    routes: { ...routes, ...options.routes },
  });
type Harness = Awaited<ReturnType<typeof open>>;
const bodies = ({ server }: Harness, end: string) =>
  server.requests.filter((r) => r.method === 'POST' && r.url.pathname.endsWith(end)).map((r) => r.body);
const tile = (number: number) => screen.getByTestId(`tile-${number}`);
const dialog = () => within(screen.getByTestId('confirm-dialog'));
const accessible = async (element: Element) => {
  const result = await axe.run(element, { rules: { 'color-contrast': { enabled: false } } });
  expect(result.violations.map((v) => v.id)).toEqual([]);
};
/** Plays the recording of the first camera and gives the buttons of its bar. */
const recording = async (options: HarnessOptions = {}) => {
  const user = userEvent.setup();
  const h = await open(options);
  await user.click(await within(tile(1)).findByRole('button', { name: 'Again from 30 s ago' }));
  return { h, user, bar: within(await screen.findByTestId('playback')) };
};

let saved: string[];
let addresses: string[];
beforeEach(() => {
  installFakes();
  limits = {};
  codes = ['operate.devices.view', 'video.live', 'video.playback', 'video.export'];
  saved = [];
  addresses = [];
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    saved.push(this.download);
    addresses.push(this.href);
  });
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-056 pictures', () => {
  it('VID-U-056 one of now: shown, saved with its name, and gone with the dialog', async () => {
    const user = userEvent.setup();
    const h = await open();
    await user.click(await within(tile(1)).findByRole('button', { name: 'Take a picture' }));
    expect(await dialog().findByTestId('snapshot')).toBeTruthy();
    expect(bodies(h, '/snapshot')).toHaveLength(1);
    await accessible(screen.getByTestId('confirm-dialog'));
    await user.click(dialog().getByRole('button', { name: 'Save' }));
    expect(saved).toEqual(['Quay 1.png']);
    vi.mocked(URL.revokeObjectURL).mockClear();
    await user.click(dialog().getByRole('button', { name: 'Close' }));
    expect(screen.queryByTestId('snapshot')).toBeNull();
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:picture');
  });

  it('VID-U-056 the picture goes when the screen locks', async () => {
    const user = userEvent.setup();
    await open({ idleLockMs: 700 });
    await user.click(await within(tile(1)).findByRole('button', { name: 'Take a picture' }));
    await dialog().findByTestId('snapshot');
    await screen.findByRole('dialog', { name: 'Session locked' }, { timeout: 3_000 });
    await waitFor(() => {
      expect(document.querySelector('[data-testid="snapshot"]')).toBeNull();
    });
  });

  it('VID-U-056 one of a recording is of the moment that is shown; a refusal is said, and tried again by hand', async () => {
    let refused = true;
    const { h, user, bar } = await recording({
      routes: {
        'POST /api/v1/video/cameras/{id}/playback/snapshot': () =>
          refused ? problem(404, 'video.recording.none') : { id: 'p2', name: 'Quay 2.png' },
      },
    });
    const about = Date.now() - 30_000;
    await user.click(await bar.findByRole('button', { name: 'Take a picture' }));
    expect((await dialog().findByRole('alert')).textContent).toBe('There is no recording at this time.');
    const [first] = bodies(h, '/playback/snapshot') as { at: string }[];
    expect(Math.abs(Date.parse(first?.at ?? '') - about)).toBeLessThan(5_000);
    refused = false;
    await user.click(dialog().getByRole('button', { name: 'Try again' }));
    expect(await dialog().findByTestId('snapshot')).toBeTruthy();
    expect(bodies(h, '/playback/snapshot')).toEqual([first, first]);
  });

  it('VID-U-056 nothing is offered that the camera or the rights do not allow', async () => {
    limits = { snapshot: false, bookmarks: false };
    codes = codes.filter((code) => code !== 'video.export');
    const { bar } = await recording();
    await bar.findByLabelText('Speed');
    for (const name of ['Take a picture', 'Bookmark', 'Export']) {
      expect(screen.queryByRole('button', { name })).toBeNull();
    }
  });
});

describe('VID-U-056 bookmarks', () => {
  it('VID-U-056 a text for the moment that is shown; the line is read again', async () => {
    const { h, user, bar } = await recording();
    await user.click(await bar.findByRole('button', { name: 'Bookmark' }));
    const set = dialog().getByRole<HTMLButtonElement>('button', { name: 'Set the bookmark' });
    expect(set.disabled).toBe(true);
    await user.type(dialog().getByLabelText('What is there to see?'), ' A lorry ');
    const lines = () => h.server.requests.filter((r) => r.url.pathname.endsWith('/timeline')).length;
    const before = lines();
    await user.click(set);
    await waitFor(() => {
      expect(screen.queryByTestId('confirm-dialog')).toBeNull();
    });
    expect(bodies(h, '/bookmarks')).toEqual([{ at: expect.any(String) as string, text: 'A lorry' }]);
    await waitFor(() => {
      expect(lines()).toBeGreaterThan(before);
    });
  });
});

describe('VID-U-056 exports', () => {
  it('VID-U-056 asks for what the service wants: the reason, then who asks', async () => {
    const { h, user, bar } = await recording({
      routes: {
        'POST /api/v1/video/exports': ({ body }) => {
          const { reason, stepUpToken } = body as { reason?: string; stepUpToken?: string };
          return reason === undefined
            ? refusal(400, 'common.validation.failed', [{ path: '/reason', code: 'common.value.required', args: {} }])
            : stepUpToken === undefined
              ? refusal(403, 'identity.stepup.required')
              : asked;
        },
        'POST /api/v1/auth/step-up': () => ({ stepUpToken: 'proof', expiresAt: '2026-12-28T07:00:00.000Z' }),
      },
    });
    await user.click(await bar.findByRole('button', { name: 'Export' }));
    await accessible(screen.getByTestId('confirm-dialog'));
    // One kind of file, and no password: there is nothing to choose.
    expect(dialog().queryByLabelText('File')).toBeNull();
    expect(dialog().queryByLabelText(/^Password/)).toBeNull();
    await user.click(dialog().getByRole('button', { name: 'Export' }));
    expect((await dialog().findByRole('alert')).textContent).toBe('You have to give a reason.');
    await user.type(dialog().getByLabelText('Reason'), 'Theft');
    await user.click(dialog().getByRole('button', { name: 'Export' }));
    await user.type(await screen.findByTestId('step-up-secret'), 'pw');
    await user.click(dialog().getByTestId('dialog-confirm'));
    expect(await dialog().findByText(/second person/)).toBeTruthy();
    const last = bodies(h, '/exports').at(-1) as Record<string, string>;
    expect(last).toMatchObject({
      cameras: ['c1'],
      format: 'application/zip',
      reason: 'Theft',
      stepUpToken: 'proof',
    });
    // Whole minutes around what is shown, and nothing that is not recorded yet.
    expect(Date.parse(last['from'] ?? '') % 60_000).toBe(0);
    expect(Date.parse(last['from'] ?? '')).toBeLessThanOrEqual(Date.now() - 90_000);
    expect(Date.parse(last['to'] ?? '')).toBeLessThanOrEqual(Date.now());
    await user.click(dialog().getByRole('link', { name: 'Video exports' }));
    expect(await screen.findByRole('heading', { name: 'Video exports' })).toBeTruthy();
  });

  it('VID-U-056 a password is typed twice, and the end is after the beginning', async () => {
    limits = { exportPassword: true, exportFormats: ['video/mp4', 'application/zip'] };
    const { h, user, bar } = await recording({ routes: { 'POST /api/v1/video/exports': () => asked } });
    await user.click(await bar.findByRole('button', { name: 'Export' }));
    const ask = dialog().getByRole<HTMLButtonElement>('button', { name: 'Export' });
    await user.type(dialog().getByLabelText(/^Password/), 'secret');
    await user.type(dialog().getByLabelText('The password again'), 'secre');
    expect(ask.disabled).toBe(true);
    await user.type(dialog().getByLabelText('The password again'), 't');
    expect(ask.disabled).toBe(false);
    const [from, to] = dialog().getAllByTestId<HTMLInputElement>('datetime-native-input') as [
      HTMLInputElement,
      HTMLInputElement,
    ];
    const end = to.value;
    fireEvent.change(to, { target: { value: from.value } });
    expect(ask.disabled).toBe(true);
    fireEvent.change(to, { target: { value: end } });
    await user.selectOptions(dialog().getByLabelText('File'), 'ZIP');
    await user.click(ask);
    await waitFor(() => {
      expect(bodies(h, '/exports')).toEqual([
        expect.objectContaining({ password: 'secret', format: 'application/zip' }),
      ]);
    });
  });

  it('VID-U-056 tiles in step are exported together', async () => {
    const { h, user, bar } = await recording({ routes: { 'POST /api/v1/video/exports': () => asked } });
    await user.click(await within(tile(2)).findByRole('button', { name: 'Again from 30 s ago' }));
    await user.click(await screen.findByRole('checkbox', { name: /in step/ }));
    await user.click(await within(screen.getByTestId('playback')).findByRole('button', { name: 'Export' }));
    expect(dialog().getByText(/Quay.* and .*Gate/)).toBeTruthy();
    await user.click(dialog().getByRole('button', { name: 'Export' }));
    await waitFor(() => {
      expect(bodies(h, '/exports')).toEqual([expect.objectContaining({ cameras: ['c1', 'c2'] })]);
    });
    expect(bar).toBeTruthy();
  });
});

describe('VID-U-139 the page of the exports', () => {
  it('VID-U-139 follows the live topic, saves the file, and ends what did not end', async () => {
    const user = userEvent.setup();
    let items = [{ ...asked, state: 'running', progress: 10 }, ready];
    const h = await open({
      initialEntries: ['/video/exports'],
      routes: {
        'GET /api/v1/video/exports': () => ({ items, nextCursor: null }),
        'DELETE /api/v1/video/exports/{id}': () => {
          items = [{ ...asked, state: 'cancelled' }, ready];
          return new Response(null, { status: 204 });
        },
      },
    });
    const rows = async () => (await screen.findAllByTestId('export')).map((e) => within(e));
    expect((await rows())[0]?.getByText('Being made, 10 %')).toBeTruthy();
    act(() => {
      h.live.emitSnapshot('videoExports', [decodeExport(['e1', 'running', 40, null, null])], 1);
    });
    expect((await rows())[0]?.getByText('Being made, 40 %')).toBeTruthy();
    expect((await rows())[1]?.getByTestId('sha256').textContent).toBe(ready.sha256);
    await accessible(screen.getByRole('region', { name: 'My exports' }));

    await user.click(screen.getByRole('button', { name: 'Save the file' }));
    await waitFor(() => {
      expect(saved).toEqual([ready.fileName]);
    });
    // The browser loads it by itself: nothing of the file came into the page.
    expect(new URL(addresses[0] ?? '').pathname).toBe('/api/v1/files/f1/content');
    expect(h.server.requests.some((r) => r.url.pathname.endsWith('/content'))).toBe(false);
    await user.click(screen.getByRole('button', { name: 'Cancel the export' }));
    act(() => {
      h.live.emitDelta('videoExports', decodeExport(['e1', 'cancelled', 40, null, null]), 2);
    });
    expect(await screen.findByText('Cancelled')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Cancel the export' })).toBeNull();
  });

  it('VID-U-139 a second person approves or refuses with a reason', async () => {
    const user = userEvent.setup();
    const h = await open({
      initialEntries: ['/video/exports'],
      routes: {
        'GET /api/v1/video/exports/approvals': () => ({ items: [asked] }),
        'POST /api/v1/video/exports/{id}/approve': () => problem(409, 'video.export.approval.not_pending'),
        'POST /api/v1/video/exports/{id}/reject': () => new Response(null, { status: 204 }),
      },
    });
    const waiting = within(await screen.findByRole('region', { name: /wait for you/ }));
    expect(waiting.getByText(/Theft at the gate/)).toBeTruthy();
    // It is not theirs: they decide, they do not end it or get the file.
    expect(waiting.queryByRole('button', { name: 'Cancel the export' })).toBeNull();
    await user.click(waiting.getByRole('button', { name: 'Approve' }));
    expect((await waiting.findByRole('alert')).textContent).toMatch(/does not wait for a decision/);
    await user.click(waiting.getByRole('button', { name: 'Refuse' }));
    expect(dialog().getByRole<HTMLButtonElement>('button', { name: 'Refuse' }).disabled).toBe(true);
    await user.type(dialog().getByLabelText('Reason'), 'Not needed');
    await user.click(dialog().getByRole('button', { name: 'Refuse' }));
    await waitFor(() => {
      expect(bodies(h, '/reject')).toEqual([{ reason: 'Not needed' }]);
    });
  });
});
