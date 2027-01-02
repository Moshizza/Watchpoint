import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import type { Permission, Schema } from './api.ts';
import { StaffPages } from './staff/StaffPages.tsx';
import { draft, requestRow, reviewed, site } from './test/examples.ts';
import { customer, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

afterEach(cleanup);

const reads: Permission[] = ['readSites', 'readLicences', 'readRequests'];
const reviewer = {
  ...customer([...reads, 'reviewRequests', 'issueLicences'], ['staff.licensing']),
  organisationId: null,
};
type Team = NonNullable<Schema['RequestView']['team']>;
const withTeam = (team: Partial<Team>, view: Partial<Schema['RequestView']> = {}) => ({
  ...reviewed,
  ...view,
  team: { ...reviewed.team, ...team },
});

/** A portal with one request that the test may change; a change of it answers with nothing. */
function portalWith(view: unknown, answers: Parameters<typeof fakePortal>[0] = {}) {
  const now = { view };
  const fake = fakePortal({
    'GET /api/v1/requests/r-1/review': () => json(now.view),
    'GET /api/v1/installations/inst-1': () => json(site),
    'POST /api/v1/requests/r-1/draft': () => json(draft),
    ...answers,
  });
  fake.portal.signIn(reviewer);
  return { ...fake, now };
}
const open = async (fake: ReturnType<typeof portalWith>) => show(<StaffPages />, fake, { at: '/requests/r-1' });
const press = async (name: string | RegExp) => userEvent.click(await screen.findByRole('button', { name }));
/** Without the marks that keep a name in its direction. */
const plain = (text: string) => text.replace(/[\u2066-\u2069]/g, '').trim();
const cells = (row: HTMLElement | null) =>
  [...((row as HTMLTableRowElement | null)?.cells ?? [])].map((cell) => plain(cell.textContent));
const rowOf = async (table: string, first: string) => {
  const region = await screen.findByRole('region', { name: table });
  return cells(within(region).getByRole('cell', { name: first }).closest('tr'));
};
const last = (fake: ReturnType<typeof portalWith>) =>
  fake.portal
    .changes()
    .filter((call) => !call.to.endsWith('/draft'))
    .at(-1);

describe('the licensing team', () => {
  it('LPT-U-059 the queue: what waits, who took it, what is late, and other filters', async () => {
    const row = (id: string, change: object) => ({ ...requestRow, id, ...change });
    const fake = portalWith(null, {
      'GET /api/v1/requests': () =>
        json([
          row('r-1', { work: { assignedTo: null, firstApproval: false, dueAt: '2020-01-01T00:00:00Z' } }),
          row('r-2', {
            siteName: 'Branch',
            status: 'inReview',
            work: { assignedTo: 'Nadia', firstApproval: true, dueAt: '2099-01-01T00:00:00Z' },
          }),
        ]),
    });
    await show(<StaffPages />, fake);
    const late = cells((await screen.findByRole('cell', { name: 'Head office' })).closest('tr'));
    expect(late.slice(1, 6)).toEqual(['Head office', 'Bank', 'Renewal', 'Received', '–']);
    expect(late[6]).toContain('Late');
    const other = cells(screen.getByRole('cell', { name: 'Branch' }).closest('tr'));
    expect(other[4]).toContain('Second person needed');
    expect(other[5]).toBe('Nadia');
    expect(other[6]).not.toContain('Late');

    await userEvent.selectOptions(screen.getByLabelText('Show'), 'What I took');
    await userEvent.selectOptions(screen.getByLabelText('Show'), 'Rejected');
    await waitFor(() =>
      expect(fake.portal.calls.map((call) => call.to).filter((to) => to.includes('/requests?'))).toEqual([
        'GET /api/v1/requests?open=true',
        'GET /api/v1/requests?mine=true',
        'GET /api/v1/requests?status=rejected',
      ]),
    );
  });

  it('LPT-U-060 what the site uses, has and would get; what is too little stands out', async () => {
    await open(portalWith(reviewed));
    await screen.findByText('It has now');
    expect(await rowOf('Use and licence', 'Device units')).toEqual(['Device units', '12.5', '1,600', '10 Not enough']);
    expect(await rowOf('Use and licence', 'Web seats')).toEqual(['Web seats', '1', 'Unlimited', 'Unlimited']);
    expect(await rowOf('Use and licence', 'Desktop seats')).toEqual(['Desktop seats', '2', '8', '8']);
  });

  it('LPT-U-139 what the site did not know is said, and stands out nowhere', async () => {
    const known = { ...reviewed.usage, remoteHosts: undefined, features: undefined };
    await open(portalWith(withTeam({}, { usage: known })));
    await screen.findByText('It has now');
    for (const name of ['Remote hosts', 'Functions']) {
      const row = await rowOf('Use and licence', name);
      expect(row[1]).toBe('Not known');
      expect(row.join(' ')).not.toContain('Not enough');
    }
  });

  it('LPT-U-061 what is unusual is said first, in words', async () => {
    const checks: Team['checks'] = [
      { kind: 'usageAboveOrder', values: ['deviceUnits', 'int.salto'] },
      { kind: 'hardwareElsewhere', values: ['inst-7'] },
      { kind: 'countryNotInOrder', values: ['DE'] },
    ];
    await open(portalWith(withTeam({ checks })));
    const part = await screen.findByRole('region', { name: 'Look at this first' });
    expect(
      within(part)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual([
      'The site uses more than was ordered: Device units, int.salto',
      'The same hardware has a licence at another site: inst-7',
      'The order is not for this country: Germany',
    ]);
    expect(within(part).getByRole('link').getAttribute('href')).toBe('/sites/inst-7');
  });

  it('LPT-U-062 the draft follows the chosen lines and tells what changes', async () => {
    const fake = portalWith(reviewed);
    await open(fake);
    // The parts that the site has already are chosen.
    expect(await rowOf('What changes', 'Kind of licence')).toEqual(['Kind of licence', 'Subscription', 'Perpetual']);
    expect(await rowOf('What changes', 'Hardware of a server')).toEqual([
      'Hardware of a server',
      'node-1',
      '4/5 parts are the same',
    ]);
    await userEvent.click(screen.getByLabelText('Device units: 100'));
    await userEvent.selectOptions(screen.getByLabelText('Tied to'), 'Regular check-ins with the portal');
    await waitFor(() =>
      expect(fake.portal.calls.filter((call) => call.to.endsWith('/draft')).map((call) => call.body)).toEqual([
        { lines: ['l-1'], type: 'hardwareBound' },
        { lines: ['l-1', 'l-2'], type: 'hardwareBound' },
        { lines: ['l-1', 'l-2'], type: 'onlineValidated' },
      ]),
    );
  });

  it('LPT-U-063 a request is taken and approved with its lines; a new key only after a question', async () => {
    const waiting = { ...reviewed, revision: 0, request: { ...reviewed.request, status: 'submitted' } };
    const fake = portalWith(waiting, {
      'POST /api/v1/requests/r-1/assign': () => {
        fake.now.view = withTeam({ checks: [{ kind: 'otherKey', values: [] }] });
        return nothing();
      },
      'POST /api/v1/requests/r-1/approve': () => {
        fake.now.view = {
          ...withTeam({ decidedBy: 'Amina', licence: draft }),
          request: { ...reviewed.request, status: 'issued' },
        };
        return nothing();
      },
    });
    await open(fake);
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    await press('Take this request');
    expect(last(fake)).toMatchObject({ to: 'POST /api/v1/requests/r-1/assign', body: { revision: 0 } });

    await screen.findByRole('region', { name: 'What changes' });
    const approve = await screen.findByRole<HTMLButtonElement>('button', { name: 'Approve' });
    expect(approve.disabled).toBe(true);
    await userEvent.click(screen.getByLabelText(/the new key is theirs/));
    await userEvent.click(approve);
    expect(await screen.findByText('Licence issued')).toBeTruthy();
    expect(last(fake)?.body).toEqual({ revision: 1, lines: ['l-1'], type: 'hardwareBound', registerNewKey: true });
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    // Decided: what the site had before is only in the changes.
    expect(await rowOf('Use and licence', 'Device units')).toHaveLength(3);
  });

  it('LPT-U-064 the second person gets the lines of the first one and is told why', async () => {
    const lines = reviewed.team?.lines.map((line) => ({ ...line, chosen: line.id === 'l-2' })) ?? [];
    const fake = portalWith(withTeam({ firstApprovedBy: 'Karim', lines, type: 'onlineValidated' }), {
      'POST /api/v1/requests/r-1/approve': () => refuse(403, 'portal.request.own_order'),
    });
    await open(fake);
    expect(plain((await screen.findByText(/approved the lines below/)).textContent)).toMatch(/^Karim approved/);
    await screen.findByRole('region', { name: 'What changes' });
    await press('Approve');
    expect((await screen.findByRole('alert')).textContent).toContain('cannot approve');
    expect(last(fake)?.body).toEqual({ revision: 1, lines: ['l-2'], type: 'onlineValidated', registerNewKey: false });
  });

  it('LPT-U-065 a request without a licence needs a message, and a change by somebody else is said', async () => {
    const fake = portalWith(reviewed, {
      'POST /api/v1/requests/r-1/reject': () => refuse(409, 'portal.conflict'),
      'POST /api/v1/requests/r-1/correction': () => {
        fake.now.view = {
          ...reviewed,
          request: { ...reviewed.request, status: 'needsCorrection' },
          message: 'Country?',
        };
        return nothing();
      },
    });
    await open(fake);
    expect((await screen.findByRole<HTMLButtonElement>('button', { name: 'Reject' })).disabled).toBe(true);
    await userEvent.type(screen.getByLabelText('Message to the customer'), 'Country?');
    await press('Reject');
    expect((await screen.findByRole('alert')).textContent).toContain('changed in the meantime');
    await press('Ask for a correction');
    expect(await screen.findByText('Correction needed')).toBeTruthy();
    expect(last(fake)?.body).toEqual({ revision: 1, message: 'Country?' });
    expect(screen.getByText('Country?')).toBeTruthy();
  });

  it('LPT-U-066 an approved request waits for its signature; a licence is taken back with a reason', async () => {
    const fake = portalWith(
      { ...withTeam({ licence: draft }), request: { ...reviewed.request, status: 'approved' } },
      {
        'POST /api/v1/requests/r-1/issue': () => refuse(503, 'portal.signer.unavailable'),
        'GET /api/v1/licences': () =>
          json([
            {
              licenceId: 'LIC-2026-1',
              version: 2,
              installationId: 'inst-1',
              siteName: 'Head office',
              customerId: 'org-1',
              customerName: 'Bank',
              issuedAt: '2026-06-01T08:00:00Z',
              revokedAt: null,
            },
          ]),
        'GET /api/v1/requests': () => json([]),
        'POST /api/v1/licences/LIC-2026-1/revoke': () => nothing(),
      },
    );
    await open(fake);
    await press('Sign the licence');
    expect((await screen.findByRole('alert')).textContent).toContain('signing service cannot be reached');

    await userEvent.click(screen.getByRole('link', { name: 'Licences' }));
    await userEvent.click(await screen.findByRole('link', { name: 'Head office' }));
    await userEvent.click(await screen.findByRole('link', { name: 'Take the licence back' }));
    await userEvent.type(await screen.findByLabelText('Reason'), 'Not paid');
    await press('Take the licence back');
    expect(await screen.findByText('The licence was taken back.')).toBeTruthy();
    expect(last(fake)?.body).toEqual({ reason: 'Not paid' });
  });

  it('LPT-U-121 notices are closed with a remark, and a site is marked as running twice', async () => {
    const flags: Schema['FlagView'][] = [
      {
        id: 'f-1',
        installationId: 'inst-1',
        siteName: 'Head office',
        customerName: 'Bank',
        kind: 'requestWithOtherKey',
        reason: { requestId: 'r-9', sameHardware: false },
        raisedAt: '2026-12-20T08:00:00Z',
      },
      {
        id: 'f-2',
        installationId: 'inst-1',
        siteName: 'Head office',
        customerName: 'Bank',
        kind: 'checkInsTooOften',
        reason: { checkIns: [{ at: '2026-12-20T08:00:00Z', minutesAfterTheOneBefore: 3 }] },
        raisedAt: '2026-12-21T08:00:00Z',
      },
    ];
    const fake = portalWith(null, {
      'GET /api/v1/flags': () => json([...flags]),
      'POST /api/v1/flags/f-1/close': () => {
        flags.shift();
        return nothing();
      },
      'PUT /api/v1/installations/inst-1/duplicate': () => nothing(),
      'GET /api/v1/licences': () => json([]),
      'GET /api/v1/requests': () => json([]),
    });
    await show(<StaffPages />, fake, { at: '/flags' });
    const first = await screen.findByRole('region', { name: 'A request came with another key' });
    expect(within(first).getByRole('link', { name: 'Open the request' }).getAttribute('href')).toBe('/requests/r-9');
    expect(within(first).getByText('The hardware is another one too.', { exact: false })).toBeTruthy();
    expect(plain(screen.getByText(/after the one before/).textContent)).toMatch(/, 3 minutes after the one before$/);
    await userEvent.type(within(first).getByLabelText('Remark'), 'New server');
    await userEvent.click(within(first).getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'A request came with another key' })).toBeNull());
    expect(last(fake)?.body).toEqual({ remark: 'New server' });

    await userEvent.click(screen.getByRole('link', { name: 'Head office' }));
    await userEvent.type(await screen.findByLabelText('Remark'), 'Test copy');
    await press('It runs twice');
    await waitFor(() => expect(last(fake)?.body).toEqual({ duplicate: true, remark: 'Test copy' }));
  });

  it('LPT-U-122 a note stays with the team unless the person says otherwise; who only reads decides nothing', async () => {
    const fake = portalWith(
      {
        ...reviewed,
        comments: [{ at: '2026-12-24T10:00:00Z', author: 'Nadia', fromTeam: true, internal: true, text: 'Call them' }],
      },
      { 'POST /api/v1/requests/r-1/comments': () => nothing() },
    );
    await open(fake);
    expect(await screen.findByText('Note of the team')).toBeTruthy();
    await userEvent.type(screen.getByLabelText('New comment'), 'Called');
    await press('Send');
    await waitFor(() => expect(last(fake)?.body).toEqual({ text: 'Called', internal: true }));
    await userEvent.click(screen.getByLabelText('Only for the team'));
    await userEvent.type(screen.getByLabelText('New comment'), 'Which country?');
    await press('Send');
    await waitFor(() => expect(last(fake)?.body).toEqual({ text: 'Which country?', internal: false }));
    cleanup();

    fake.portal.signIn({ ...reviewer, permissions: reads });
    await open(fake);
    expect(await screen.findByText('What the site wrote')).toBeTruthy();
    for (const name of ['Take over', 'Approve', 'Reject', 'Send']) {
      expect(screen.queryByRole('button', { name })).toBeNull();
    }
    expect(screen.queryByRole('link', { name: 'Notices' })).toBeNull();
  });
});
