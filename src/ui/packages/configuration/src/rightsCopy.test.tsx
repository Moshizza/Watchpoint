import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, page, problem, type Handler } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { CopyOperation, CopyPreview, CopyRequest } from './users/rightsCopyApi.ts';
import { grant, renderUsers } from './test-support/users.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

const sourceGrants = [
  grant('s1', 'operate.devices.view', { scope: { everything: false, locations: ['bldg'], tagsAny: ['t-cam'] } }),
  grant('s2', 'config.rights.edit'),
];

const previewOf = (overrides: Partial<CopyPreview> = {}): CopyPreview => ({
  previewId: 'p1',
  totalAdded: 2,
  totalRemoved: 1,
  totalChanged: 1,
  warnings: [{ code: 'rights.copy.warning.sensitive_gained', args: { count: 1, permission: 'config.rights.edit' } }],
  targets: [
    {
      user: 'u2',
      displayName: 'Alice Martin',
      status: 'Included',
      skipReason: null,
      grants: [
        { kind: 'Added', before: null, after: grant('n1', 'operate.devices.view') },
        { kind: 'Removed', before: grant('o1', 'admin.audit.view'), after: null },
        {
          kind: 'Changed',
          before: grant('c1', 'alarms.acknowledge'),
          after: grant('c1', 'alarms.acknowledge', { scope: { everything: false, locations: ['store'] } }),
        },
      ],
      fields: [{ field: 'language', before: 'en', after: 'fr' }],
      skippedGrants: [{ grant: grant('x', 'config.rights.edit'), reasonCode: 'rights.copy.actor_lacks_permission' }],
    },
    {
      user: 'user-1',
      displayName: 'Administrator',
      status: 'Skipped',
      skipReason: 'rights.copy.target_administrator',
      grants: [],
      fields: [],
      skippedGrants: [],
    },
  ],
  ...overrides,
});

const operation = (id: string, extra: Partial<CopyOperation> = {}): CopyOperation => ({
  id,
  source: 'tpl',
  actor: 'user-1',
  at: '2026-12-18T10:00:00Z',
  configVersion: 12,
  mode: 'Merge',
  reason: 'New operators',
  applied: previewOf().targets.slice(0, 1),
  undoneBy: null,
  undoOf: null,
  awaitingDraft: null,
  fieldFailures: [],
  ...extra,
});

function copyRoutes(extra: Record<string, Handler> = {}): Record<string, Handler> {
  return {
    'POST /api/v1/rights-copy/preview': () => previewOf(),
    'GET /api/v1/rights-copy/operations': () => page([operation('op-1'), operation('op-0', { undoneBy: 'op-x' })]),
    ...extra,
  };
}

type Harness = Awaited<ReturnType<typeof renderUsers>>;
type User = ReturnType<typeof userEvent.setup>;

const previewBodies = (h: Harness) =>
  h.server.requests.filter((r) => r.url.pathname === '/api/v1/rights-copy/preview').map((r) => r.body as CopyRequest);

const step = () => plain(screen.getByTestId('wizard-step').textContent);

async function chooseSource(user: User) {
  const wizard = await screen.findByTestId('rights-copy-wizard');
  const select = within(wizard).getByRole('combobox', { name: 'Source user' });
  await waitFor(() => {
    expect(within(select).getAllByRole('option').length).toBeGreaterThan(1);
  });
  await user.selectOptions(select, 'tpl');
  await user.click(within(wizard).getByRole('button', { name: 'Next' }));
}

async function toPreview(user: User) {
  await chooseSource(user);
  await user.click(screen.getByRole('checkbox', { name: 'Alice Martin' }));
  await user.click(screen.getByRole('button', { name: 'Next' }));
  await user.click(screen.getByRole('radio', { name: /^Merge/ }));
  await user.click(screen.getByRole('button', { name: 'Next' }));
  await screen.findByTestId('scope-translation');
  await user.click(screen.getByRole('button', { name: 'Preview' }));
  await screen.findByTestId('copy-preview');
}

const render = (routes: Record<string, Handler> = {}, initial = '/config/rights-copy') =>
  renderUsers({ initialEntries: [initial], grants: { tpl: sourceGrants }, routes: copyRoutes(routes) });

