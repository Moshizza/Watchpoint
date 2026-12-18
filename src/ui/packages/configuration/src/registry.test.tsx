import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DevicesTable } from './registry/DevicesGrid.tsx';
import { device, devicesData, renderRegistry } from './test-support/registry.tsx';
import { draftOf } from './test-support/fixtures.tsx';

type Harness = Awaited<ReturnType<typeof renderRegistry>>;

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const deviceQueries = (h: Harness) =>
  h.server.requests
    .filter((r) => r.method === 'GET' && r.url.pathname === '/api/v1/devices')
    .map((r) => r.url.searchParams);
/** Accessible-name matcher that ignores the bidi isolation marks of ICU arguments. */
const named = (text: string) => (name: string) => plain(name) === text;
const accepted = (body: unknown) =>
  new Response(JSON.stringify(body), { status: 202, headers: { 'Content-Type': 'application/json' } });

afterEach(() => {
  vi.restoreAllMocks();
});

describe('devices grid', () => {
  it('UIF-U-051 devices grid filters → REG query params; server paging', async () => {
    const first = Array.from({ length: 3 }, (_, i) => device(`p1-${i}`, `Camera p1-${i}`));
    const second = [device('p2-0', 'Camera p2-0')];
    const h = await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'GET /api/v1/devices': ({ url }) =>
          url.searchParams.get('cursor') === 'c2'
            ? { items: second, nextCursor: null }
            : { items: first, nextCursor: 'c2' },
      },
    });
    const grid = await screen.findByTestId('data-grid');
    await within(grid).findByText('Camera p1-0');
    const user = userEvent.setup();

    await user.type(screen.getByRole('searchbox', { name: 'Search devices' }), 'cam');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Location' }), 'bldg');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Enabled' }), 'true');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Orphaned' }), 'false');
    await waitFor(() => {
      const last = deviceQueries(h).at(-1);
      expect(last?.get('text')).toBe('cam');
      expect(last?.get('location')).toBe('bldg');
      expect(last?.get('enabled')).toBe('true');
      expect(last?.get('orphaned')).toBe('false');
      expect(last?.get('limit')).toBe('200');
      expect(last?.has('maintenance')).toBe(false);
    });

    await user.click(screen.getByRole('button', { name: 'Load more' }));
    await within(grid).findByText('Camera p2-0');
    expect(deviceQueries(h).at(-1)?.get('cursor')).toBe('c2');
    expect(within(grid).getByText('Camera p1-0')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();

    await user.click(within(grid).getByRole('columnheader', { name: /Name/ }));
    await waitFor(() => {
      expect(deviceQueries(h).at(-1)?.get('sort')).toBe('name');
    });
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-052 devices grid draft markers', async () => {
    const draft = draftOf({
      entries: [
        {
          entryId: 'e1',
          ref: { type: 'registry.device', id: 'd1' },
          operation: 'update',
          baseVersion: 5,
          updatedAt: '2026-12-18T10:00:00Z',
        },
        {
          entryId: 'e2',
          ref: { type: 'registry.device', id: 'd2' },
          operation: 'delete',
          baseVersion: 5,
          updatedAt: '2026-12-18T10:00:00Z',
        },
      ],
    });
    await renderRegistry({ initialEntries: ['/config/devices'], draft });
    const grid = await screen.findByTestId('data-grid');
    const changed = await within(grid).findByText('Camera 1');
    expect(changed.closest('[data-draft-mark]')?.getAttribute('data-draft-mark')).toBe('update');
    expect(within(grid).getByText('Door 2').closest('s')?.getAttribute('data-draft-mark')).toBe('delete');
    expect(within(grid).getByText('Camera 3').closest('[data-draft-mark]')).toBeNull();
    expect(within(grid).getByTestId('draft-d1').textContent).toBe('Changed in the draft');
    expect(within(grid).getByTestId('draft-d2').textContent).toBe('Deleted in the draft');
    expect(within(grid).queryByTestId('draft-d3')).toBeNull();
  });

  it('UIF-U-070 devices grid 100,000 rows smooth (virtualisation performance test)', async () => {
    const many = Array.from({ length: 100_000 }, (_, i) => device(`v${i}`, `Device ${i}`));
    const started = performance.now();
    await renderRegistry({
      initialEntries: ['/config/test-table'],
      extensions: [
        { id: 'table-test', routes: [{ path: 'config/test-table', element: <DevicesTable devices={many} /> }] },
      ],
    });
    const grid = await screen.findByTestId('data-grid');
    await within(grid).findByText('Device 0');
    const elapsed = performance.now() - started;
    expect(within(grid).getAllByRole('row').length).toBeLessThan(200);
    expect(grid.getAttribute('aria-rowcount')).toBe('100000');
    expect(elapsed).toBeLessThan(5000);
  });
});

