import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { lockRenewMs, lockWaitMs } from './forms/useSoftLock.ts';
import { draftOf, editPermissions, entry, locationType, problemOf, renderConfig } from './test-support/fixtures.tsx';

type Harness = Awaited<ReturnType<typeof renderConfig>>;

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const paths = (h: Harness, method = 'GET') =>
  h.server.requests.filter((r) => r.method === method).map((r) => r.url.pathname);
const nameInput = () => screen.findByDisplayValue('Lobby');
const editor = () => screen.findByTestId('object-editor');
const save = () => within(screen.getByTestId('object-editor')).getByRole('button', { name: 'Save' });
const accepted = (body: unknown) =>
  new Response(JSON.stringify(body), { status: 202, headers: { 'Content-Type': 'application/json' } });

afterEach(() => {
  vi.useRealTimers();
});

describe('object editor', () => {
  it('UIF-U-006 useDraftObject reads through the draft with an active draft, the module endpoint otherwise', async () => {
    const withDraft = await renderConfig({ initialEntries: ['/config/locations/l1'], draft: draftOf() });
    await nameInput();
    expect(paths(withDraft)).toContain('/api/v1/drafts/d1/objects/registry.location/l1');
    expect(paths(withDraft)).not.toContain('/api/v1/locations/l1');
    withDraft.unmount();

    const quick = await renderConfig({ initialEntries: ['/config/locations/l1'] });
    await nameInput();
    expect(paths(quick)).toContain('/api/v1/locations/l1');
    expect(paths(quick).some((path) => path.includes('/objects/'))).toBe(false);
  });

  it('UIF-U-133 nothing can be typed or saved before the document is loaded', async () => {
    let answer: (document: unknown) => void = () => undefined;
    const document = new Promise((resolve) => {
      answer = resolve;
    });
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: { 'GET /api/v1/locations/{id}': () => document },
    });
    const group = (await editor()).querySelector('fieldset');
    expect(group?.disabled).toBe(true);
    expect((save() as HTMLButtonElement).disabled).toBe(true);

    answer({ content: { name: 'Lobby', kind: 'room' }, version: 3 });
    await nameInput();
    expect(group?.disabled).toBe(false);
  });

  it('UIF-U-136 the form opens for typing only with the values of the document in it', async () => {
    let answer: (document: unknown) => void = () => undefined;
    const document = new Promise((resolve) => {
      answer = resolve;
    });
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: { 'GET /api/v1/locations/{id}': () => document },
    });
    const group = (await editor()).querySelector('fieldset');
    // What the page shows at the moment the fields are enabled, not some milliseconds later.
    const shownWhenEnabled: (string | undefined)[] = [];
    const observer = new MutationObserver(() => {
      if (group?.disabled === false) {
        shownWhenEnabled.push(group.querySelector('input')?.value);
      }
    });
    observer.observe(group as HTMLFieldSetElement, { attributes: true, attributeFilter: ['disabled'] });

    answer({ content: { name: 'Lobby', kind: 'room' }, version: 3 });
    await nameInput();
    await waitFor(() => {
      expect(group?.disabled).toBe(false);
    });
    observer.disconnect();
    expect(shownWhenEnabled).toEqual(['Lobby']);
  });

  it('UIF-U-148 what is typed the moment the form opens stays', async () => {
    let answer: (document: unknown) => void = () => undefined;
    const document = new Promise((resolve) => {
      answer = resolve;
    });
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: { 'GET /api/v1/locations/{id}': () => document },
    });
    const group = (await editor()).querySelector('fieldset') as HTMLFieldSetElement;
    // The rest of the page is there, so nothing else makes React hurry.
    await act(() => new Promise((resolve) => setTimeout(resolve, 100)));
    // A slow computer: React gives the browser a turn after each of its steps, so the user can type between two of them.
    let now = performance.now();
    const clock = vi.spyOn(performance, 'now').mockImplementation(() => (now += 10));
    const open = group.removeAttribute.bind(group);
    group.removeAttribute = (name) => {
      open(name);
      if (name === 'disabled') {
        queueMicrotask(() => {
          const input = group.querySelector('input') as HTMLInputElement;
          Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(input, 'Main lobby');
          input.dispatchEvent(new Event('input', { bubbles: true }));
        });
      }
    };

    answer({ content: { name: 'Lobby', kind: 'room' }, version: 3 });
    await waitFor(() => {
      expect(group.disabled).toBe(false);
    });
    // Not only the next render: what React does afterwards too.
    await new Promise((resolve) => setTimeout(resolve, 50));
    clock.mockRestore();
    expect(group.querySelector('input')?.value).toBe('Main lobby');
    expect((save() as HTMLButtonElement).disabled).toBe(false);
  });

  it('UIF-U-007 saving with a draft puts the entry; its problems show inline', async () => {
    const user = userEvent.setup();
    const puts: { body: unknown; ifMatch: string | null }[] = [];
    const kindProblem = problemOf('l1', '/kind', 'error', 'common.value.not_allowed');
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      draft: draftOf(),
      routes: {
        'PUT /api/v1/drafts/{id}/entries': ({ body, request }) => {
          puts.push({ body, ifMatch: request.headers.get('If-Match') });
          return {
            draft: draftOf({ version: 5, entries: [entry('l1')], problems: [kindProblem] }),
            entry: null,
            problems: [kindProblem],
          };
        },
      },
    });
    const name = await nameInput();
    await user.clear(name);
    await user.type(name, 'Main lobby');
    await user.click(save());

    await waitFor(() =>
      expect(puts).toEqual([
        {
          body: {
            ref: { type: locationType, id: 'l1' },
            operation: 'update',
            baseVersion: 3,
            content: { name: 'Main lobby', kind: 'room' },
          },
          ifMatch: '"4"',
        },
      ]),
    );
    expect((await screen.findByTestId('field-error-kind')).textContent).toBe('This value is not allowed.');
    expect(screen.getByText('Saved in the draft.')).toBeTruthy();
    expect(within(screen.getByTestId('draft-bar')).getByTestId('draft-entries').textContent).toBe('1 change');
  });

  it('UIF-U-008 quick edit sends If-Match; a stale version offers reload or merge', async () => {
    const user = userEvent.setup();
    const live = { l1: { content: { name: 'Lobby', kind: 'room' } as Record<string, unknown>, version: 3 } };
    const patches: { body: unknown; ifMatch: string | null }[] = [];
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      live,
      routes: {
        'PATCH /api/v1/locations/{id}': ({ body, request }) => {
          const ifMatch = request.headers.get('If-Match');
          patches.push({ body, ifMatch });
          if (ifMatch === '"3"') {
            // Someone else published kind = zone meanwhile.
            live.l1 = { content: { name: 'Lobby', kind: 'zone' }, version: 4 };
            return problem(412, 'common.version.conflict');
          }
          return { ...live.l1, version: 5 };
        },
      },
    });
    const name = await nameInput();
    await user.clear(name);
    await user.type(name, 'Main lobby');
    await user.click(save());

    const prompt = await screen.findByTestId('conflict-prompt');
    expect(prompt.textContent).toContain('Someone changed this object meanwhile.');

    // What the other one changed, and nothing else; the text typed here is still there.
    const diff = await within(prompt).findByTestId('field-diff');
    expect(
      within(diff)
        .getAllByRole('row')
        .slice(1)
        .map((row) => row.textContent),
    ).toEqual(['/kind"room""zone"']);
    expect(screen.getByDisplayValue('Main lobby')).toBeTruthy();
    await user.click(within(prompt).getByRole('button', { name: 'Reload and keep my changes' }));
    await waitFor(() => expect(screen.queryByTestId('conflict-prompt')).toBeNull());
    expect((screen.getByDisplayValue('Main lobby') as HTMLInputElement).id).toBe('field-name');
    expect((screen.getByDisplayValue('zone') as HTMLSelectElement).id).toBe('field-kind');

    await user.click(save());
    expect(await screen.findByText('Saved and published.')).toBeTruthy();
    expect(patches.map((p) => p.ifMatch)).toEqual(['"3"', '"4"']);
    expect(patches[1]?.body).toEqual({ name: 'Main lobby', kind: 'zone' });
  });

  it('UIF-U-009 a quick edit answered 202 shows the awaiting-approval notice with its link', async () => {
    const user = userEvent.setup();
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: { 'PATCH /api/v1/locations/{id}': () => accepted({ draftId: 'h1' }) },
    });
    const name = await nameInput();
    await user.type(name, ' A');
    await user.click(save());
    const notices = await screen.findByTestId('config-notices');
    const link = within(notices).getByRole('link', { name: 'Your change awaits approval.' });
    expect(link.getAttribute('href')).toBe('/config/drafts/h1');
  });

  it('UIF-U-130 a quick edit that needs a proof keeps the change and offers a draft for it', async () => {
    const user = userEvent.setup();
    const entries: unknown[] = [];
    const h = await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: {
        'PATCH /api/v1/locations/{id}': () => problem(403, 'identity.stepup.required'),
        'POST /api/v1/drafts': ({ body }) => {
          expect(body).toEqual({ name: 'Locations' });
          h.setDraft(draftOf({ id: 'd7', version: 1 }));
          return draftOf({ id: 'd7', version: 1 });
        },
        'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
          entries.push(body);
          const next = draftOf({ id: 'd7', version: 2, entries: [entry('l1')] });
          h.setDraft(next);
          return { draft: next, entry: null, problems: [] };
        },
      },
    });
    const name = await nameInput();
    await user.type(name, ' A');
    await user.click(save());
    const prompt = await screen.findByTestId('confirm-prompt');
    expect(prompt.textContent).toContain('can only be published after you confirm your identity');
    expect(screen.getByDisplayValue('Lobby A')).toBeTruthy();

    await user.click(within(prompt).getByRole('button', { name: 'Save in a new draft' }));
    expect(await screen.findByText('Saved in the draft.')).toBeTruthy();
    expect(entries).toEqual([
      expect.objectContaining({
        ref: { type: 'registry.location', id: 'l1' },
        operation: 'update',
        content: expect.objectContaining({ name: 'Lobby A' }) as unknown,
      }),
    ]);
    expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d7');
    expect(screen.queryByTestId('confirm-prompt')).toBeNull();
  });

  it('UIF-U-020 soft lock is acquired, renewed every 60 s and released on leaving', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
    const h = await renderConfig({ initialEntries: ['/config/locations/l1'] });
    await nameInput();
    await waitFor(() => expect(paths(h, 'POST')).toContain('/api/v1/config/locks/registry.location/l1'));
    expect(paths(h, 'POST')).not.toContain('/api/v1/config/locks/lock-1/renew');
    act(() => {
      vi.advanceTimersByTime(lockRenewMs);
    });
    await waitFor(() => expect(paths(h, 'POST')).toContain('/api/v1/config/locks/lock-1/renew'));

    await user.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Devices' }));
    await waitFor(() => expect(paths(h, 'DELETE')).toContain('/api/v1/config/locks/lock-1'));
  });

  it('UIF-U-020 a lock held by someone else makes the editor read-only; take over needs the permission', async () => {
    const user = userEvent.setup();
    const breaks: unknown[] = [];
    let held = true;
    const routes = {
      'POST /api/v1/config/locks/{type}/{objectId}': () =>
        held
          ? problem(409, 'config.lock.held_by', { args: { user: 'user-2', since: '2026-12-17T09:00:00Z' } })
          : {
              id: 'lock-2',
              ref: { type: locationType, id: 'l1' },
              user: 'user-1',
              acquiredAt: '2026-12-17T10:00:00Z',
              expiresAt: '2026-12-17T10:30:00Z',
            },
      'GET /api/v1/config/locks/{type}/{objectId}': () => ({
        id: 'lock-9',
        ref: { type: locationType, id: 'l1' },
        user: 'user-2',
        acquiredAt: '2026-12-17T09:00:00Z',
        expiresAt: '2026-12-17T09:30:00Z',
      }),
      'POST /api/v1/config/locks/{type}/{objectId}/break': ({ body }: { body: unknown }) => {
        breaks.push(body);
        held = false;
        return new Response(null, { status: 204 });
      },
    };
    const without = await renderConfig({ initialEntries: ['/config/locations/l1'], routes });
    const banner = await screen.findByTestId('lock-banner');
    expect(plain(banner.textContent)).toContain('Being edited by user-2 since');
    // The form is in a disabled fieldset.
    expect((await nameInput()).closest('fieldset')?.disabled).toBe(true);
    expect(within(banner).queryByRole('button', { name: 'Take over' })).toBeNull();
    without.unmount();

    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      permissions: [...editPermissions, 'config.locks.break'],
      routes,
    });
    await user.click(
      await within(await screen.findByTestId('lock-banner')).findByRole('button', { name: 'Take over' }),
    );
    const dialog = await screen.findByRole('dialog', { name: 'Take over the lock?' });
    await user.type(within(dialog).getByRole('textbox'), 'Night shift');
    await user.click(within(dialog).getByRole('button', { name: 'Take over' }));
    await waitFor(() => expect(screen.queryByTestId('lock-banner')).toBeNull());
    expect(breaks).toEqual([{ reason: 'Night shift' }]);
    expect((await nameInput()).closest('fieldset')?.disabled).toBe(false);
  });

  it('UIF-U-153 the editor of an object somebody else held becomes editable, with their changes, when they let go', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let holder: string | undefined = 'user-2';
    let name = 'Lobby';
    const lock = (user: string) => ({
      id: `lock-of-${user}`,
      ref: { type: locationType, id: 'l1' },
      user,
      userName: user === 'user-2' ? 'Robin' : null,
      acquiredAt: '2026-12-17T09:00:00Z',
      expiresAt: '2026-12-17T09:30:00Z',
    });
    const h = await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: {
        'GET /api/v1/locations/{id}': () => ({ content: { name }, version: 2 }),
        'GET /api/v1/config/locks/{type}/{objectId}': () =>
          holder === undefined ? new Response(null, { status: 204 }) : lock(holder),
        // Also answers `…/locks/{lockId}/renew`, which has the same shape.
        'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
          params['objectId'] === 'renew'
            ? problem(404, 'config.lock.not_found')
            : holder === undefined || holder === 'user-1'
              ? lock((holder = 'user-1'))
              : problem(409, 'config.lock.held_by', { args: { user: holder, since: '2026-12-17T09:00:00Z' } }),
      },
    });
    const locked = async () => (await editor()).querySelector('fieldset')?.disabled;
    expect(plain((await screen.findByTestId('lock-banner')).textContent)).toContain('Being edited by Robin since');
    act(() => {
      vi.advanceTimersByTime(lockWaitMs);
    });
    await waitFor(() => expect(paths(h, 'GET').filter((path) => path.includes('/config/locks/'))).toHaveLength(2));
    expect(await locked()).toBe(true);

    name = 'Entrance';
    holder = undefined;
    act(() => {
      vi.advanceTimersByTime(lockWaitMs);
    });
    await screen.findByDisplayValue('Entrance');
    await waitFor(() => expect(screen.queryByTestId('lock-banner')).toBeNull());
    expect(await locked()).toBe(false);

    // Taken over by somebody else: the next renewal finds out.
    holder = 'user-2';
    act(() => {
      vi.advanceTimersByTime(lockRenewMs);
    });
    await screen.findByTestId('lock-banner');
    expect(await locked()).toBe(true);
  });

  it('UIF-U-157 typed text stays when the lock was lost, and what somebody else saved meanwhile is said, not undone', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    let holder: string | undefined;
    let live = { content: { name: 'Lobby', kind: 'zone' }, version: 2 };
    const saved: { body: unknown; ifMatch: string | null }[] = [];
    const lock = (holding: string) => ({
      id: `lock-of-${holding}`,
      ref: { type: locationType, id: 'l1' },
      user: holding,
      userName: holding === 'user-2' ? 'Robin' : null,
      acquiredAt: '2026-12-17T09:00:00Z',
      expiresAt: '2026-12-17T09:30:00Z',
    });
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      routes: {
        'GET /api/v1/locations/{id}': () => live,
        'PATCH /api/v1/locations/{id}': ({ body, request }) => {
          saved.push({ body, ifMatch: request.headers.get('If-Match') });
          return live;
        },
        'GET /api/v1/config/locks/{type}/{objectId}': () =>
          holder === undefined ? new Response(null, { status: 204 }) : lock(holder),
        'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
          params['objectId'] === 'renew'
            ? problem(404, 'config.lock.not_found')
            : holder === undefined || holder === 'user-1'
              ? lock((holder = 'user-1'))
              : problem(409, 'config.lock.held_by', { args: { user: holder, since: '2026-12-17T09:00:00Z' } }),
      },
    });
    await user.type(await nameInput(), ' hall');

    holder = 'user-2';
    act(() => {
      vi.advanceTimersByTime(lockRenewMs);
    });
    await screen.findByTestId('lock-banner');
    live = { content: { name: 'Lobby', kind: 'room' }, version: 3 };
    holder = undefined;
    act(() => {
      vi.advanceTimersByTime(lockWaitMs);
    });

    await screen.findByTestId('conflict-prompt');
    await waitFor(() => expect(screen.queryByTestId('lock-banner')).toBeNull());
    expect(screen.getByDisplayValue('Lobby hall')).toBeTruthy();
    // Saving now would send the old kind with the new version.
    expect(screen.getByRole('button', { name: 'Save' })).toHaveProperty('disabled', true);

    await user.click(screen.getByRole('button', { name: 'Reload and keep my changes' }));
    await waitFor(() => expect(screen.queryByTestId('conflict-prompt')).toBeNull());
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]?.ifMatch).toBe('"3"');
    expect(saved[0]?.body).toMatchObject({ name: 'Lobby hall', kind: 'room' });
  });

  it('UIF-U-021 leaving with unsaved changes asks first', async () => {
    const user = userEvent.setup();
    await renderConfig({ initialEntries: ['/config/locations/l1'] });
    const name = await nameInput();
    await user.type(name, ' hall');
    const devices = within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Devices' });

    await user.click(devices);
    let dialog = await screen.findByRole('dialog', { name: 'Leave without saving?' });
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.getByDisplayValue('Lobby hall')).toBeTruthy();

    await user.click(devices);
    dialog = await screen.findByRole('dialog', { name: 'Leave without saving?' });
    await user.click(within(dialog).getByRole('button', { name: 'Leave' }));
    expect(await screen.findByRole('heading', { name: 'Devices', level: 1 })).toBeTruthy();
  });

  it('UIF-U-021 an unchanged editor leaves without asking', async () => {
    const user = userEvent.setup();
    await renderConfig({ initialEntries: ['/config/locations/l1'] });
    await nameInput();
    await user.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Devices' }));
    expect(await screen.findByRole('heading', { name: 'Devices', level: 1 })).toBeTruthy();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('UIF-U-022 schema groups render as sections; advanced fields behind the toggle', async () => {
    const user = userEvent.setup();
    await renderConfig({ initialEntries: ['/config/locations/l1'] });
    await nameInput();
    const main = screen.getByTestId('editor-group-main');
    const details = screen.getByTestId('editor-group-details');
    expect(within(main).getByLabelText(/Name/)).toBeTruthy();
    expect(within(details).getByRole('heading', { name: 'Details' })).toBeTruthy();
    expect(within(details).getByLabelText('Kind')).toBeTruthy();
    expect(within(details).queryByLabelText('Capacity')).toBeNull();
    await user.click(within(details).getByTestId('toggle-advanced'));
    expect(within(details).getByLabelText('Capacity')).toBeTruthy();
  });

  it('UIF-U-023 client validation messages are translated', async () => {
    const user = userEvent.setup();
    for (const culture of ['en', 'fr'] as const) {
      const h = await renderConfig({ initialEntries: ['/config/locations/l1'], culture });
      const name = await nameInput();
      await user.clear(name);
      expect((await screen.findByTestId('field-error-name')).textContent).toBe(
        culture === 'en' ? 'This field is required.' : 'Ce champ est obligatoire.',
      );
      await user.type(name, 'A');
      await waitFor(() =>
        expect(screen.getByTestId('field-error-name').textContent).toBe(
          culture === 'en' ? 'At least 2 characters.' : 'Au moins 2 caractères.',
        ),
      );
      h.unmount();
    }
  });

  it('UIF-U-134 the client validation knows every keyword of our schemas, without compiling them', async () => {
    const { validateClient } = await import('./forms/validation.ts');
    const schema = {
      type: 'object',
      required: ['a/b', 'gone'],
      properties: {
        'a/b': { type: 'string', minLength: 2, maxLength: 3, pattern: '^[a-z]+$' },
        gone: { type: 'string' },
        note: { type: 'string' },
        count: { type: 'integer', minimum: 1, maximum: 5 },
        kind: { type: 'string', enum: ['x', 'y'] },
        rows: { type: 'array', minItems: 1, items: { type: 'object', properties: { n: { type: 'number' } } } },
      },
    } as unknown as Parameters<typeof validateClient>[0];
    const check = (value: Record<string, unknown>) =>
      validateClient(schema, value).map((p) => `${p.path} ${p.key.split('.')[2]} ${JSON.stringify(p.args)}`);

    expect(check({ 'a/b': 'ab', gone: 'x', note: null, count: 5, kind: 'y', rows: [{ n: 1.5 }] })).toEqual([]);
    expect(check({ 'a/b': 'A', gone: null, count: 0, kind: 'z', rows: [{ n: 'one' }, 2] })).toEqual([
      '/gone required {}',
      '/a~1b minLength {"limit":2}',
      '/a~1b pattern {}',
      '/count minimum {"limit":1}',
      '/kind enum {}',
      '/rows/0/n type {"type":"number"}',
      '/rows/1 type {"type":"object"}',
    ]);
    expect(check({ 'a/b': 'abcd', gone: 'x', count: 1.5, rows: [] })).toEqual([
      '/a~1b maxLength {"limit":3}',
      '/count type {"type":"integer"}',
      '/rows invalid {}',
    ]);
    expect(check({ 'a/b': 'ab', gone: 'x', count: 6 })).toEqual(['/count maximum {"limit":5}']);
    // Not a valid expression: the server checks it.
    const broken = { type: 'object', properties: { id: { type: 'string', pattern: '^[a-z' } } } as typeof schema;
    expect(validateClient(broken, { id: '1' })).toEqual([]);
  });

  it('UIF-U-024 server problems are merged onto fields by JSON pointer, over client messages', async () => {
    const user = userEvent.setup();
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      draft: draftOf({
        entries: [entry('l1')],
        problems: [
          problemOf('l1', '/kind', 'error', 'common.value.not_allowed'),
          problemOf('l1', '/name', 'error', 'common.value.duplicate'),
          problemOf('l1', undefined, 'warning', 'config.reference.missing', { args: { type: 'tag', id: 't9' } }),
          problemOf('l2', '/name', 'error', 'common.value.required'),
        ],
      }),
    });
    const name = await nameInput();
    expect((await screen.findByTestId('field-error-kind')).textContent).toBe('This value is not allowed.');
    await user.clear(name);
    await user.type(name, 'A');
    // The client says "at least 2 characters"; the server's problem on /name wins.
    expect(screen.getByTestId('field-error-name').textContent).toBe('This value is already used.');
    // Problems without a field are listed above the form; other objects' problems are not shown.
    const unplaced = screen.getByTestId('field-problems');
    expect(plain(unplaced.textContent)).toContain('This refers to tag t9');
    expect(within(unplaced).getAllByRole('listitem')).toHaveLength(1);
  });

  it('UIF-U-028 secret fields are write-only: shown as set, sent as $secret when replaced', async () => {
    const user = userEvent.setup();
    const bodies: unknown[] = [];
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      live: { l1: { content: { name: 'Lobby', password: { $secretRef: 'sec-1' } }, version: 3 } },
      routes: {
        'PATCH /api/v1/locations/{id}': ({ body }) => {
          bodies.push(body);
          return {};
        },
      },
    });
    const name = await nameInput();
    const details = screen.getByTestId('editor-group-details');
    expect(within(details).getByText('•••• (set)')).toBeTruthy();
    expect(details.textContent).not.toContain('sec-1');

    await user.type(name, ' A');
    await user.click(save());
    await waitFor(() => expect(bodies).toHaveLength(1));
    // An untouched secret keeps its reference.
    expect(bodies[0]).toEqual({ name: 'Lobby A', password: { $secretRef: 'sec-1' } });

    await user.click(within(details).getByRole('button', { name: 'Replace secret' }));
    await user.type(within(details).getByLabelText(/Password/), 'hunter2');
    await user.click(save());
    await waitFor(() => expect(bodies).toHaveLength(2));
    expect(bodies[1]).toEqual({ name: 'Lobby A', password: { $secret: 'hunter2' } });
  });
});

