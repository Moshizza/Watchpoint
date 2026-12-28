import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem, type Handler } from '@watchpoint/operation/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { lockRenewMs, lockWaitMs } from './forms/useSoftLock.ts';
import { draftOf, locationType, renderConfig } from './test-support/fixtures.tsx';

type Harness = Awaited<ReturnType<typeof renderConfig>>;

/** The requests about locks so far: `take`, `renew`, `free` and `look`. */
const asked = (h: Harness) =>
  h.server.requests
    .filter((r) => r.url.pathname.includes('/config/locks/'))
    .map((r) =>
      r.method === 'DELETE'
        ? 'free'
        : r.method === 'GET'
          ? 'look'
          : r.url.pathname.endsWith('/renew')
            ? 'renew'
            : 'take',
    );
const lock = (user = 'user-1') => ({
  id: 'lock-1',
  ref: { type: locationType, id: 'l1' },
  user,
  acquiredAt: '2026-12-17T10:00:00Z',
  expiresAt: '2026-12-17T10:30:00Z',
});
/** An answer that is given when the test says so. */
function later<T>() {
  let give: (value: T) => void = () => undefined;
  const answer = new Promise<T>((resolve) => {
    give = resolve;
  });
  return { answer, give };
}
const wait = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));
const isLocked = async () => (await screen.findByTestId('object-editor')).querySelector('fieldset')?.disabled;
const open = (routes: Record<string, Handler> = {}, more: object = {}) =>
  renderConfig({ initialEntries: ['/config/locations/l1'], routes, ...more });
const goTo = (name: string) => {
  fireEvent.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name }));
};
const free = () => new Response(null, { status: 204 });

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
});
afterEach(() => {
  vi.useRealTimers();
});

