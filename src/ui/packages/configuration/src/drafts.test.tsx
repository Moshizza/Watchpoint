import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { describe, expect, it, vi } from 'vitest';
import {
  draftOf,
  editPermissions,
  entry,
  locationType,
  name,
  problemOf,
  renderConfig,
  summaryOf,
} from './test-support/fixtures.tsx';

const bar = () => screen.findByTestId('draft-bar');
const ok = (body: unknown = {}) => body as object;
/** Text without the bidi isolation marks around interpolated arguments. */
const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');

describe('the draft bar', () => {
  it('UIF-U-210 stays in sight under a page that is longer than the window', async () => {
    await renderConfig({ initialEntries: ['/config/locations/l1'], draft: draftOf() });
    await screen.findByTestId('draft-bar');
    const footer = screen.getByTestId('config-footer');
    // What scrolls is the page alone. The bar stands under it in a column as high as the area, and gives none of its height away.
    const page = screen.getByTestId('page');
    expect(page.contains(await screen.findByTestId('object-editor'))).toBe(true);
    expect(page.className.split(' ')).toEqual(expect.arrayContaining(['flex-1', 'overflow-y-auto']));
    expect(page.nextElementSibling).toBe(footer);
    expect(footer.className.split(' ')).toContain('shrink-0');
    expect(footer.parentElement?.className.split(' ')).toContain('h-full');
  });
});

