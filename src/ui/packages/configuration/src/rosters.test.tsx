import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, problem, type HarnessOptions } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it, vi } from 'vitest';
import {
  addDays,
  movePlan,
  planRange,
  swapEntry,
  type DutyPerson,
  type DutyPlan,
  type OnDuty,
  type RosterRecord,
} from './notifications/rosters.ts';
import { draftOf, renderConfig, type ConfigOptions } from './test-support/fixtures.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const both = ['config.notifications.view', 'config.notifications.edit'];

const night = { days: ['friday' as const, 'saturday' as const], start: '20:00:00', end: '08:00:00' };
const guards: RosterRecord = {
  id: 'r1',
  version: 3,
  name: 'Guards',
  timeZone: 'Asia/Tokyo',
  entries: [{ order: 10, ranges: [night], recipients: [{ user: 'u1' }, { contact: 'c1' }] }],
  fallback: [{ user: 'u2' }],
};
const person = (name: string | null, reachable = true): DutyPerson => ({ kind: 'user', id: name, name, reachable });
const [ada, bob, eve] = [person('Ada'), person('Bob', false), person('Eve')];

async function open(
  path: string,
  options: {
    roster?: RosterRecord;
    permissions?: string[];
    duty?: OnDuty;
    refuse?: () => Response;
    routes?: HarnessOptions['routes'];
    draft?: ConfigOptions['draft'];
  } = {},
) {
  const saves: { version: string | null; body: Record<string, unknown> }[] = [];
  const asked: string[] = [];
  let roster = options.roster ?? guards;
  await renderConfig({
    registry: true,
    permissions: options.permissions ?? both,
    initialEntries: [path],
    ...(options.draft === undefined ? {} : { draft: options.draft }),
    routes: {
      'GET /api/v1/notification-channels': () => ({ items: [] }),
      'GET /api/v1/notification-contacts': () => ({ items: [{ id: 'c1', name: 'Security firm' }] }),
      'GET /api/v1/users': () => ({ items: [{ id: 'u3', displayName: 'Sam' }], total: 1 }),
      'GET /api/v1/users/{id}': ({ params }) => ({
        id: params['id'],
        displayName: params['id'] === 'u1' ? 'Ada' : 'Eve',
      }),
      'GET /api/v1/rosters': () => ({ items: [roster] }),
      'GET /api/v1/rosters/{id}': () => roster,
      'GET /api/v1/rosters/{id}/on-duty': () => options.duty ?? { onDuty: [ada], fallback: [eve], usesFallback: false },
      'GET /api/v1/rosters/{id}/plan': ({ request }): DutyPlan => {
        const query = new URL(request.url).searchParams;
        const [from, to] = [query.get('from') ?? '', query.get('to') ?? ''];
        asked.push(`${from}..${to}`);
        const days = [];
        for (let date = from; date <= to; date = addDays(date, 1)) {
          // Midnight in Tokyo is 15:00 UTC of the day before.
          const [start, noon, end] = [`${addDays(date, -1)}T15:00:00Z`, `${date}T03:00:00Z`, `${date}T15:00:00Z`];
          days.push({
            date,
            spans:
              date === '2026-12-18'
                ? [
                    { from: start, to: noon, onDuty: [ada], usesFallback: false },
                    { from: noon, to: end, onDuty: [bob], usesFallback: true },
                  ]
                : [{ from: start, to: end, onDuty: [], usesFallback: true }],
          });
        }
        return { timeZone: 'Asia/Tokyo', fallback: [eve], days };
      },
      'PUT /api/v1/rosters/{id}': ({ body, request }) => {
        saves.push({ version: request.headers.get('If-Match'), body: body as Record<string, unknown> });
        if (options.refuse !== undefined) {
          return options.refuse();
        }
        roster = { ...roster, ...(body as object), version: roster.version + 1 };
        return json(roster);
      },
      ...options.routes,
    },
  });
  return { saves, asked, user: userEvent.setup() };
}

const save = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });

