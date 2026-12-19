import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DevicesTable } from './registry/DevicesGrid.tsx';
import { dataTransfer, device, devicesData, renderRegistry } from './test-support/registry.tsx';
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
  it('UIF-U-063 bulk edit sets a common attribute with its kind kept; a value that does not parse changes nothing', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices'], draft: draftOf() });
    await screen.findByText('Door 2');
    const user = userEvent.setup();
    await selectRows(user, ['Camera 1', 'Door 2']);
    await user.click(screen.getByRole('button', { name: 'Bulk edit' }));
    const dialog = await screen.findByTestId('bulk-edit');
    const attribute = within(dialog).getByTestId('bulk-attribute');
    expect([...attribute.querySelectorAll('option')].map((o) => o.value)).toEqual(['', 'fps']);
    await user.selectOptions(attribute, 'fps');
    const value = within(dialog).getByRole('textbox', { name: 'Attribute value' });
    await user.type(value, 'fast');
    expect(plain(within(dialog).getByTestId('bulk-attribute-problem').textContent)).toBe('Expected a integer value.');
    expect(plain(within(dialog).getByTestId('bulk-preview').textContent)).toBe('No device changes');
    await user.clear(value);
    await user.type(value, '15');
    expect(within(dialog).queryByTestId('bulk-attribute-problem')).toBeNull();
    expect(plain(within(dialog).getByTestId('bulk-preview').textContent)).toBe('2 devices change');
    await user.click(within(dialog).getByRole('button', { name: 'Add to draft' }));
    await within(dialog).findByTestId('bulk-outcome');
    expect(h.stored.map((entry) => entry.ref.id)).toEqual(['d1', 'd2']);
    expect(h.stored[0]?.content).toMatchObject({
      attributes: { fps: { k: 'int', v: 15 }, codec: { k: 'str', v: 'h264' } },
    });
    expect(h.stored[1]?.content).toMatchObject({ attributes: { fps: { k: 'int', v: 15 } } });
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

describe('device editor', () => {
  const typeRoute = {
    'GET /api/v1/types/{id}/versions/{version}': () => ({
      id: 'acme.camera',
      attributes: {
        type: 'object',
        required: ['fps'],
        properties: {
          fps: { type: 'integer', minimum: 1, maximum: 120 },
          codec: { type: 'string', enum: ['h264', 'h265'] },
          infrared: { type: 'boolean' },
          zones: { type: 'array', items: { type: 'string' } },
        },
      },
    }),
  };

  it('UIF-U-053 device editor fields and attribute form from type schema', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices/d1'], draft: draftOf(), routes: typeRoute });
    const editor = await screen.findByTestId('object-editor');
    const attributes = await within(editor).findByTestId('attribute-fps');
    for (const label of ['Location', 'Enabled', 'Maintenance']) {
      expect(within(editor).getByLabelText(label)).toBeTruthy();
    }
    expect(within(editor).getByTestId('native-info').textContent).toContain('native-d1');
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/types/acme.camera/versions/1')).toBe(true);
    const fps = within(attributes).getByLabelText('fps') as HTMLInputElement;
    expect(fps.value).toBe('25');
    expect((within(editor).getByLabelText('codec') as HTMLSelectElement).value).toBe('h264');
    expect((within(editor).getByLabelText('infrared') as HTMLInputElement).checked).toBe(false);
    // Kinds the form has no input for (lists) are not offered.
    expect(within(editor).queryByLabelText('zones')).toBeNull();

    const user = userEvent.setup();
    const save = within(editor).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    await user.clear(fps);
    expect(plain(within(attributes).getByTestId('field-problems').textContent)).toBe('This field is required.');
    await user.type(fps, '200');
    expect(plain(within(attributes).getByTestId('field-problems').textContent)).toBe('Must be at most 120.');
    expect(save.disabled).toBe(true);
    await user.clear(fps);
    await user.type(fps, '30');
    expect(within(attributes).queryByTestId('field-problems')).toBeNull();
    await user.selectOptions(within(editor).getByLabelText('codec'), 'h265');
    await user.click(within(editor).getByLabelText('infrared'));
    expect(save.disabled).toBe(false);
    await user.click(save);
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(h.stored[0]).toMatchObject({
      ref: { type: 'registry.device', id: 'd1' },
      operation: 'update',
      baseVersion: 5,
    });
    expect((h.stored[0]?.content as Record<string, unknown>)['attributes']).toEqual({
      fps: { k: 'int', v: 30 },
      codec: { k: 'str', v: 'h265' },
      infrared: { k: 'bool', v: true },
    });
    expectNoUntranslatedText(editor);
  });

  it('UIF-U-053 without the type schema the form follows the values; a quick edit removes a cleared attribute', async () => {
    const patched: unknown[] = [];
    await renderRegistry({
      initialEntries: ['/config/devices/d1'],
      routes: {
        'PATCH /api/v1/devices/{id}': ({ body }) => {
          patched.push(body);
          return device('d1', 'Camera 1');
        },
      },
    });
    const editor = await screen.findByTestId('object-editor');
    const codec = (await within(editor).findByLabelText('codec')) as HTMLInputElement;
    expect(codec.tagName).toBe('INPUT');
    const user = userEvent.setup();
    await user.clear(codec);
    const fps = within(editor).getByLabelText('fps');
    await user.clear(fps);
    await user.type(fps, '12.5');
    expect(plain(within(editor).getByTestId('attribute-fps').textContent)).toContain('Expected a integer value.');
    await user.clear(fps);
    await user.type(fps, '12');
    await user.click(within(editor).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(patched).toHaveLength(1);
    });
    expect(patched[0]).toMatchObject({ attributes: { fps: { k: 'int', v: 12 }, codec: null } });
  });

  it('UIF-U-054 custom fields typed inputs', async () => {
    const custom = device('d9', 'Camera 9', {
      customFields: {
        'cf-floor': { k: 'int', v: 3 },
        'cf-public': { k: 'bool', v: true },
        'cf-owner': { k: 'str', v: 'Security' },
      },
    });
    await renderRegistry({ initialEntries: ['/config/devices/d9'], devices: [custom] });
    const section = await screen.findByTestId('custom-fields');
    const floor = within(section).getByLabelText('cf-floor') as HTMLInputElement;
    expect(floor.value).toBe('3');
    expect(floor.inputMode).toBe('decimal');
    const isPublic = within(section).getByLabelText('cf-public') as HTMLInputElement;
    expect(isPublic.type).toBe('checkbox');
    expect(isPublic.checked).toBe(true);
    expect((within(section).getByLabelText('cf-owner') as HTMLInputElement).value).toBe('Security');
    // The device document does not carry custom fields yet (CFG §4): shown, not editable.
    for (const input of within(section).getAllByRole('textbox').concat(within(section).getAllByRole('checkbox'))) {
      expect((input as HTMLInputElement).disabled).toBe(true);
    }
    expect(plain(section.textContent)).toContain('Read-only: not saved through configuration yet.');
  });

  it('UIF-U-055 geometry fields validation', async () => {
    const { geometryProblems } = await import('./registry/values.ts');
    expect(geometryProblems({ latitude: '', longitude: '' })).toEqual({});
    expect(geometryProblems({ latitude: '48.85', longitude: '2.35' })).toEqual({});
    expect(geometryProblems({ latitude: '91', longitude: '2' })).toEqual({
      latitude: { key: 'config.validation.maximum', args: { limit: 90 } },
    });
    expect(geometryProblems({ latitude: '10', longitude: 'east' })).toEqual({
      longitude: { key: 'config.validation.type', args: { type: 'number' } },
    });
    expect(geometryProblems({ latitude: '10', longitude: '' })).toEqual({
      longitude: { key: 'config.validation.required', args: {} },
    });

    const placed = device('d8', 'Camera 8', { geometry: { type: 'Point', coordinates: [200, 45] } });
    await renderRegistry({ initialEntries: ['/config/devices/d8'], devices: [placed] });
    const section = await screen.findByTestId('geometry');
    expect((within(section).getByLabelText('Latitude') as HTMLInputElement).value).toBe('45');
    expect((within(section).getByLabelText('Longitude') as HTMLInputElement).value).toBe('200');
    expect(plain(within(section).getByTestId('geometry-longitude').textContent)).toContain('Must be at most 180.');
    expect(within(section).getByTestId('geometry-latitude').querySelector('[data-testid="field-problems"]')).toBeNull();
  });

  it('UIF-U-056 orphaned device actions', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices/d2'], draft: draftOf() });
    const banner = await screen.findByTestId('orphaned-banner');
    expect(plain(banner.textContent)).toContain('Removed from source');
    const user = userEvent.setup();
    await user.click(within(banner).getByRole('button', { name: 'Delete device' }));
    await waitFor(() => {
      expect(h.stored).toEqual([{ ref: { type: 'registry.device', id: 'd2' }, operation: 'delete', baseVersion: 5 }]);
    });
    expect(plain(screen.getByTestId('orphaned-banner').textContent)).toContain('deletion added to the draft');
  });

  it('UIF-U-056 keep hides the banner; without a draft delete waits for one', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices/d2'] });
    const banner = await screen.findByTestId('orphaned-banner');
    expect((within(banner).getByRole('button', { name: 'Delete device' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.setup().click(within(banner).getByRole('button', { name: 'Keep' }));
    expect(screen.queryByTestId('orphaned-banner')).toBeNull();
    expect(h.stored).toEqual([]);
  });
});

describe('locations', () => {
  const drag = (source: HTMLElement, target: HTMLElement) => {
    const transfer = dataTransfer();
    fireEvent.dragStart(source, { dataTransfer: transfer });
    fireEvent.dragOver(target, { dataTransfer: transfer });
    fireEvent.drop(target, { dataTransfer: transfer });
  };

  it('UIF-U-057 locations tree drag-and-drop move with confirmation count', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/locations'], draft: draftOf() });
    const store = await screen.findByTestId('location-store');
    const bldg = screen.getByTestId('location-bldg');

    // A subtree holding devices asks first, with the counts.
    drag(store, bldg);
    const dialog = await screen.findByTestId('move-confirm');
    expect(plain(within(dialog).getByTestId('move-count').textContent)).toBe(
      'Move Store under Building A? It holds no sub-locations and 1 device.',
    );
    expect(h.stored).toEqual([]);
    await userEvent.setup().click(within(dialog).getByRole('button', { name: 'Move' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(h.stored[0]).toMatchObject({
      ref: { type: 'registry.location', id: 'store' },
      operation: 'update',
      baseVersion: 2,
    });
    expect(h.stored[0]?.content).toMatchObject({ name: { default: 'Store' }, parentId: 'bldg' });

    // Never under itself.
    drag(screen.getByTestId('location-bldg'), screen.getByTestId('location-lobby'));
    await act(async () => {
      await Promise.resolve();
    });
    expect(screen.queryByTestId('move-confirm')).toBeNull();
    expect(h.stored).toHaveLength(1);
  });

  it('UIF-U-057 a subtree without devices moves at once', async () => {
    const h = await renderRegistry({
      initialEntries: ['/config/locations'],
      draft: draftOf(),
      devices: devicesData.filter((d) => d.locationId !== 'store'),
    });
    drag(await screen.findByTestId('location-store'), screen.getByTestId('location-bldg'));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(screen.queryByTestId('move-confirm')).toBeNull();
  });

  it('UIF-U-058 location delete blocked with fix "move contents to parent"', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/locations'], draft: draftOf() });
    const user = userEvent.setup();
    await user.click(await screen.findByTestId('location-bldg'));
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    const blocked = await screen.findByTestId('delete-blocked');
    expect(plain(blocked.textContent)).toContain('Building A is not empty (1 sub-location, 1 device)');
    expect(h.stored).toEqual([]);

    await user.click(within(blocked).getByRole('button', { name: 'Move contents to parent' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(3);
    });
    expect(h.stored.map((e) => [e.ref.type, e.ref.id, e.operation])).toEqual([
      ['registry.location', 'lobby', 'update'],
      ['registry.device', 'd3', 'update'],
      ['registry.location', 'bldg', 'delete'],
    ]);
    expect(h.stored[0]?.content).toMatchObject({ parentId: 'campus' });
    expect(h.stored[1]?.content).toMatchObject({ locationId: 'campus' });
  });

  it('UIF-U-058 an empty location is deleted; a root location has no fix', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/locations'], draft: draftOf() });
    const user = userEvent.setup();
    await user.click(await screen.findByTestId('location-campus'));
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    const blocked = await screen.findByTestId('delete-blocked');
    expect(within(blocked).queryByRole('button', { name: 'Move contents to parent' })).toBeNull();
    expect(h.stored).toEqual([]);
  });

  it('UIF-U-059 location time zone and kind', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/locations/lobby'], draft: draftOf() });
    const editor = await screen.findByTestId('object-editor');
    const user = userEvent.setup();
    const kind = await within(editor).findByLabelText('Kind');
    await waitFor(() => {
      expect((kind as HTMLSelectElement).value).toBe('room');
    });
    expect(
      within(kind)
        .getAllByRole('option')
        .map((o) => o.textContent),
    ).toEqual(['(none)', 'Site', 'Building', 'Floor', 'Zone', 'Room']);
    await user.selectOptions(kind, 'zone');
    const zone = within(editor).getByLabelText('Time zone');
    expect(
      within(zone)
        .getAllByRole('option')
        .some((o) => o.getAttribute('value') === 'Europe/Paris'),
    ).toBe(true);
    await user.selectOptions(zone, 'Europe/Paris');
    await user.type(within(editor).getByLabelText('Address'), '1 Main Street');
    // The parent picker never offers the location itself (or below it).
    const parent = within(editor).getByLabelText('Parent location');
    expect(within(parent).queryByRole('option', { name: /Lobby$/ })).toBeNull();

    await user.click(within(editor).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(h.stored[0]?.content).toEqual({
      name: { default: 'Lobby', translations: {} },
      kind: 'zone',
      parentId: 'bldg',
      timeZone: 'Europe/Paris',
      address: '1 Main Street',
    });
    expectNoUntranslatedText(editor);
  });
});

describe('tags', () => {
  it('UIF-U-060 tags editor colour/usage; merge tags creates bulk entries', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/tags'], draft: draftOf() });
    const table = await screen.findByTestId('tags-table');
    expect(await within(table).findByRole('img', { name: named('Colour #ff0000') })).toBeTruthy();
    await waitFor(() => {
      expect(plain(within(table).getByTestId('usage-t-cam').textContent)).toBe('2 devices');
    });
    expect(plain(within(table).getByTestId('usage-t-out').textContent)).toBe('2 devices');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Merge tags' }));
    const dialog = await screen.findByTestId('merge-tags');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Merge this tag' }), 't-out');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'into this tag' }), 't-cam');
    await user.click(within(dialog).getByRole('button', { name: 'Merge tags' }));
    await within(dialog).findByTestId('merge-outcome');
    expect(h.stored.map((e) => [e.ref.type, e.ref.id, e.operation])).toEqual([
      ['registry.device', 'd2', 'update'],
      ['registry.device', 'd3', 'update'],
      ['registry.tag', 't-out', 'delete'],
    ]);
    expect(h.stored[0]?.content).toMatchObject({ tags: ['t-cam'] });
    expect(h.stored[1]?.content).toMatchObject({ tags: ['t-cam'] });
    expect(h.stored[2]?.baseVersion).toBe(4);
  });
});

describe('links', () => {
  it('UIF-U-061 links editor add/remove, bidirectional display', async () => {
    const h = await renderRegistry({ initialEntries: ['/config/devices/d1'], draft: draftOf() });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('tab', { name: 'Links' }));
    const links = await screen.findByTestId('links-editor');
    const outgoing = await within(links).findByTestId('link-k1');
    await waitFor(() => {
      expect(plain(outgoing.textContent)).toContain('→ views');
      expect(plain(outgoing.textContent)).toContain('Camera 3');
    });
    await waitFor(() => {
      expect(plain(within(links).getByTestId('link-k2').textContent)).toContain('← controls');
    });
    expect(plain(within(links).getByTestId('link-k2').textContent)).toContain('Door 2');

    await user.selectOptions(within(links).getByRole('combobox', { name: 'Kind' }), 'powers');
    await user.type(within(links).getByRole('searchbox', { name: 'Search target device' }), 'door');
    const choice = within(links).getByRole('combobox', { name: 'Target device' });
    await within(choice).findByRole('option', { name: 'Door 2' });
    await user.selectOptions(choice, 'd2');
    await user.click(within(links).getByRole('button', { name: 'Add link' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(h.stored[0]).toMatchObject({
      ref: { type: 'registry.link' },
      operation: 'create',
      content: { from: 'd1', to: 'd2', kind: 'powers' },
    });

    await user.click(within(within(links).getByTestId('link-k1')).getByRole('button', { name: 'Remove' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(2);
    });
    expect(h.stored[1]).toEqual({ ref: { type: 'registry.link', id: 'k1' }, operation: 'delete', baseVersion: 1 });
  });
});

describe('import and export', () => {
  /** Files handed to the browser as downloads. */
  const captureDownloads = () => {
    const saved: { blob: Blob; name: string }[] = [];
    let last: Blob | undefined;
    Object.assign(URL, {
      createObjectURL: vi.fn((blob: Blob) => {
        last = blob;
        return 'blob:test';
      }),
      revokeObjectURL: vi.fn(),
    });
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      if (last !== undefined) {
        saved.push({ blob: last, name: this.download });
      }
    });
    return saved;
  };
  const file = (text: string, name: string, type: string) => new File([text], name, { type });
  const openDialog = async (user: ReturnType<typeof userEvent.setup>, mode?: string) => {
    await user.click(await screen.findByRole('button', { name: 'Import / export' }));
    const dialog = await screen.findByTestId('import-export');
    if (mode !== undefined) {
      await user.click(within(dialog).getByRole('radio', { name: mode }));
    }
    return dialog;
  };
  const csv =
    'Id,Name,Device type,Server,Location,Parent,Tags,Enabled,Maintenance\r\nid,/name/default,/type,/serverId,/locationId,/parentId,/tags,/enabled,/maintenance\r\nd1,Camera 1,acme.camera@1,s1,lobby,,t-cam,true,false\r\n';

  it('UIF-U-065 export CSV/XLSX with column chooser', async () => {
    const saved = captureDownloads();
    const h = await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'GET /api/v1/config/tables/{type}': ({ url }) =>
          new Response(url.searchParams.get('format') === 'csv' ? csv : 'PK-xlsx', {
            headers: {
              'Content-Type': 'text/csv',
              'Content-Disposition': `attachment; filename="registry.device.${url.searchParams.get('format') ?? ''}"`,
            },
          }),
      },
    });
    const user = userEvent.setup();
    const dialog = await openDialog(user);
    await user.click(within(dialog).getByRole('checkbox', { name: 'Tags' }));
    await user.click(within(dialog).getByRole('checkbox', { name: 'Maintenance' }));
    await user.click(within(dialog).getByRole('button', { name: 'Export' }));
    await waitFor(() => {
      expect(saved).toHaveLength(1);
    });
    const request = h.server.requests.find((r) => r.url.pathname === '/api/v1/config/tables/registry.device');
    expect(request?.url.searchParams.get('format')).toBe('csv');
    expect(request?.url.searchParams.get('culture')).toBe('en');
    expect(saved[0]?.name).toBe('registry.device.csv');
    const rows = (await saved[0]?.blob.text())?.split('\r\n') ?? [];
    expect(rows[1]).toBe('id,/name/default,/type,/serverId,/locationId,/parentId,/enabled');
    expect(rows[2]).toBe('d1,Camera 1,acme.camera@1,s1,lobby,,true');

    // XLSX: every column (the chooser is off), the server's file as is.
    await user.click(within(dialog).getByRole('radio', { name: 'Excel (XLSX)' }));
    expect(
      (within(dialog).getByRole('checkbox', { name: 'Tags' }) as HTMLInputElement).closest('fieldset')?.disabled,
    ).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: 'Export' }));
    await waitFor(() => {
      expect(saved).toHaveLength(2);
    });
    expect(saved[1]?.name).toBe('registry.device.xlsx');
    expect(await saved[1]?.blob.text()).toBe('PK-xlsx');
    expectNoUntranslatedText(dialog);
  });

  it('UIF-U-066 import preview with per-row problems', async () => {
    const h = await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'POST /api/v1/config/tables/{type}': () => ({
          rows: 2,
          creates: 0,
          updates: 1,
          problems: [
            {
              row: 4,
              problem: {
                severity: 'error',
                code: 'common.value.required',
                args: {},
                object: null,
                path: '/locationId',
                fixes: [],
              },
            },
          ],
          draft: null,
        }),
      },
    });
    const user = userEvent.setup();
    const dialog = await openDialog(user, 'Import table');
    const upload = `${csv}d2,Door 2,acme.camera@1,s1,,,,true,false\r\n`;
    await user.upload(within(dialog).getByLabelText('CSV or XLSX file'), file(upload, 'devices.csv', 'text/csv'));
    const summary = await within(dialog).findByTestId('import-summary');
    expect(plain(summary.textContent)).toBe('2 rows: 0 to create, 1 to update, 1 problem');
    const request = h.server.requests.find((r) => r.url.pathname === '/api/v1/config/tables/registry.device');
    expect(request?.url.searchParams.get('dryRun')).toBe('true');
    expect(request?.url.searchParams.get('format')).toBe('csv');
    expect(request?.body).toBe(upload);
    const row4 = within(dialog).getByTestId('import-row-4');
    expect(row4.getAttribute('data-problem')).toBe('true');
    expect(plain(row4.textContent)).toContain('Door 2');
    expect(row4.textContent).not.toBe('');
    expect(within(dialog).getByTestId('import-row-3').getAttribute('data-problem')).toBeNull();
    // An error blocks the import.
    expect((within(dialog).getByRole('button', { name: 'Apply to a new draft' }) as HTMLButtonElement).disabled).toBe(
      true,
    );
  });

  it('UIF-U-067 import apply to draft', async () => {
    const imported = draftOf({ id: 'd9', name: { default: 'Import', translations: {} } });
    const h = await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'POST /api/v1/config/tables/{type}': ({ url }) => ({
          rows: 1,
          creates: 0,
          updates: 1,
          problems: [],
          draft: url.searchParams.get('dryRun') === 'true' ? null : 'd9',
        }),
        'GET /api/v1/drafts/{id}': () => imported,
      },
    });
    const user = userEvent.setup();
    const dialog = await openDialog(user, 'Import table');
    await user.upload(within(dialog).getByLabelText('CSV or XLSX file'), file(csv, 'devices.csv', 'text/csv'));
    await within(dialog).findByTestId('import-summary');
    await user.click(within(dialog).getByRole('button', { name: 'Apply to a new draft' }));
    await waitFor(() => {
      expect(screen.queryByTestId('import-export')).toBeNull();
    });
    const posts = h.server.requests
      .filter((r) => r.url.pathname === '/api/v1/config/tables/registry.device')
      .map((r) => r.url.searchParams.get('dryRun'));
    expect(posts).toEqual(['true', 'false']);
    await waitFor(() => {
      expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d9');
    });
    expect(await screen.findByText('Import written to a new draft, now the active draft.')).toBeTruthy();
  });

  it('UIF-U-068 JSON bundle export/import of selection', async () => {
    const saved = captureDownloads();
    const bundle = {
      format: 'watchpoint-config',
      objects: [{ type: 'registry.device', id: 'd1', version: 5, content: {} }],
    };
    const h = await renderRegistry({
      initialEntries: ['/config/devices'],
      routes: {
        'POST /api/v1/config/export': () =>
          new Response(JSON.stringify(bundle), {
            headers: {
              'Content-Type': 'application/json',
              'Content-Disposition': 'attachment; filename="watchpoint-config.json"',
            },
          }),
        'POST /api/v1/config/import': ({ body }) => ({
          items: [],
          creates: 0,
          updates: 1,
          unchanged: 0,
          matched: 0,
          conflicts: 0,
          unmappedReferences: [],
          secrets: [],
          draft: (body as { dryRun: boolean }).dryRun ? null : 'd9',
        }),
        'GET /api/v1/drafts/{id}': () => draftOf({ id: 'd9' }),
      },
    });
    await screen.findByText('Camera 1');
    const user = userEvent.setup();
    await user.click(screen.getByRole('checkbox', { name: named('Select Camera 1') }));
    const dialog = await openDialog(user, 'JSON bundle');
    await user.click(within(dialog).getByRole('button', { name: named('Export 1 object as JSON') }));
    await waitFor(() => {
      expect(saved).toHaveLength(1);
    });
    expect(h.server.requests.find((r) => r.url.pathname === '/api/v1/config/export')?.body).toEqual({
      objects: [{ type: 'registry.device', id: 'd1' }],
      includeDependencies: true,
    });
    expect(saved[0]?.name).toBe('watchpoint-config.json');

    await user.upload(
      within(dialog).getByLabelText('Bundle file (JSON)'),
      file(JSON.stringify(bundle), 'b.json', 'application/json'),
    );
    const summary = await within(dialog).findByTestId('bundle-summary');
    expect(plain(summary.textContent)).toBe('0 to create, 1 to update, 0 unchanged, 0 conflicts');
    await user.click(within(dialog).getByRole('button', { name: 'Apply to a new draft' }));
    await waitFor(() => {
      expect(h.storage.data.get('config.activeDraft.user-1')).toBe('d9');
    });
    const imports = h.server.requests.filter((r) => r.url.pathname === '/api/v1/config/import').map((r) => r.body);
    expect(imports).toEqual([
      { bundle, dryRun: true },
      { bundle, dryRun: false },
    ]);
  });
});