describe('leaving an editor while it saves', () => {
  /** An editor whose save is written, and whose answer after it (the document read again) is still on its way. */
  async function saving(put: () => unknown) {
    const reading = later<unknown>();
    const written = later<unknown>();
    let isWritten = false;
    const draft = draftOf();
    const h = await open(
      {
        'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': () =>
          isWritten
            ? reading.answer
            : { source: 'live', document: { version: 3, content: { name: 'Lobby', kind: 'room' } }, liveVersion: 3 },
        'PUT /api/v1/drafts/{id}/entries': async () => {
          await written.answer;
          isWritten = true;
          return put();
        },
      },
      { draft },
    );
    fireEvent.change(await screen.findByDisplayValue('Lobby'), { target: { value: 'Hall' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    return { h, reading, written };
  }

  it('UIF-U-200 waits for the save instead of asking, then leaves and frees the object', async () => {
    const changed = draftOf({ version: 5, name: { default: 'Written', translations: {} } });
    const { h, reading, written } = await saving(() => ({ draft: changed, problems: [] }));
    written.give(undefined);
    // The bar knows the change before the form counts as saved.
    await waitFor(() => expect(screen.getByTestId('draft-bar').textContent).toContain('Written'));
    goTo('Devices');
    expect(screen.queryByRole('dialog', { name: 'Leave without saving?' })).toBeNull();
    expect(screen.getByTestId('object-editor')).toBeDefined();
    reading.give({
      source: 'draft',
      document: { version: 3, content: { name: 'Hall', kind: 'room' } },
      liveVersion: 3,
    });
    await waitFor(() => expect(screen.queryByTestId('object-editor')).toBeNull());
    expect(screen.queryByRole('dialog', { name: 'Leave without saving?' })).toBeNull();
    await waitFor(() => expect(asked(h)).toEqual(['take', 'free']));
  });

  it('UIF-U-201 asks when the save it waited for fails', async () => {
    const { h, written } = await saving(() => problem(503, 'common.unavailable'));
    goTo('Devices');
    expect(screen.queryByRole('dialog', { name: 'Leave without saving?' })).toBeNull();
    written.give(undefined);
    expect(await screen.findByRole('dialog', { name: 'Leave without saving?' })).toBeDefined();
    expect(asked(h)).toEqual(['take']);
  });
});

describe('the soft lock of an editor', () => {
  it('UIF-U-202 a release that fails is tried again, and not after it succeeded', async () => {
    let refused = 3;
    const h = await open({
      'DELETE /api/v1/config/locks/{lockId}': () => {
        refused -= 1;
        return refused >= 0 ? problem(503, 'common.unavailable') : free();
      },
    });
    await screen.findByDisplayValue('Lobby');
    await waitFor(() => expect(asked(h)).toEqual(['take']));
    goTo('Devices');
    await wait(60_000);
    expect(asked(h)).toEqual(['take', 'free', 'free', 'free', 'free']);
    await wait(120_000);
    expect(asked(h)).toHaveLength(5);
  });

  it('UIF-U-203 closing the window frees the object', async () => {
    const h = await open();
    await screen.findByDisplayValue('Lobby');
    await waitFor(() => expect(asked(h)).toEqual(['take']));
    window.dispatchEvent(new Event('pagehide'));
    await waitFor(() => expect(asked(h)).toEqual(['take', 'free']));
  });

  it('UIF-U-204 opened again at once, the object is taken only after its release was answered', async () => {
    const releasing = later<Response>();
    const h = await open({ 'DELETE /api/v1/config/locks/{lockId}': () => releasing.answer });
    await screen.findByDisplayValue('Lobby');
    await waitFor(() => expect(asked(h)).toEqual(['take']));
    goTo('Devices');
    await waitFor(() => expect(asked(h)).toEqual(['take', 'free']));
    fireEvent.click(screen.getByRole('button', { name: 'Back' }));
    await screen.findByDisplayValue('Lobby');
    await wait(1_000);
    expect(asked(h)).toEqual(['take', 'free']);
    expect(await isLocked()).toBe(true);
    releasing.give(free());
    await waitFor(() => expect(asked(h)).toEqual(['take', 'free', 'take']));
    await waitFor(async () => expect(await isLocked()).toBe(false));
  });

  it('UIF-U-205 a release waits for the renewal that is on its way', async () => {
    const renewing = later<unknown>();
    const h = await open({
      'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
        params['objectId'] === 'renew' ? renewing.answer : lock(),
    });
    await screen.findByDisplayValue('Lobby');
    await waitFor(() => expect(asked(h)).toEqual(['take']));
    await wait(lockRenewMs);
    expect(asked(h)).toEqual(['take', 'renew']);
    goTo('Devices');
    await wait(1_000);
    expect(asked(h)).toEqual(['take', 'renew']);
    renewing.give(lock());
    await waitFor(() => expect(asked(h)).toEqual(['take', 'renew', 'free']));
  });

  it('UIF-U-206 without a confirmed lock nothing can be changed; the page says why and asks again', async () => {
    let answers = false;
    const h = await open({
      'POST /api/v1/config/locks/{type}/{objectId}': () => (answers ? lock() : problem(503, 'common.unavailable')),
    });
    await screen.findByDisplayValue('Lobby');
    const said = await screen.findByTestId('lock-missing');
    expect(said.textContent).toContain('Read only: this object could not be reserved for you.');
    expect(await isLocked()).toBe(true);
    answers = true;
    await wait(lockWaitMs);
    await waitFor(() => expect(screen.queryByTestId('lock-missing')).toBeNull());
    expect(await isLocked()).toBe(false);
    expect(asked(h)).toEqual(['take', 'take']);
  });

  it('UIF-U-207 an object that was freed between two questions is asked for again, not opened without a lock', async () => {
    let isHeld = true;
    const h = await open({
      'POST /api/v1/config/locks/{type}/{objectId}': () => {
        const was = isHeld;
        isHeld = false;
        return was ? problem(409, 'config.lock.held_by') : lock();
      },
      'GET /api/v1/config/locks/{type}/{objectId}': free,
    });
    await screen.findByDisplayValue('Lobby');
    await wait(lockWaitMs);
    await waitFor(() => expect(asked(h)).toEqual(['take', 'look', 'take']));
    await waitFor(async () => expect(await isLocked()).toBe(false));
  });

  it('UIF-U-208 a renewal without an answer is tried again soon, not a minute later', async () => {
    let answers = false;
    const h = await open({
      'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
        params['objectId'] === 'renew' && !answers ? problem(503, 'common.unavailable') : lock(),
    });
    await screen.findByDisplayValue('Lobby');
    await waitFor(() => expect(asked(h)).toEqual(['take']));
    await wait(lockRenewMs);
    expect(asked(h)).toEqual(['take', 'renew']);
    answers = true;
    await wait(lockWaitMs);
    expect(asked(h)).toEqual(['take', 'renew', 'renew']);
    await wait(lockWaitMs * 3);
    expect(asked(h)).toHaveLength(3);
  });

  describe('taken by another window of the same person', () => {
    /** A server with one lock: taking it again gives a new id, and the old one is not there any more (CFG §9). */
    function server() {
      const state = { ids: 1, held: undefined as { id: string; user: string } | undefined, name: 'Lobby' };
      const take = (user = 'user-1') => (state.held = { id: `lock-${String((state.ids += 1))}`, user });
      const routes: Record<string, Handler> = {
        'GET /api/v1/locations/{id}': () => ({ content: { name: state.name, kind: 'room' }, version: 3 }),
        // Also answers `…/locks/{lockId}/renew`, which has the same shape.
        'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) => {
          if (params['objectId'] === 'renew') {
            return state.held?.id === params['type']
              ? { ...lock(), ...state.held }
              : problem(404, 'config.lock.not_found');
          }
          return state.held !== undefined && state.held.user !== 'user-1'
            ? problem(409, 'config.lock.held_by')
            : { ...lock(), ...take() };
        },
        'GET /api/v1/config/locks/{type}/{objectId}': () =>
          state.held === undefined ? free() : { ...lock(), ...state.held },
        'DELETE /api/v1/config/locks/{lockId}': ({ params }) => {
          if (state.held?.id !== params['lockId']) {
            return problem(404, 'config.lock.not_found');
          }
          state.held = undefined;
          return free();
        },
      };
      return { state, take, routes };
    }

    it('UIF-U-211 the window that lost it is read-only, says so, and does not take it back by itself', async () => {
      const { take, state, routes } = server();
      const h = await open(routes);
      await screen.findByDisplayValue('Lobby');
      await waitFor(async () => expect(await isLocked()).toBe(false));
      const other = take();
      await wait(lockRenewMs);
      expect((await screen.findByTestId('lock-elsewhere')).textContent).toContain('open in another window of yours');
      expect(await isLocked()).toBe(true);
      await wait(lockRenewMs * 5);
      expect(state.held).toEqual(other);
      expect(asked(h).filter((what) => what === 'take')).toHaveLength(1);
      // Closing it frees nothing: the other window goes on.
      goTo('Devices');
      await wait(1_000);
      expect(state.held).toEqual(other);
    });

    it('UIF-U-212 going on here takes it, and shows what the other window saved', async () => {
      const { take, state, routes } = server();
      await open(routes);
      await screen.findByDisplayValue('Lobby');
      await waitFor(async () => expect(await isLocked()).toBe(false));
      const other = take();
      await wait(lockRenewMs);
      const said = await screen.findByTestId('lock-elsewhere');
      state.name = 'Entrance';
      fireEvent.click(within(said).getByRole('button', { name: 'Go on here' }));
      await screen.findByDisplayValue('Entrance');
      await waitFor(async () => expect(await isLocked()).toBe(false));
      expect(screen.queryByTestId('lock-elsewhere')).toBeNull();
      expect(state.held?.id).not.toBe(other.id);
    });

    it('UIF-U-213 a lock that ran out, and that nobody has, is taken again without a question', async () => {
      const { state, routes } = server();
      await open(routes);
      await screen.findByDisplayValue('Lobby');
      await waitFor(async () => expect(await isLocked()).toBe(false));
      state.held = undefined;
      await wait(lockRenewMs);
      await waitFor(() => expect(state.held?.user).toBe('user-1'));
      await waitFor(async () => expect(await isLocked()).toBe(false));
      expect(screen.queryByTestId('lock-elsewhere')).toBeNull();
    });
  });

  it('UIF-U-214 the lock of one object never opens the next one shown in the same editor', async () => {
    const second = later<unknown>();
    const taken: string[] = [];
    const h = await open({
      'GET /api/v1/locations/{id}': ({ params }) => ({
        content: { name: params['id'] === 'l1' ? 'Lobby' : 'Cellar', kind: 'room' },
        version: 3,
      }),
      'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) => {
        taken.push(params['objectId'] ?? '');
        return params['objectId'] === 'l2' ? second.answer : lock();
      },
    });
    await screen.findByDisplayValue('Lobby');
    await waitFor(async () => expect(await isLocked()).toBe(false));
    // The address changes, the editor stays.
    fireEvent.click(screen.getByTestId('next-object').querySelector('a') as HTMLElement);
    await screen.findByDisplayValue('Cellar');
    expect(await isLocked()).toBe(true);
    await waitFor(() => expect(taken).toEqual(['l1', 'l2']));
    expect(await isLocked()).toBe(true);
    second.give(lock());
    await waitFor(async () => expect(await isLocked()).toBe(false));
    expect(asked(h)).toEqual(['take', 'free', 'take']);
  });
});