describe('validation panel', () => {
  const problems = [
    problemOf('l1', '/name', 'error'),
    problemOf('l1', '/kind', 'warning', 'common.value.not_allowed', {
      fixes: [
        {
          code: 'config.fix.set_default',
          args: { field: 'kind' },
          patch: [{ op: 'replace', path: '/kind', value: 'room' }],
        },
      ],
    }),
    problemOf('l2', '/name', 'error', 'common.value.duplicate'),
    problemOf(undefined, undefined, 'warning', 'config.reference.missing', { args: { type: 'tag', id: 't9' } }),
  ];
  const draft = draftOf({ entries: [entry('l1'), entry('l2')], problems });

  it('UIF-U-025 groups problems by object and filters errors and warnings', async () => {
    const user = userEvent.setup();
    await renderConfig({ initialEntries: ['/config'], draft });
    await user.click(within(await screen.findByTestId('draft-bar')).getByTestId('draft-errors'));
    const panel = await screen.findByTestId('validation-panel');
    const groups = within(panel).getAllByTestId('problem-group');
    expect(groups.map((group) => group.getAttribute('aria-label'))).toEqual([
      'Locations · l1',
      'Locations · l2',
      'Draft',
    ]);
    expect(within(panel).getAllByTestId('problem-item')).toHaveLength(4);

    await user.click(within(panel).getByRole('radio', { name: 'Errors' }));
    expect(
      within(panel)
        .getAllByTestId('problem-item')
        .map((item) => item.getAttribute('data-severity')),
    ).toEqual(['error', 'error']);
    await user.click(within(panel).getByRole('radio', { name: 'Warnings' }));
    expect(within(panel).getAllByTestId('problem-item')).toHaveLength(2);
    expect(within(panel).getAllByTestId('problem-group')).toHaveLength(2);
  });

  it('UIF-U-026 clicking a problem opens the object editor and focuses the field', async () => {
    const user = userEvent.setup();
    await renderConfig({ initialEntries: ['/config'], draft });
    await user.click(within(await screen.findByTestId('draft-bar')).getByTestId('draft-errors'));
    const panel = await screen.findByTestId('validation-panel');
    const first = within(panel).getAllByTestId('problem-group')[0] as HTMLElement;
    await user.click(within(first).getByRole('button', { name: 'This field is required.' }));
    await editor();
    await waitFor(() => expect(document.activeElement?.id).toBe('field-name'));
  });

  it('UIF-U-027 a fix button applies its JSON patch to the entry', async () => {
    const user = userEvent.setup();
    const puts: unknown[] = [];
    await renderConfig({
      initialEntries: ['/config'],
      draft,
      routes: {
        'GET /api/v1/drafts/{id}/entries/{entryId}': () => ({
          ...entry('l1'),
          content: { name: 'Lobby', kind: 'zone' },
        }),
        'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
          puts.push(body);
          return {
            draft: draftOf({ entries: draft.entries, problems: problems.slice(0, 1), version: 5 }),
            entry: null,
            problems: [],
          };
        },
      },
    });
    await user.click(within(await screen.findByTestId('draft-bar')).getByTestId('draft-warnings'));
    const panel = await screen.findByTestId('validation-panel');
    await user.click(within(panel).getByRole('button', { name: /Set .*kind.* to its default value\./ }));
    await waitFor(() =>
      expect(puts).toEqual([
        {
          ref: { type: locationType, id: 'l1' },
          operation: 'update',
          baseVersion: 3,
          content: { name: 'Lobby', kind: 'room' },
        },
      ]),
    );
    await waitFor(() => expect(within(panel).getAllByTestId('problem-item')).toHaveLength(1));
  });
});