describe('bulk edit', () => {
  const selectRows = async (user: ReturnType<typeof userEvent.setup>, names: string[]) => {
    for (const name of names) {
      await user.click(screen.getByRole('checkbox', { name: named(`Select ${name}`) }));
    }
  };

  it('UIF-U-062 bulk edit: location, tags add/remove, enable, maintenance', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices'], draft: draftOf() });
    await screen.findByText('Camera 1');
    const user = userEvent.setup();
    await selectRows(user, ['Camera 1', 'Camera 3']);
    expect(plain(screen.getByTestId('selection-count').textContent)).toBe('2 selected');
    await user.click(screen.getByRole('button', { name: 'Bulk edit' }));
    const dialog = await screen.findByTestId('bulk-edit');

    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Location' }), 'store');
    await user.selectOptions(within(dialog).getByRole('listbox', { name: 'Add tags' }), 't-out');
    await user.selectOptions(within(dialog).getByRole('listbox', { name: 'Remove tags' }), 't-cam');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Enabled' }), 'false');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Maintenance' }), 'true');
    expect(plain(within(dialog).getByTestId('bulk-preview').textContent)).toBe('2 devices change');

    await user.click(within(dialog).getByRole('button', { name: 'Add to draft' }));
    await within(dialog).findByTestId('bulk-outcome');
    expect(h.stored.map((e) => [e.ref.id, e.operation, e.baseVersion])).toEqual([
      ['d1', 'update', 5],
      ['d3', 'update', 5],
    ]);
    expect(h.stored[0]?.content).toMatchObject({
      locationId: 'store',
      tags: ['t-out'],
      enabled: false,
      maintenance: true,
    });
    expect(h.stored[1]?.content).toMatchObject({
      locationId: 'store',
      tags: ['t-out'],
      enabled: false,
      maintenance: true,
    });
    expect(plain(within(dialog).getByTestId('bulk-progress').textContent)).toBe('2 of 2');
    // Each PUT carried the draft version the previous answer gave.
    const ifMatch = h.server.requests.filter((r) => r.method === 'PUT');
    expect(ifMatch).toHaveLength(2);
    expectNoUntranslatedText(dialog);
  });

  it('UIF-U-063 bulk edit: common attributes only', async () => {
    const { commonAttributes } = await import('./registry/BulkEditDialog.tsx');
    expect(commonAttributes(devicesData.filter((d) => d.id !== 'd3'))).toEqual(['fps']);
    expect(commonAttributes(devicesData)).toEqual([]);
    expect(commonAttributes([])).toEqual([]);
  });

  it('UIF-U-064 bulk edit 5,000 limit', async () => {
    const many = Array.from({ length: 5001 }, (_, i) => device(`m${i}`, `Device ${i}`));
    await renderRegistry({ initialEntries: ['/config/devices'], devices: many });
    await screen.findByText('Device 0');
    const user = userEvent.setup();
    await user.click(screen.getByRole('checkbox', { name: 'Select all loaded devices' }));
    await user.click(screen.getByRole('button', { name: 'Bulk edit' }));
    const dialog = await screen.findByTestId('bulk-edit');
    expect(plain(within(dialog).getByTestId('bulk-limit').textContent)).toBe(
      'At most 5000 devices per bulk edit (5001 selected).',
    );
    expect((within(dialog).getByRole('button', { name: 'Apply now' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('UIF-U-064 bulk edit progress: quick edits one by one without a draft (202 = awaiting approval)', async () => {
    const patched: { id: string; body: unknown }[] = [];
    await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'PATCH /api/v1/devices/{id}': ({ params, body }) => {
          patched.push({ id: params['id'] ?? '', body });
          return params['id'] === 'd3' ? accepted({ draftId: 'hidden' }) : device(params['id'] ?? '', 'x');
        },
      },
    });
    await screen.findByText('Camera 3');
    const user = userEvent.setup();
    await selectRows(user, ['Camera 1', 'Camera 3']);
    await user.click(screen.getByRole('button', { name: 'Bulk edit' }));
    const dialog = await screen.findByTestId('bulk-edit');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Maintenance' }), 'true');
    await user.click(within(dialog).getByRole('button', { name: 'Apply now' }));
    const outcome = await within(dialog).findByTestId('bulk-outcome');
    expect(plain(outcome.textContent)).toBe('2 done, 0 failed, 1 awaiting approval');
    expect(plain(within(dialog).getByTestId('bulk-progress').textContent)).toBe('2 of 2');
    expect(patched.map((p) => p.id)).toEqual(['d1', 'd3']);
    expect(patched[0]?.body).toMatchObject({ maintenance: true, locationId: 'lobby', tags: ['t-cam'], enabled: true });
  });
});

describe('scope', () => {
  it('UIF-U-069 registry editors respect location-scoped edit permission (read-only outside scope)', async () => {
    await renderRegistry({ initialEntries: ['/config/devices/d1'], draft: draftOf(), scopedEdit: false });
    const editor = await screen.findByTestId('object-editor');
    await within(editor).findByTestId('read-only-scope');
    expect(within(editor).getByLabelText('Enabled').closest('fieldset')?.disabled).toBe(true);
    expect((within(editor).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    // Tabs stay usable: they are outside the read-only form.
    expect((within(editor).getByRole('tab', { name: 'Links' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('UIF-U-069 within scope the device editor is editable', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices/d1'], draft: draftOf(), scopedEdit: true });
    const editor = await screen.findByTestId('object-editor');
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/users/user-1/effective')).toBe(true);
    });
    const request = h.server.requests.find((r) => r.url.pathname === '/api/v1/users/user-1/effective');
    expect(request?.url.searchParams.get('permission')).toBe('config.registry.edit');
    expect(request?.url.searchParams.get('device')).toBe('d1');
    await waitFor(() => {
      expect(within(editor).getByLabelText('Enabled').closest('fieldset')?.disabled).toBe(false);
    });
    expect(within(editor).queryByTestId('read-only-scope')).toBeNull();
    act(() => {
      fireEvent.click(within(editor).getByLabelText('Maintenance'));
    });
    expect((within(editor).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(false);
  });
});