describe('on-call rosters', () => {
  it('UIF-U-168 the list says who is on duty now, and when only the fallback is left', async () => {
    await open('/config/notifications', { duty: { onDuty: [bob], fallback: [eve], usesFallback: true } });
    const row = await screen.findByTestId('roster-r1');
    await waitFor(() => {
      expect(plain(row.textContent)).toContain('Bob (cannot be reached)Only the fallback: Eve');
    });
    expect(within(row).getByRole('link', { name: 'Guards' })).toBeTruthy();
    // As for alarm rules, a new one is made in a draft.
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'New roster' }).disabled).toBe(true);
    expectNoUntranslatedText(row);
  });

  it('UIF-U-168 who may only look finds no way to change a roster', async () => {
    const { user } = await open('/config/notifications', { permissions: ['config.notifications.view'] });
    await screen.findByTestId('roster-r1');
    expect(screen.queryByRole('button', { name: 'New roster' })).toBeNull();
    await user.click(screen.getByRole('link', { name: 'Guards' }));
    const name = await screen.findByLabelText<HTMLInputElement>('Name');
    await waitFor(() => {
      expect(name.value).toBe('Guards');
    });
    expect(name.closest('fieldset')?.disabled).toBe(true);
  });

  it('UIF-U-169 people, hours, dates and the fallback are changed and saved against the version read', async () => {
    const { user, saves } = await open('/config/notifications/rosters/r1');
    const entry = await screen.findByTestId('entry-0');
    await waitFor(() => {
      expect(plain(within(entry).getByTestId('entry-0-people').textContent)).toMatch(/Ada.*Security firm/);
    });
    expect(within(entry).getByText('Ends on the next day.')).toBeTruthy();
    await user.type(within(entry).getByRole('searchbox'), 'Sam');
    await user.click(await within(entry).findByRole('button', { name: /Sam/ }));
    await user.click(within(entry).getByRole('checkbox', { name: 'Sun' }));
    const end = within(entry).getByLabelText('To');
    await user.clear(end);
    await user.type(end, '22:30');
    expect(within(entry).queryByText('Ends on the next day.')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Add entry' }));
    expect(within(screen.getByTestId('entry-1')).getByLabelText<HTMLInputElement>('Order').value).toBe('20');
    await user.click(within(screen.getByTestId('entry-1')).getByRole('button', { name: 'Remove entry' }));
    expectNoUntranslatedText(screen.getByTestId('object-editor'));
    await user.click(save());
    await waitFor(() => {
      expect(saves).toEqual([
        {
          version: '"3"',
          body: {
            name: 'Guards',
            timeZone: 'Asia/Tokyo',
            entries: [
              {
                order: 10,
                ranges: [{ days: ['friday', 'saturday', 'sunday'], start: '20:00:00', end: '22:30:00' }],
                recipients: [{ user: 'u1' }, { contact: 'c1' }, { user: 'u3' }],
              },
            ],
            fallback: [{ user: 'u2' }],
          },
        },
      ]);
    });
  });

  it('UIF-U-242 with a draft open the days of the shifts are shown, and ticking one keeps the others', async () => {
    const draft = draftOf();
    const { version, name, timeZone, entries, fallback } = guards;
    const content = { name, timeZone, entries, fallback };
    let written: unknown;
    const { user } = await open('/config/notifications/rosters/r1', {
      draft,
      routes: {
        'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': () => ({
          source: 'live',
          document: { content, version },
          liveVersion: version,
        }),
        'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
          const { ref, operation, content } = body as {
            ref: { type: string; id: string };
            operation: 'update';
            content: object;
          };
          written = content;
          const entry = {
            entryId: 'e1',
            ref,
            operation,
            baseVersion: version,
            updatedAt: '2026-12-17T10:00:00Z',
            content,
          };
          return { draft: draftOf({ version: 5, entries: [entry] }), entry, problems: [] };
        },
      },
    });
    const entry = await screen.findByTestId('entry-0');
    const ticked = () =>
      within(entry)
        .getAllByRole<HTMLInputElement>('checkbox')
        .filter((box) => box.checked)
        .map((box) => box.closest('label')?.textContent);
    await waitFor(() => {
      expect(ticked()).toEqual(['Fri', 'Sat']);
    });
    await user.click(within(entry).getByRole('checkbox', { name: 'Sun' }));
    await user.click(save());
    await waitFor(() => {
      expect(written).toMatchObject({ entries: [{ ranges: [{ ...night, days: ['friday', 'saturday', 'sunday'] }] }] });
    });
  });

  it('UIF-U-170 a swap is an entry with the date before all others, with the hours that begin on that day', async () => {
    const swap = swapEntry(guards.entries, '2026-12-18');
    expect(swap).toMatchObject({ order: 0, from: '2026-12-18', to: '2026-12-18', recipients: [] });
    expect(swap.ranges?.map((r) => `${r.start}-${r.end}`)).toEqual(['20:00:00-08:00:00']);
    expect(swapEntry(guards.entries, '2026-12-17').ranges).toBeUndefined();
    expect(swapEntry([...guards.entries, swap], '2026-12-19').order).toBe(-1);

    const { user, saves } = await open('/config/notifications/rosters/r1?swap=2026-12-18');
    const entry = await screen.findByTestId('entry-1');
    expect(plain(within(entry).getByRole('heading').textContent)).toBe('Entry 2: swap');
    expect(within(entry).getByLabelText<HTMLInputElement>('First day').value).toBe('2026-12-18');
    await user.type(within(entry).getByRole('searchbox'), 'Sam');
    await user.click(await within(entry).findByRole('button', { name: /Sam/ }));
    await user.click(save());
    await waitFor(() => {
      expect(saves).toHaveLength(1);
    });
    expect((saves[0]?.body['entries'] as unknown[])[1]).toEqual({ ...swap, recipients: [{ user: 'u3' }] });
    // Saved, it is not added a second time.
    await screen.findByText('Saved and published.');
    expect(screen.queryByTestId('entry-2')).toBeNull();
  });

  it('UIF-U-171 the plan of a month and a week shows the gaps, in the time zone of the roster', async () => {
    vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-17T16:00:00Z') });
    try {
      const { user, asked } = await open('/config/notifications/rosters/r1/plan');
      const day = await screen.findByTestId('day-2026-12-18');
      const spans = within(within(day).getByRole('list')).getAllByRole('listitem');
      expect(spans.map((s) => [plain(s.textContent).replace(/\u202f/g, ' '), s.dataset['gap']])).toEqual([
        ['12:00 AM – 12:00 PMAda', 'false'],
        ['12:00 PM – 12:00 AMBob (cannot be reached)Only the fallback', 'true'],
      ]);
      // In Tokyo the 18th has begun already.
      expect(day.getAttribute('aria-current')).toBe('date');
      expect(plain(screen.getByTestId('day-2026-12-19').textContent)).toContain('All dayOnly the fallback');
      expect(within(day).getByRole('link').getAttribute('aria-label')).toMatch(/^Swap on .*December 18/);
      expectNoUntranslatedText(screen.getByTestId('plan'));

      const { from, to } = planRange('month', '2026-12-17', 0);
      expect([from, to]).toEqual(['2026-11-30', '2027-01-03']);
      expect(planRange('month', '2026-12-17', 6)).toEqual({ from: '2026-11-29', to: '2027-01-02' });
      expect(planRange('week', '2026-12-20', 0)).toEqual({ from: '2026-12-14', to: '2026-12-20' });
      expect(movePlan('month', '2026-03-31', -1)).toBe('2026-02-01');

      await user.click(screen.getByRole('radio', { name: 'Week' }));
      await user.click(screen.getByRole('button', { name: 'Later' }));
      await waitFor(() => {
        expect(asked).toHaveLength(3);
      });
      const [start = '', end = ''] = (asked[2] ?? '').split('..');
      expect(addDays(start, 6)).toBe(end);
      expect(start > '2026-12-19' && start < '2026-12-25').toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIF-U-172 what the service refuses stands at its field in words', async () => {
    const refused = (path: string, reason: string) => ({
      path,
      code: 'notifications.roster.invalid',
      args: { reason },
    });
    const { user } = await open('/config/notifications/rosters/r1', {
      refuse: () =>
        problem(400, 'notifications.roster.invalid', {
          errors: [refused('/entries/0/recipients/1', 'recipient'), refused('/fallback', 'no_usable_address')],
        }),
    });
    const name = await screen.findByLabelText('Name');
    await waitFor(() => {
      expect((name as HTMLInputElement).value).toBe('Guards');
    });
    await user.type(name, ' 2');
    await user.click(save());
    expect(
      await within(screen.getByTestId('entry-0')).findByText(
        'Somebody here does not exist any more, or cannot be named here.',
      ),
    ).toBeTruthy();
    expect(screen.getByText(/at least one needs a verified address/)).toBeTruthy();
    expect(screen.getByTestId('config-error').textContent).toContain(
      'The on-call roster is invalid. Check the marked fields.',
    );
  });
});