describe('layout and accessibility', () => {
  const physical = /\b(text-left|text-right|ml-\S+|mr-\S+|pl-\S+|pr-\S+|left-\S+|right-\S+|float-left|float-right)\b/;

  it('UIF-U-029 RTL layout of the configuration shell, diff view and forms', async () => {
    const user = userEvent.setup();
    const draft = draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/name')] });
    await renderConfig({
      culture: 'ar',
      initialEntries: ['/config/drafts/d1'],
      draft,
      routes: {
        'GET /api/v1/drafts/{id}/diff': () => ({
          items: [
            {
              entryId: 'e-l1',
              ref: { type: locationType, id: 'l1' },
              operation: 'update',
              baseVersion: 3,
              liveVersion: 3,
              changedMeanwhile: false,
              changes: [{ path: '/name', before: 'Lobby', after: 'Main lobby' }],
            },
          ],
        }),
      },
    });
    const shell = await screen.findByTestId('app-shell');
    expect(shell.getAttribute('dir')).toBe('rtl');
    const diff = await screen.findByTestId('diff-view');
    await within(diff).findByTestId('field-diff');
    // Values stay left-to-right inside the right-to-left page.
    expect(within(diff).getByText('"Main lobby"').getAttribute('dir')).toBe('ltr');
    for (const part of [screen.getByTestId('config-navigator'), screen.getByTestId('draft-bar'), diff]) {
      expect(part.innerHTML).not.toMatch(physical);
      expectNoUntranslatedText(part);
    }
    await user.click(within(screen.getByTestId('draft-bar')).getByTestId('draft-errors'));
    expect(screen.getByTestId('validation-panel').innerHTML).not.toMatch(physical);

    const item = within(screen.getByTestId('validation-panel')).getAllByTestId('problem-item')[0] as HTMLElement;
    await user.click(item.querySelector('button') as HTMLElement);
    const form = await editor();
    await screen.findByDisplayValue('Lobby');
    expect(form.innerHTML).not.toMatch(physical);
    expectNoUntranslatedText(form);
  });

  it('UIF-U-030 keyboard accessibility (axe) of the shell, draft bar and publish dialog', async () => {
    const user = userEvent.setup();
    await renderConfig({
      initialEntries: ['/config/locations/l1'],
      draft: draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/kind', 'warning')] }),
    });
    await nameInput();
    const check = async (target: Element) => {
      const results = await axe.run(target, { rules: { 'color-contrast': { enabled: false } } });
      return results.violations
        .filter((v) => v.impact === 'serious' || v.impact === 'critical')
        .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
    };
    expect(await check(screen.getByTestId('app-shell'))).toEqual([]);
    expect(await check(screen.getByTestId('draft-bar'))).toEqual([]);

    // The draft bar works from the keyboard: tab to Publish… and press Enter.
    const publish = within(screen.getByTestId('draft-bar')).getByRole('button', { name: 'Publish…' });
    publish.focus();
    await user.keyboard('{Enter}');
    const dialog = await screen.findByTestId('publish-dialog');
    // Focus moved into the dialog; Escape closes it.
    expect(dialog.contains(document.activeElement)).toBe(true);
    expect(await check(dialog)).toEqual([]);
    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByTestId('publish-dialog')).toBeNull());
  });
});