describe('drafts', () => {
  it('UIF-U-005 DraftPicker creates and selects drafts, remembered per user', async () => {
    const user = userEvent.setup();
    const created = draftOf({ id: 'd7', name: name('Night shift') });
    const h = await renderConfig({
      initialEntries: ['/config'],
      storage: { 'config.activeDraft.user-2': 'other' },
      routes: {
        'POST /api/v1/drafts': ({ body }) => {
          expect(body).toEqual({ name: 'Night shift' });
          h.setDraft(created);
          return created;
        },
      },
    });
    const picker = await screen.findByTestId('draft-picker');
    expect(within(picker).getByRole('combobox')).toHaveProperty('value', '');
    await user.click(within(picker).getByRole('button', { name: 'New draft…' }));
    await user.type(within(picker).getByRole('textbox', { name: 'Draft name' }), 'Night shift');
    await user.click(within(picker).getByRole('button', { name: 'Create' }));

    expect(within(await bar()).getByText('Night shift')).toBeTruthy();
    expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d7');
    // Another user's choice is untouched.
    expect(h.storage.data.get('config.activeDraft.user-2')).toBe('other');

    // Back to quick edit: the choice is remembered too.
    await user.selectOptions(within(picker).getByRole('combobox'), '');
    await waitFor(() => expect(screen.queryByTestId('draft-bar')).toBeNull());
    expect(h.storage.data.get('config.activeDraft.user-1')).toBe('');
  });

  it('UIF-U-005 the remembered draft is active again after a restart', async () => {
    await renderConfig({ initialEntries: ['/config'], draft: draftOf() });
    expect(within(await bar()).getByText('Lobby rework')).toBeTruthy();
    expect((within(screen.getByTestId('draft-picker')).getByRole('combobox') as HTMLSelectElement).value).toBe('d1');
  });

  it('UIF-U-010 draft dots for changed objects, strike-through for deleted ones', async () => {
    await renderConfig({
      initialEntries: ['/config/marks'],
      draft: draftOf({ entries: [entry('l1', 'update'), entry('l2', 'delete')] }),
    });
    await bar();
    const changed = await screen.findByTestId('mark-l1');
    await waitFor(() => expect(within(changed).getByTestId('draft-dot')).toBeTruthy());
    expect(within(changed).getByRole('img', { name: 'Changed in the draft' })).toBeTruthy();
    const deleted = screen.getByTestId('mark-l2');
    expect(deleted.querySelector('s')?.textContent).toBe('Location l2');
    const untouched = screen.getByTestId('mark-l3');
    expect(within(untouched).queryByTestId('draft-dot')).toBeNull();
    expect(untouched.querySelector('s')).toBeNull();
  });

  it('UIF-U-247 the draft bar has the sign of errors and warnings only when there are some', async () => {
    await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/name')] }),
    });
    const shown = within(await bar());
    expect(shown.getByTestId('draft-errors').querySelector('svg')).not.toBeNull();
    expect(shown.getByTestId('draft-warnings').textContent).toBe('0 warnings');
    expect(shown.getByTestId('draft-warnings').querySelector('svg')).toBeNull();
  });

  it('UIF-U-011 draft bar counts follow the drafts live topic', async () => {
    const draft = draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/name')] });
    const h = await renderConfig({ initialEntries: ['/config'], draft });
    const shown = await bar();
    expect(within(shown).getByTestId('draft-entries').textContent).toBe('1 change');
    expect(within(shown).getByTestId('draft-errors').textContent).toBe('1 error');
    await waitFor(() => expect(h.live.subscriptions.get('drafts')?.filter).toEqual({ ids: ['d1'] }));

    // A collaborator added entries; validation found more problems.
    act(() => {
      h.live.emitDelta('drafts', { ...summaryOf(draft), version: 9, entryCount: 5, errors: 2, warnings: 1 }, 2);
    });
    await waitFor(() => expect(within(shown).getByTestId('draft-entries').textContent).toBe('5 changes'));
    expect(within(shown).getByTestId('draft-errors').textContent).toBe('2 errors');
    expect(within(shown).getByTestId('draft-warnings').textContent).toBe('1 warning');

    // Published by a collaborator: back to quick edit.
    act(() => {
      h.live.emitDelta('drafts', { ...summaryOf(draft), version: 10, status: 'published' }, 3);
    });
    await waitFor(() => expect(screen.queryByTestId('draft-bar')).toBeNull());
  });

  it('UIF-U-238 whoever publishes sees the name and the look of the site at once', async () => {
    const draft = draftOf();
    const info = vi.fn(() => ({ siteName: 'HQ' }));
    const h = await renderConfig({
      initialEntries: ['/config'],
      draft,
      routes: { 'GET /api/v1/system/info': info },
    });
    await bar();
    await waitFor(() => expect(h.live.subscriptions.get('drafts')?.filter).toEqual({ ids: ['d1'] }));
    await waitFor(() => expect(info).toHaveBeenCalled());
    const before = info.mock.calls.length;
    act(() => {
      h.live.emitDelta('drafts', { ...summaryOf(draft), version: 9 }, 2);
    });
    expect(info).toHaveBeenCalledTimes(before);
    act(() => {
      h.live.emitDelta('drafts', { ...summaryOf(draft), version: 10, status: 'published' }, 3);
    });
    await waitFor(() => expect(info).toHaveBeenCalledTimes(before + 1));
  });

  it('UIF-U-238 also when the answer to the publish comes before the live message', async () => {
    const user = userEvent.setup();
    const info = vi.fn(() => ({ siteName: 'HQ' }));
    await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')] }),
      routes: {
        'GET /api/v1/system/info': info,
        'POST /api/v1/drafts/{id}/publish': () => ({ status: 'published', version: 7 }),
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    const dialog = await screen.findByTestId('publish-dialog');
    const publish = within(dialog).getByRole<HTMLButtonElement>('button', { name: 'Publish' });
    await waitFor(() => expect(publish.disabled).toBe(false));
    const before = info.mock.calls.length;
    await user.click(publish);
    await screen.findByTestId('publish-result');
    await waitFor(() => expect(info).toHaveBeenCalledTimes(before + 1));
  });

  it('UIF-U-241 the comparison of a draft names the look of the site as its page does', async () => {
    const user = userEvent.setup();
    const look = (id: string, before: unknown, after: unknown) => ({
      entryId: id,
      ref: { type: 'registry.site', id },
      operation: 'update',
      baseVersion: 1,
      liveVersion: 1,
      changedMeanwhile: false,
      changes: [{ path: '/appearance/skin', before, after }],
    });
    await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('s1')] }),
      routes: {
        'GET /api/v1/drafts/{id}/diff': () => ({
          items: [look('s1', null, 'ocean'), look('s2', 'beacon', 'of-another-version')],
        }),
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Diff' }));
    const tables = await within(await screen.findByTestId('diff-view')).findAllByTestId('field-diff');
    const cells = tables.flatMap((table) =>
      within(table)
        .getAllByRole('cell')
        .map((cell) => cell.textContent),
    );
    expect(cells).toEqual(['Dawn', 'Ocean', 'Beacon', '"of-another-version"']);
  });

  it('UIF-U-012 diff view groups by type, shows field diffs and reverts an entry', async () => {
    const user = userEvent.setup();
    const draft = draftOf({
      entries: [entry('l1'), { ...entry('t1', 'create'), ref: { type: 'registry.tag', id: 't1' } }],
    });
    const reverted: { ifMatch: string | null }[] = [];
    const h = await renderConfig({
      initialEntries: ['/config'],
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
            {
              entryId: 'e-t1',
              ref: { type: 'registry.tag', id: 't1' },
              operation: 'create',
              baseVersion: null,
              liveVersion: null,
              changedMeanwhile: false,
              changes: [{ path: '/name', after: 'Fire' }],
            },
          ],
        }),
        'DELETE /api/v1/drafts/{id}/entries/{entryId}': ({ request, params }) => {
          expect(params['entryId']).toBe('e-l1');
          reverted.push({ ifMatch: request.headers.get('If-Match') });
          return draftOf({ entries: draft.entries.slice(1), version: 5 });
        },
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Diff' }));
    const view = await screen.findByTestId('diff-view');
    const groups = await within(view).findAllByTestId('diff-group');
    expect(groups.map((group) => within(group).getByRole('heading').textContent)).toEqual(['Locations', 'Tag']);
    const first = within(groups[0] as HTMLElement);
    expect(first.getByText('Update')).toBeTruthy();
    const diff = first.getByTestId('field-diff');
    expect(within(diff).getByText('Name')).toBeTruthy();
    expect(within(diff).getByText('"Lobby"')).toBeTruthy();
    expect(within(diff).getByText('"Main lobby"')).toBeTruthy();
    expect(within(groups[1] as HTMLElement).getByText('Create')).toBeTruthy();

    await user.click(first.getByRole('button', { name: 'Revert' }));
    await waitFor(() => expect(reverted).toEqual([{ ifMatch: '"4"' }]));
    await waitFor(() =>
      expect(within(screen.getByTestId('draft-bar')).getByTestId('draft-entries').textContent).toBe('1 change'),
    );
    expect(h.server.requests.some((r) => r.method === 'DELETE')).toBe(true);
  });

  it('UIF-U-013 and UIF-U-018 "changed meanwhile" opens the conflict resolver; per-field choices rebase the entry', async () => {
    const user = userEvent.setup();
    const draft = draftOf({ entries: [entry('l1')] });
    const rebased = draftOf({ entries: [{ ...entry('l1'), baseVersion: 5 }], version: 5 });
    const posts: { body: unknown; ifMatch: string | null }[] = [];
    await renderConfig({
      initialEntries: [`/config/drafts/d1`],
      draft,
      routes: {
        'GET /api/v1/drafts/{id}/diff': () => ({
          items: [
            {
              entryId: 'e-l1',
              ref: { type: locationType, id: 'l1' },
              operation: 'update',
              baseVersion: 3,
              liveVersion: 5,
              changedMeanwhile: true,
              changes: [{ path: '/name', before: 'Theirs', after: 'Mine' }],
            },
          ],
        }),
        'POST /api/v1/drafts/{id}/entries/{entryId}/rebase': ({ body, request }) => {
          posts.push({ body, ifMatch: request.headers.get('If-Match') });
          const resolved = (body as { resolved?: unknown }).resolved;
          return resolved === undefined
            ? {
                merged: { name: 'Mine', kind: 'zone', capacity: 4 },
                conflicts: ['/name', '/capacity'],
                liveVersion: null,
                draft,
                base: { name: 'Lobby', kind: 'room', capacity: 2 },
                live: { name: 'Theirs', kind: 'zone', capacity: 3 },
                mine: { name: 'Mine', kind: 'room', capacity: 4 },
              }
            : { merged: resolved, conflicts: ['/name', '/capacity'], liveVersion: 5, draft: rebased };
        },
      },
    });
    const marker = await screen.findByTestId('changed-meanwhile');
    await user.click(marker);
    const resolver = await screen.findByTestId('conflict-resolver');
    const rows = await within(resolver).findAllByTestId('conflict-row');
    expect(rows.map((row) => row.getAttribute('data-path'))).toEqual(['/name', '/capacity']);
    // Base, live and mine side by side.
    expect(within(rows[0] as HTMLElement).getByText('"Lobby"')).toBeTruthy();
    expect(within(rows[0] as HTMLElement).getByText('"Theirs"')).toBeTruthy();
    expect(within(rows[0] as HTMLElement).getByText('"Mine"')).toBeTruthy();

    await user.click(within(resolver).getByRole('radio', { name: /Keep live for .Name/ }));
    await user.click(within(resolver).getByRole('radio', { name: /Edit .\/capacity/ }));
    const value = within(resolver).getByRole('textbox', { name: /Value of .\/capacity/ });
    await user.clear(value);
    await user.type(value, '7');
    await user.click(within(resolver).getByRole('button', { name: 'Apply' }));

    await waitFor(() => expect(posts).toHaveLength(2));
    expect(posts[0]).toEqual({ body: {}, ifMatch: '"4"' });
    expect(posts[1]).toEqual({ body: { resolved: { name: 'Theirs', kind: 'zone', capacity: 7 } }, ifMatch: '"4"' });
    await waitFor(() => expect(screen.queryByTestId('conflict-resolver')).toBeNull());
  });

  it('UIF-U-014 publish dialog: blocked by errors, warnings to acknowledge, comment required by the site', async () => {
    const user = userEvent.setup();
    const blocked = draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/name')] });
    const h = await renderConfig({ initialEntries: ['/config'], draft: blocked });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    let dialog = await screen.findByTestId('publish-dialog');
    expect(within(dialog).getByTestId('publish-errors').textContent).toContain('This field is required.');
    expect(within(dialog).getByRole('button', { name: 'Publish' })).toHaveProperty('disabled', true);
    h.unmount();

    const warned = draftOf({ entries: [entry('l1')], problems: [problemOf('l1', '/kind', 'warning')] });
    await renderConfig({
      initialEntries: ['/config'],
      draft: warned,
      routes: {
        'GET /api/v1/config/settings': () => ({ publishCommentRequired: true, approvalRequiredFor: [locationType] }),
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    dialog = await screen.findByTestId('publish-dialog');
    await waitFor(() =>
      expect(plain(within(dialog).getByTestId('publish-approval').textContent)).toBe(
        'Approval required for: Locations',
      ),
    );
    const publish = within(dialog).getByRole('button', { name: 'Publish' });
    expect(publish).toHaveProperty('disabled', true);
    await user.click(within(dialog).getByRole('checkbox', { name: 'I have read the warning' }));
    // The comment is still required.
    expect(publish).toHaveProperty('disabled', true);
    await user.type(within(dialog).getByRole('textbox', { name: /Comment/ }), 'Lobby kinds');
    expect(publish).toHaveProperty('disabled', false);
  });

  it.each([
    ['en', 'Publish…', 'Your licence allows 50 device units; these changes would use 82.6.'],
    ['fr', 'Publier…', 'Votre licence autorise 50 unités d’équipement ; ces modifications en utiliseraient 82,6.'],
    ['ar', 'نشر…', 'يسمح ترخيصك بـ 50 وحدة أجهزة؛ ستستخدم هذه التغييرات 82.6.'],
  ] as const)('UIF-U-180 a draft over the licence says so in words (%s)', async (culture, publish, words) => {
    const problem = {
      ...problemOf('l1', '/name'),
      code: 'config.licence.quota_exceeded',
      args: { allowed: 50, projected: 82.6, unit: 'deviceUnits' },
    };
    await renderConfig({
      initialEntries: ['/config'],
      culture,
      draft: draftOf({ entries: [entry('l1')], problems: [problem] }),
    });
    await userEvent.setup().click(within(await bar()).getByRole('button', { name: publish }));
    const dialog = await screen.findByTestId('publish-dialog');
    expect(plain(within(dialog).getByTestId('publish-errors').textContent)).toContain(words);
  });

  it('UIF-U-015 scheduling publishes at the date-time entered in the user time zone', async () => {
    const user = userEvent.setup();
    const bodies: unknown[] = [];
    await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')] }),
      timeZone: 'Asia/Tokyo',
      routes: {
        'POST /api/v1/drafts/{id}/publish': ({ body }) => {
          bodies.push(body);
          return new Response(JSON.stringify({ status: 'scheduled', version: null }), {
            status: 202,
            headers: { 'Content-Type': 'application/json' },
          });
        },
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    const dialog = await screen.findByTestId('publish-dialog');
    await user.click(within(dialog).getByRole('radio', { name: 'Schedule at' }));
    expect(within(dialog).getByTestId('datetime-zone-label').textContent).toContain('Asia/Tokyo');
    fireEvent.change(within(dialog).getByTestId('datetime-native-input'), { target: { value: '2027-03-01T09:30' } });
    await user.click(within(dialog).getByRole('button', { name: 'Schedule' }));
    await waitFor(() => expect(bodies).toEqual([{ publishAt: '2027-03-01T00:30:00.000Z' }]));
    expect((await within(dialog).findByTestId('publish-result')).textContent).toBe('Publication scheduled.');
  });

  it('UIF-U-154 a publish that others were faster than takes their changes over, object by object, and comes back to the form', async () => {
    const user = userEvent.setup();
    const versions = { l1: 3, l2: 3 };
    let version = 4;
    const current = () =>
      draftOf({
        entries: (['l1', 'l2'] as const).map((id) => ({ ...entry(id), baseVersion: versions[id] })),
        version,
      });
    const published: { body: unknown; ifMatch: string | null }[] = [];
    await renderConfig({
      initialEntries: ['/config'],
      draft: current(),
      routes: {
        'POST /api/v1/drafts/{id}/publish': ({ body, request }) => {
          published.push({ body, ifMatch: request.headers.get('If-Match') });
          return versions.l1 === 3 || versions.l2 === 3
            ? problem(409, 'config.publish.conflict')
            : { status: 'published', version: 12 };
        },
        'GET /api/v1/drafts/{id}/diff': () => ({
          items: (['l1', 'l2', 'l3'] as const).map((id) => ({
            entryId: `e-${id}`,
            ref: { type: locationType, id },
            operation: 'update',
            baseVersion: 3,
            liveVersion: 5,
            changedMeanwhile: id !== 'l3',
            changes: [],
          })),
        }),
        'POST /api/v1/drafts/{id}/entries/{entryId}/rebase': ({ params, body }) => {
          const id = params['entryId'] === 'e-l1' ? 'l1' : 'l2';
          const live = { name: 'Theirs' };
          if (id === 'l2' && (body as { resolved?: unknown }).resolved === undefined) {
            const mine = { name: 'Mine' };
            return { merged: mine, conflicts: ['/name'], liveVersion: null, draft: current(), base: {}, live, mine };
          }
          versions[id] = 5;
          version += 1;
          return { merged: live, conflicts: [], liveVersion: 5, draft: current() };
        },
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    await user.type(within(await screen.findByTestId('publish-dialog')).getByRole('textbox'), 'Night plan');
    await user.click(screen.getByRole('button', { name: 'Publish' }));

    await user.click(await screen.findByRole('button', { name: 'Take over the other changes' }));
    // The first object merges by itself, the second asks.
    await user.click(await screen.findByRole('radio', { name: /Keep live for/ }));
    await user.click(screen.getByRole('button', { name: 'Apply' }));

    const form = await screen.findByTestId('publish-dialog');
    expect(within(form).getByRole('textbox')).toHaveProperty('value', 'Night plan');
    await user.click(within(form).getByRole('button', { name: 'Publish' }));
    expect(plain((await screen.findByTestId('publish-result')).textContent)).toBe('Published as version 12');
    expect(published).toEqual([
      { body: { comment: 'Night plan' }, ifMatch: '"4"' },
      { body: { comment: 'Night plan' }, ifMatch: '"6"' },
    ]);
  });

  it('UIF-U-158 nothing left to take over, because somebody undid it: back to the form', async () => {
    const user = userEvent.setup();
    let first = true;
    await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')] }),
      routes: {
        'POST /api/v1/drafts/{id}/publish': () => {
          const conflict = first;
          first = false;
          return conflict ? problem(409, 'config.publish.conflict') : { status: 'published', version: 12 };
        },
        'GET /api/v1/drafts/{id}/diff': () => ({ items: [] }),
      },
    });
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    await user.type(within(await screen.findByTestId('publish-dialog')).getByRole('textbox'), 'Night plan');
    await user.click(screen.getByRole('button', { name: 'Publish' }));
    await user.click(await screen.findByRole('button', { name: 'Take over the other changes' }));

    const publish = await screen.findByRole('button', { name: 'Publish' });
    expect(screen.getByDisplayValue('Night plan')).toBeTruthy();
    await user.click(publish);
    expect(plain((await screen.findByTestId('publish-result')).textContent)).toBe('Published as version 12');
  });

  it('UIF-U-129 a publish that asks for a proof: confirm, wrong password, cancel; the form stays', async () => {
    const user = userEvent.setup();
    const published: unknown[] = [];
    const h = await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')] }),
      timeZone: 'Asia/Tokyo',
      routes: {
        'POST /api/v1/auth/step-up': ({ body }) =>
          (body as { password: string }).password === 'right'
            ? { stepUpToken: 'proof-1', expiresAt: '2026-12-24T20:00:00Z' }
            : problem(403, 'identity.stepup.invalid'),
        'POST /api/v1/drafts/{id}/publish': ({ body }) => {
          published.push(body);
          if ((body as { stepUpToken?: string }).stepUpToken === undefined) {
            return problem(403, 'identity.stepup.required');
          }
          // The first proof is no longer good when it arrives.
          return published.length < 4
            ? problem(403, 'identity.stepup.invalid')
            : new Response(JSON.stringify({ status: 'scheduled', version: null }), {
                status: 202,
                headers: { 'Content-Type': 'application/json' },
              });
        },
      },
    });
    const dialog = () => screen.findByTestId('publish-dialog');
    const press = async (label: string) => {
      const button = within(await dialog()).getByRole('button', { name: label });
      await waitFor(() => expect(button).toHaveProperty('disabled', false));
      await user.click(button);
    };
    const typed = async () => {
      const form = await dialog();
      expect(within(form).getByRole('textbox')).toHaveProperty('value', 'Night plan');
      expect(within(form).getByRole('radio', { name: 'Schedule at' })).toHaveProperty('checked', true);
      expect(within(form).getByTestId('datetime-native-input')).toHaveProperty('value', '2027-03-01T09:30');
    };
    const confirm = async (password: string) => {
      await user.type(await screen.findByTestId('step-up-secret'), password);
      await user.click(screen.getByRole('button', { name: 'Verify' }));
    };
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    await user.type(within(await dialog()).getByRole('textbox'), 'Night plan');
    await user.click(within(await dialog()).getByRole('radio', { name: 'Schedule at' }));
    fireEvent.change(within(await dialog()).getByTestId('datetime-native-input'), {
      target: { value: '2027-03-01T09:30' },
    });

    // Cancelled: back to the form.
    await press('Schedule');
    expect(await screen.findByText('Publishing this draft requires you to sign in again.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    await typed();

    // A wrong password keeps asking; a proof the publish refuses goes back to the form and says so.
    await press('Schedule');
    await confirm('wrong');
    expect((await screen.findByTestId('step-up-error')).textContent).toBe('The confirmation failed; try again.');
    await user.clear(screen.getByTestId('step-up-secret'));
    await confirm('right');
    expect((await dialog()).textContent).toContain('The confirmation failed; try again.');
    await typed();
    expect(published).toHaveLength(3);

    published.push('the next proof is accepted');
    await press('Schedule');
    await confirm('right');
    expect((await screen.findByTestId('publish-result')).textContent).toBe('Publication scheduled.');
    expect(published.at(-1)).toEqual({
      comment: 'Night plan',
      publishAt: '2027-03-01T00:30:00.000Z',
      stepUpToken: 'proof-1',
    });
    // The password goes to the step-up only, and the draft stays the active one.
    expect(JSON.stringify(published)).not.toContain('right');
    expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d1');
  });

  it('UIF-U-016 publish results: version link, awaiting approval, failure with problems', async () => {
    const user = userEvent.setup();
    const answers = [
      () => ({ status: 'published', version: 7 }),
      () =>
        new Response(JSON.stringify({ status: 'awaitingApproval', version: null }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        }),
      () => problem(422, 'config.publish.invalid', { args: { errors: 1 } }),
    ];
    for (const [index, answer] of answers.entries()) {
      const failing = draftOf({ entries: [entry('l1')] });
      const h = await renderConfig({
        initialEntries: ['/config'],
        draft: failing,
        routes: {
          'POST /api/v1/drafts/{id}/publish': () => {
            if (index === 2) {
              // The failed publish put the draft back open with the problems.
              h.setDraft(
                draftOf({
                  entries: [entry('l1')],
                  problems: [
                    problemOf('l1', undefined, 'error', 'config.reference.missing', {
                      args: { type: 'tag', id: 't9' },
                    }),
                  ],
                  version: 6,
                }),
              );
            }
            return ok(answer());
          },
        },
      });
      await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
      const dialog = await screen.findByTestId('publish-dialog');
      await waitFor(() =>
        expect(within(dialog).getByRole('button', { name: 'Publish' })).toHaveProperty('disabled', false),
      );
      await user.click(within(dialog).getByRole('button', { name: 'Publish' }));
      const result = await within(dialog).findByTestId('publish-result');
      if (index === 0) {
        const link = within(result).getByRole('link', { name: 'Published as version 7' });
        expect(link.getAttribute('href')).toBe('/config/versions/7');
        // Published: no active draft any more.
        await waitFor(() => expect(screen.queryByTestId('draft-bar')).toBeNull());
      } else if (index === 1) {
        expect(result.textContent).toBe('Sent for approval.');
      } else {
        expect(result.textContent).toContain('Publishing failed.');
        expect(result.textContent).toContain('The draft has 1 errors and cannot be published.');
        await waitFor(() => expect(plain(result.textContent)).toContain('This refers to tag t9'));
      }
      h.unmount();
    }
  });

  it.each([
    ['config.publish.unconfirmed', false, 'the draft is either published or open again'],
    ['config.publish.database_lost', true, ''],
  ] as const)(
    'UIF-U-229 a publish without an answer of the database (%s) is called failed only when it is',
    async (code, failed, words) => {
      const user = userEvent.setup();
      await renderConfig({
        initialEntries: ['/config'],
        draft: draftOf({ entries: [entry('l1')] }),
        routes: { 'POST /api/v1/drafts/{id}/publish': () => problem(503, code) },
      });
      await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
      const dialog = await screen.findByTestId('publish-dialog');
      await waitFor(() =>
        expect(within(dialog).getByRole('button', { name: 'Publish' })).toHaveProperty('disabled', false),
      );
      await user.click(within(dialog).getByRole('button', { name: 'Publish' }));
      const result = await within(dialog).findByTestId('publish-result');
      expect(result.textContent.includes('Publishing failed.')).toBe(failed);
      expect(result.textContent).toContain(words);
    },
  );

  it('UIF-U-122 what uses an object that cannot go is listed, with how many more there are', async () => {
    const user = userEvent.setup();
    const args = {
      calendar: 'night',
      count: 4,
      references: [
        { kind: 'alarms.rule', id: 'r1', name: 'Forced door' },
        { kind: 'rights.grants', id: 'u1', name: 'Ann' },
      ],
      more: 2,
    };
    const inUse = problemOf('l1', undefined, 'error', 'scheduling.calendar.in_use', { args });
    const h = await renderConfig({
      initialEntries: ['/config'],
      draft: draftOf({ entries: [entry('l1')] }),
      routes: {
        'POST /api/v1/drafts/{id}/publish': () => {
          h.setDraft(draftOf({ entries: [entry('l1')], problems: [inUse], version: 6 }));
          return problem(409, 'scheduling.calendar.in_use', {
            args: { calendar: 'night', count: 4 },
            problems: [inUse],
          });
        },
      },
    });
    const expectUsers = (list: HTMLElement) => {
      expect(
        within(list)
          .getAllByRole('listitem')
          .map((item) => plain(item.textContent)),
      ).toEqual(['Alarm rule Forced door', 'Rights of Ann', 'And 2 more that you are not shown']);
      expect(within(list).getByRole('link', { name: 'Forced door' }).getAttribute('href')).toBe(
        '/config/alarm-rules/r1',
      );
    };

    // Someone started to use the calendar after the last validation: the refused publish says who.
    await user.click(within(await bar()).getByRole('button', { name: 'Publish…' }));
    const dialog = await screen.findByTestId('publish-dialog');
    await waitFor(() =>
      expect(within(dialog).getByRole('button', { name: 'Publish' })).toHaveProperty('disabled', false),
    );
    await user.click(within(dialog).getByRole('button', { name: 'Publish' }));
    const result = await within(dialog).findByTestId('publish-result');
    expect(plain(result.textContent)).toContain(
      'Calendar night is still used by 4 objects and can be neither deleted nor renamed.',
    );
    expectUsers(within(result).getByTestId('object-users'));
    await user.click(within(dialog).getAllByRole('button', { name: 'Close' }).at(-1) as HTMLElement);

    // The draft is open again, with the problem and the same list.
    await user.click(await within(await bar()).findByRole('button', { name: /1 error/i }));
    expectUsers(within(await screen.findByTestId('validation-panel')).getByTestId('object-users'));
  });

  it('UIF-U-017 approval panel approves and rejects; own requests cannot be approved', async () => {
    const user = userEvent.setup();
    const theirs = draftOf({
      id: 'd2',
      name: name('Bob changes'),
      owner: 'user-2',
      status: 'awaitingApproval',
      entries: [entry('l1')],
      approval: { requestedBy: 'user-2', requestedAt: '2026-12-17T10:00:00Z' },
    });
    const mine = draftOf({
      id: 'd3',
      name: name('My changes'),
      status: 'awaitingApproval',
      approval: { requestedBy: 'user-1', requestedAt: '2026-12-17T10:00:00Z' },
    });
    const calls: string[] = [];
    await renderConfig({
      permissions: [...editPermissions, 'config.approve'],
      initialEntries: ['/config/drafts'],
      routes: {
        'GET /api/v1/drafts': ({ url }) => ({
          items: url.searchParams.get('mine') === 'true' ? [] : [summaryOf(theirs), summaryOf(mine)],
        }),
        'GET /api/v1/drafts/{id}': ({ params }) => (params['id'] === 'd2' ? theirs : mine),
        'GET /api/v1/drafts/{id}/diff': ({ params }) => ({ items: [], hiddenEntries: params['id'] === 'd2' ? 2 : 0 }),
        'POST /api/v1/drafts/{id}/approve': ({ params }) => {
          calls.push(`approve ${params['id'] ?? ''}`);
          return { status: 'published', version: 8 };
        },
        'POST /api/v1/drafts/{id}/reject': ({ params, body }) => {
          calls.push(`reject ${params['id'] ?? ''} ${(body as { reason: string }).reason}`);
          return new Response(null, { status: 204 });
        },
      },
    });
    const panel = await screen.findByTestId('approval-panel');
    await user.click(await within(panel).findByRole('button', { name: 'My changes' }));
    const own = await within(panel).findByTestId('approval-item');
    await within(own).findByText('You requested this approval: someone else must approve it.');
    expect(within(own).queryByRole('button', { name: 'Approve' })).toBeNull();

    await user.click(within(panel).getByRole('button', { name: 'Bob changes' }));
    const item = await within(panel).findByTestId('approval-item');
    // What they may not see is counted, so that nobody takes the diff for all there is.
    await within(item).findByText('2 changes of objects you may not see are not shown.');
    await user.click(await within(item).findByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(calls).toEqual(['approve d2']));

    await user.click(within(panel).getByRole('button', { name: 'Bob changes' }));
    await user.click(
      await within(await within(panel).findByTestId('approval-item')).findByRole('button', { name: 'Reject' }),
    );
    const confirm = await screen.findByRole('dialog', { name: 'Reject the draft?' });
    const reject = within(confirm).getByRole('button', { name: 'Reject' });
    expect(reject).toHaveProperty('disabled', true);
    await user.type(within(confirm).getByRole('textbox'), 'Wrong kind');
    await user.click(reject);
    await waitFor(() => expect(calls).toEqual(['approve d2', 'reject d2 Wrong kind']));
  });

  it('UIF-U-019 versions list, version detail and rollback opening the new draft', async () => {
    const user = userEvent.setup();
    const rollback = draftOf({ id: 'd9', name: name('Rollback of version 3'), entries: [entry('l1')] });
    const h = await renderConfig({
      initialEntries: ['/config/versions'],
      routes: {
        'GET /api/v1/config/versions': () => ({
          items: [
            {
              version: 3,
              publishedAt: '2026-12-16T08:00:00Z',
              author: 'user-2',
              comment: 'Kinds',
              draft: 'd0',
              summary: { 'registry.location:update': 2 },
            },
          ],
          nextCursor: null,
        }),
        'GET /api/v1/config/versions/{version}': () => ({
          version: {
            version: 3,
            publishedAt: '2026-12-16T08:00:00Z',
            author: 'user-2',
            comment: 'Kinds',
            draft: 'd0',
            summary: {},
          },
          entries: [],
          diff: [
            {
              ref: { type: locationType, id: 'l1' },
              operation: 'update',
              changes: [{ path: '/kind', before: 'room', after: 'zone' }],
            },
          ],
        }),
        'POST /api/v1/config/versions/{version}/rollback': ({ params }) => {
          expect(params['version']).toBe('3');
          h.setDraft(rollback);
          return rollback;
        },
      },
    });
    const list = await screen.findByTestId('versions-list');
    const row = (await within(list).findByRole('link', { name: '3' })).closest('tr') as HTMLElement;
    expect(row.textContent).toContain('Kinds');
    expect(row.textContent).toContain('user-2');
    expect(row.textContent).toContain('2');

    await user.click(within(row).getByRole('link', { name: '3' }));
    const detail = await screen.findByTestId('version-detail');
    expect(within(detail).getByText('"zone"')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Roll back' }));

    expect(within(await bar()).getByText('Rollback of version 3')).toBeTruthy();
    expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d9');
    expect(await screen.findByTestId('diff-view')).toBeTruthy();
  });

  it('UIF-U-222 the older versions are read when somebody asks for them', async () => {
    const version = (number: number) => ({
      version: number,
      publishedAt: '2026-12-16T08:00:00Z',
      author: 'user-2',
      comment: null,
      draft: 'd0',
      summary: {},
    });
    await renderConfig({
      initialEntries: ['/config/versions'],
      routes: {
        'GET /api/v1/config/versions': ({ url }) =>
          url.searchParams.get('cursor') === '1'
            ? { items: [version(1)], nextCursor: null }
            : { items: [version(2)], nextCursor: '1' },
      },
    });
    const list = await screen.findByTestId('versions-list');
    await within(list).findByRole('link', { name: '2' });
    expect(within(list).queryByRole('link', { name: '1' })).toBeNull();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Load more' }));
    await within(list).findByRole('link', { name: '1' });
    expect(within(list).getByRole('link', { name: '2' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });

  it('UIF-U-193 versions and conflicts show the fields of the editor and the names of objects', async () => {
    const user = userEvent.setup();
    const names = {
      d1: { name: 'Back door', deleted: false },
      a: { name: 'Building A', deleted: false },
      b: { name: 'Building B', deleted: true },
      t1: { name: 'Night', deleted: false },
      t2: { name: 'Fire', deleted: false },
    };
    const ref = { type: 'registry.device', id: 'd1' };
    const draft = draftOf({ entries: [{ ...entry('d1'), ref }] });
    const posts: unknown[] = [];
    const open = (page: string) =>
      renderConfig({
        initialEntries: [page],
        draft,
        routes: {
          'GET /api/v1/config/versions/{version}': () => ({
            version: { version: 3, publishedAt: '2026-12-01T08:00:00Z', author: 'user-2', draft: 'd0', summary: {} },
            entries: [],
            names,
            diff: [
              {
                ref,
                operation: 'update',
                changes: [
                  { path: '/locationId', before: 'a', after: 'b' },
                  { path: '/tags', before: ['t1', 't2'], after: ['t1', 'hidden'] },
                  { path: '/name/translations/fr', after: 'Porte' },
                  { path: '/attributes/kind', before: 1, after: 2 },
                  { path: '/somethingNew/x', before: 1, after: 2 },
                ],
              },
            ],
          }),
          'GET /api/v1/drafts/{id}/diff': () => ({
            names,
            items: [
              {
                entryId: 'e-d1',
                ref,
                operation: 'update',
                baseVersion: 3,
                liveVersion: 5,
                changedMeanwhile: true,
                changes: [],
              },
            ],
          }),
          'POST /api/v1/drafts/{id}/entries/{entryId}/rebase': ({ body }) => {
            posts.push(body);
            return {
              merged: { locationId: 'a' },
              conflicts: ['/locationId'],
              liveVersion: 5,
              draft,
              base: { locationId: 'hidden' },
              live: { locationId: 'b' },
              mine: { locationId: 'a' },
              names,
            };
          },
        },
      });
    await open('/config/versions/3');
    const detail = await screen.findByTestId('version-detail');
    expect(within(detail).getByRole('heading').textContent).toBe('Update · Device · Back door');
    const cells = within(within(detail).getByTestId('field-diff'))
      .getAllByRole('row')
      .slice(1)
      .map((row) => Array.from(row.children, (cell) => plain(cell.textContent)));
    expect(cells).toEqual([
      ['Location', 'Building A', 'Building B (deleted)'],
      ['Tags', 'Night, Fire', '["Night","hidden"]'],
      ['Name › fr', '—', '"Porte"'],
      ['Attributes › kind', '1', '2'],
      ['/somethingNew/x', '1', '2'],
    ]);

    cleanup();
    await open('/config/drafts/d1');
    const marker = await screen.findByTestId('changed-meanwhile');
    expect(within(screen.getByTestId('diff-entry')).getByText('Back door')).toBeTruthy();
    await user.click(marker);
    const conflict = await screen.findByTestId('conflict-row');
    expect(plain(conflict.textContent)).toContain('Location"hidden"Building B (deleted)Building A');
    await user.click(within(conflict).getByRole('radio', { name: /Keep live for .Location/ }));
    await user.click(screen.getByRole('button', { name: 'Apply' }));
    await waitFor(() => expect(posts.at(-1)).toEqual({ resolved: { locationId: 'b' } }));
  });
});