describe('rights copy wizard', () => {
  it('UIF-U-104 rights copy wizard step navigation and validation', async () => {
    await render();
    const user = userEvent.setup();
    const wizard = await screen.findByTestId('rights-copy-wizard');
    expect(step()).toBe('Source');
    expect(within(wizard).queryByRole('button', { name: 'Back' })).toBeNull();
    const next = () => within(wizard).getByRole('button', { name: /^(Next|Preview)$/ }) as HTMLButtonElement;
    expect(next().disabled).toBe(true);
    await chooseSource(user);
    expect(step()).toBe('Targets');
    expect(next().disabled).toBe(true);
    await user.click(screen.getByRole('checkbox', { name: 'Bob Durand' }));
    expect(next().disabled).toBe(false);
    await user.click(next());
    expect(step()).toBe('What to copy');
    expect(next().disabled).toBe(true);
    await user.click(screen.getByRole('radio', { name: /^Replace/ }));
    expect(next().disabled).toBe(false);
    await user.click(screen.getByRole('checkbox', { name: 'Permissions' }));
    expect(next().disabled).toBe(true);
    await user.click(screen.getByRole('checkbox', { name: 'Permissions' }));
    await user.click(within(wizard).getByRole('button', { name: 'Back' }));
    expect(step()).toBe('Targets');
    expect((screen.getByRole('checkbox', { name: 'Bob Durand' }) as HTMLInputElement).checked).toBe(true);
    await user.click(next());
    await user.click(next());
    expect(step()).toBe('Scope translation');
    expect(within(wizard).getByRole('listitem', { current: 'step' }).textContent).toContain('4.');
    expectNoUntranslatedText(wizard);
  });

  it('UIF-U-105 targets from users and groups with member counts and exclusions', async () => {
    const h = await render();
    const user = userEvent.setup();
    await chooseSource(user);
    expect(screen.getByRole('checkbox', { name: named('Operators (2 members)') })).toBeTruthy();
    expect(screen.getByRole('checkbox', { name: named('Guards (no members)') })).toBeTruthy();
    // The source is not a target.
    expect(screen.queryByRole('checkbox', { name: 'Operator template' })).toBeNull();
    const administrators = screen.getByRole('checkbox', { name: 'Leave administrators unchanged' }) as HTMLInputElement;
    const disabled = screen.getByRole('checkbox', { name: 'Leave disabled users unchanged' }) as HTMLInputElement;
    expect(administrators.checked).toBe(true);
    expect(disabled.checked).toBe(true);
    await user.click(screen.getByRole('checkbox', { name: named('Operators (2 members)') }));
    await user.type(screen.getByRole('searchbox', { name: 'Search users' }), 'adm');
    expect(screen.queryByRole('checkbox', { name: 'Bob Durand' })).toBeNull();
    await user.click(screen.getByRole('checkbox', { name: 'Administrator' }));
    await user.click(disabled);
    expect(plain(screen.getByTestId('target-count').textContent)).toBe('1 user and 1 group (2 members)');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(screen.getByRole('radio', { name: /^Merge/ }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(await screen.findByRole('button', { name: 'Preview' }));
    await screen.findByTestId('copy-preview');
    expect(previewBodies(h).at(-1)).toMatchObject({
      source: 'tpl',
      targetUsers: ['user-1'],
      targetGroups: ['g1'],
      skipAdministrators: true,
      skipDisabled: false,
    });
  });

  it('UIF-U-105 a non-administrator never targets an administrator (U8, IDN §3)', async () => {
    const h = await renderUsers({
      initialEntries: ['/config/rights-copy'],
      grants: { tpl: sourceGrants },
      routes: copyRoutes(),
      administrator: false,
    });
    const user = userEvent.setup();
    await chooseSource(user);
    expect(screen.queryByRole('checkbox', { name: 'Administrator' })).toBeNull();
    const administrators = screen.getByRole('checkbox', { name: 'Leave administrators unchanged' }) as HTMLInputElement;
    expect(administrators.checked).toBe(true);
    expect(administrators.disabled).toBe(true);
    expect(screen.getByTestId('administrators-hidden').textContent).toBe(
      'Administrators and break-glass accounts are left out: only an administrator changes them.',
    );
    await user.click(screen.getByRole('checkbox', { name: named('Operators (2 members)') }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(screen.getByRole('radio', { name: /^Merge/ }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(await screen.findByRole('button', { name: 'Preview' }));
    await screen.findByTestId('copy-preview');
    expect(previewBodies(h).at(-1)).toMatchObject({ targetGroups: ['g1'], skipAdministrators: true });
  });

  it('UIF-U-106 what/mode explanations', async () => {
    const h = await render();
    const user = userEvent.setup();
    await chooseSource(user);
    await user.click(screen.getByRole('checkbox', { name: 'Alice Martin' }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(screen.getByTestId('mode-explanation-replace').textContent).toContain('exactly what the source has');
    expect(screen.getByTestId('mode-explanation-merge').textContent).toContain('nothing is removed');
    expect(screen.getByTestId('mode-explanation-remove').textContent).toContain('taken away');
    expect((screen.getByRole('checkbox', { name: 'Permissions' }) as HTMLInputElement).checked).toBe(true);
    await user.click(screen.getByRole('checkbox', { name: 'Group memberships' }));
    await user.click(screen.getByRole('checkbox', { name: 'Permissions' }));
    await user.click(screen.getByRole('radio', { name: /^Remove/ }));
    // Without permissions there is no scope to translate: the next step is the preview.
    await user.click(screen.getByRole('button', { name: 'Preview' }));
    await screen.findByTestId('copy-preview');
    expect(previewBodies(h).at(-1)).toMatchObject({ what: ['groupMemberships'], mode: 'remove' });
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-107 scope translation table: keep/map, unmapped listed', async () => {
    const h = await render();
    const user = userEvent.setup();
    await chooseSource(user);
    await user.click(screen.getByRole('checkbox', { name: 'Alice Martin' }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(screen.getByRole('radio', { name: /^Merge/ }));
    await user.click(screen.getByRole('button', { name: 'Next' }));
    const table = await screen.findByTestId('scope-translation');
    await within(table).findByText('Campus › Building A');
    expect(plain(within(screen.getByTestId('reference-bldg')).getAllByRole('cell')[0]?.textContent)).toBe('Location');
    expect(within(screen.getByTestId('reference-t-cam')).getByText('Camera')).toBeTruthy();
    expect(plain(screen.getByTestId('unmapped').textContent)).toContain('2 references are kept as is:');

    await user.selectOptions(
      within(table).getByRole('combobox', { name: named('Map Campus › Building A to') }),
      'store',
    );
    const unmapped = screen.getByTestId('unmapped');
    expect(plain(unmapped.textContent)).toContain('1 reference is kept as is:');
    expect(within(unmapped).getByText('Camera')).toBeTruthy();
    expect(within(unmapped).queryByText('Campus › Building A')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Preview' }));
    await screen.findByTestId('copy-preview');
    expect(previewBodies(h).at(-1)?.scopeTranslation).toEqual([{ kind: 'location', from: 'bldg', to: 'store' }]);
  });

  it('UIF-U-108 preview totals, warnings, per-target diffs (sign + word, no colour of a state)', async () => {
    await render();
    const user = userEvent.setup();
    await toPreview(user);
    expect(plain(screen.getByTestId('preview-totals').textContent)).toBe(
      '1 user change: 2 added, 1 removed, 1 changed.',
    );
    expect(plain(screen.getByTestId('warnings').textContent)).toBe(
      '1 users gain the sensitive permission config.rights.edit.',
    );
    const target = screen.getByTestId('target-u2');
    await user.click(within(target).getByText('Alice Martin'));
    const signs = new Set<string | undefined>();
    for (const kind of ['Added', 'Removed', 'Changed']) {
      const line = target.querySelector(`[data-diff="${kind}"]`);
      expect(line?.textContent).toContain(kind);
      // A sign of its own, and nothing on the line has the colour of a state.
      signs.add(line?.querySelector('svg')?.innerHTML);
      expect(line?.outerHTML).not.toContain('wp-state');
    }
    expect(signs.size).toBe(3);
    expect(signs.has(undefined)).toBe(false);
    expect(plain(target.querySelector('[data-diff="Changed"]')?.textContent)).toContain('Locations: Campus › Store');
    expect(plain(target.querySelector('[data-diff="field"]')?.textContent)).toBe('Language: en → fr');
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-109 preview skipped grants and targets with reasons', async () => {
    await render();
    const user = userEvent.setup();
    await toPreview(user);
    const target = screen.getByTestId('target-u2');
    expect(plain(within(target).getByTestId('skipped-grants').textContent)).toBe(
      'Edit rights is not copied: You cannot grant this permission yourself.',
    );
    const skipped = screen.getByTestId('skipped-targets');
    expect(plain(skipped.textContent)).toContain('Administrator: Administrators are not changed.');
    expect(screen.queryByTestId('target-user-1')).toBeNull();
  });

  it('UIF-U-110 preview expiry countdown and re-preview', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true, toFake: ['Date', 'setInterval', 'clearInterval'] });
    const h = await render();
    const user = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
    await toPreview(user);
    expect(plain(screen.getByTestId('preview-countdown').textContent)).toMatch(/valid for 1[45]:\d\d\./);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5 * 60_000);
    });
    expect(plain(screen.getByTestId('preview-countdown').textContent)).toMatch(/valid for (9|10):\d\d\./);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10 * 60_000 + 1000);
    });
    expect(plain(screen.getByTestId('preview-countdown').textContent)).toContain('The preview has expired');
    expect((screen.getByRole('button', { name: 'Next' }) as HTMLButtonElement).disabled).toBe(true);
    const before = previewBodies(h).length;
    await user.click(screen.getByRole('button', { name: 'Preview again' }));
    await waitFor(() => {
      expect(previewBodies(h).length).toBe(before + 1);
    });
    await waitFor(() => {
      expect(plain(screen.getByTestId('preview-countdown').textContent)).toMatch(/valid for 1[45]:\d\d\./);
    });
    expect((screen.getByRole('button', { name: 'Next' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('UIF-U-111 apply with reason → operation link; stale preview error handled', async () => {
    let stale = true;
    const h = await render({
      'POST /api/v1/rights-copy/apply': () => {
        if (stale) {
          stale = false;
          return problem(409, 'rights.copy.stale_preview', { args: { users: 1 } });
        }
        return operation('op-9');
      },
    });
    const user = userEvent.setup();
    await toPreview(user);
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(step()).toBe('Apply');
    const apply = screen.getByRole('button', { name: 'Apply the copy' }) as HTMLButtonElement;
    expect(apply.disabled).toBe(true);
    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'Night shift starts');
    await user.click(apply);
    expect(plain((await screen.findByTestId('config-error')).textContent)).toContain(
      'The rights of 1 users changed since the preview: preview again.',
    );
    const previews = previewBodies(h).length;
    await user.click(screen.getByRole('button', { name: 'Preview again' }));
    await screen.findByTestId('copy-preview');
    expect(previewBodies(h).length).toBe(previews + 1);
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(screen.getByRole('button', { name: 'Apply the copy' }));
    const result = await screen.findByTestId('copy-result');
    expect(plain(result.textContent)).toContain('The rights of 1 user were copied.');
    expect(within(result).getByText('See it in the history').closest('a')?.getAttribute('href')).toBe(
      '/config/rights-copy?tab=history&operation=op-9',
    );
    const applied = h.server.requests.filter((r) => r.url.pathname === '/api/v1/rights-copy/apply');
    expect(applied.at(-1)?.body).toEqual({ previewId: 'p1', reason: 'Night shift starts' });
  });

  it('UIF-U-111 a copy that needs approval links to its draft', async () => {
    await render({
      'POST /api/v1/rights-copy/apply': () => json(operation('op-9', { awaitingDraft: 'd-7' }), 202),
    });
    const user = userEvent.setup();
    await toPreview(user);
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'Needs approval');
    await user.click(screen.getByRole('button', { name: 'Apply the copy' }));
    const result = await screen.findByTestId('copy-result');
    expect(result.textContent).toContain('The copy waits for approval.');
    expect(within(result).getByText('Open the draft').closest('a')?.getAttribute('href')).toBe('/config/drafts/d-7');
  });
});

describe('rights copy history and comparison', () => {
  it('UIF-U-112 history undo and re-apply', async () => {
    const h = await render(
      {
        'POST /api/v1/rights-copy/operations/{id}/undo': ({ params }) =>
          operation(`undo-${params['id'] ?? ''}`, { undoOf: params['id'] ?? null }),
        'POST /api/v1/rights-copy/operations/{id}/reapply-preview': () => previewOf({ previewId: 'p-re' }),
      },
      '/config/rights-copy?tab=history&operation=op-1',
    );
    const history = await screen.findByTestId('rights-copy-history');
    const row = await within(history).findByTestId('operation-op-1');
    expect(row.getAttribute('aria-current')).toBe('true');
    expect(plain(row.textContent)).toContain('Operator template');
    expect(within(screen.getByTestId('operation-op-0')).getByTestId('undone').textContent).toBe('Undone');
    expect(within(screen.getByTestId('operation-op-0')).queryByRole('button')).toBeNull();
    const user = userEvent.setup();
    await user.click(within(row).getByRole('button', { name: 'Undo' }));
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/rights-copy/operations/op-1/undo')).toBe(true);
    });

    await user.click(within(row).getByRole('button', { name: 'Re-apply' }));
    const wizard = await screen.findByTestId('rights-copy-wizard');
    expect(step()).toBe('Preview');
    expect(within(wizard).getByTestId('copy-preview')).toBeTruthy();
    expect(within(wizard).queryByRole('button', { name: 'Back' })).toBeNull();
    await user.click(within(wizard).getByRole('button', { name: 'Preview again' }));
    await waitFor(() => {
      expect(
        h.server.requests.filter((r) => r.url.pathname === '/api/v1/rights-copy/operations/op-1/reapply-preview')
          .length,
      ).toBe(2);
    });
    expect(previewBodies(h)).toEqual([]);
  });

  it('UIF-U-113 compare users grouped', async () => {
    const h = await render(
      {
        'GET /api/v1/rights-copy/compare': () => ({
          a: 'u2',
          b: 'u3',
          families: [
            {
              family: 'operation.devices',
              permissions: [
                {
                  permission: 'operate.devices.view',
                  kind: 'Identical',
                  a: [grant('1', 'operate.devices.view')],
                  b: [grant('2', 'operate.devices.view')],
                },
              ],
            },
            {
              family: 'operation.alarms',
              permissions: [
                { permission: 'alarms.acknowledge', kind: 'OnlyInA', a: [grant('3', 'alarms.acknowledge')], b: [] },
                {
                  permission: 'alarms.view',
                  kind: 'Different',
                  a: [grant('4', 'alarms.view')],
                  b: [grant('5', 'alarms.view', { scope: { everything: false, locations: ['store'] } })],
                },
              ],
            },
            {
              family: 'administration',
              permissions: [
                { permission: 'admin.audit.view', kind: 'OnlyInB', a: [], b: [grant('6', 'admin.audit.view')] },
              ],
            },
          ],
          fields: [],
        }),
      },
      '/config/rights-copy?tab=compare',
    );
    const compare = await screen.findByTestId('compare-users');
    const user = userEvent.setup();
    const [a, b] = within(compare).getAllByRole('combobox');
    await waitFor(() => {
      expect(within(a ?? compare).getAllByRole('option').length).toBeGreaterThan(1);
    });
    await user.selectOptions(a ?? compare, 'u2');
    await user.selectOptions(b ?? compare, 'u3');
    const groups = await within(compare).findAllByRole('group');
    expect(groups.length).toBeGreaterThan(0);
    const order = [...compare.querySelectorAll('details')].map((d) => d.getAttribute('data-testid'));
    expect(order).toEqual([
      'compare-group-OnlyInA',
      'compare-group-OnlyInB',
      'compare-group-Different',
      'compare-group-Identical',
    ]);
    expect((screen.getByTestId('compare-group-Identical') as HTMLDetailsElement).open).toBe(false);
    expect((screen.getByTestId('compare-group-Different') as HTMLDetailsElement).open).toBe(true);
    expect(plain(screen.getByTestId('compare-group-OnlyInA').querySelector('summary')?.textContent)).toBe(
      'Only user A (1)',
    );
    expect(plain(screen.getByTestId('compare-alarms.view').textContent)).toContain('Locations: Campus › Store');
    expect(h.server.requests.some((r) => r.url.search === '?a=u2&b=u3')).toBe(true);
    expectNoUntranslatedText(compare);
  });
});
