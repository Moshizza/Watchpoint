import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import type { Permission, Schema } from './api.ts';
import { CustomerPages } from './customers/CustomerPages.tsx';
import { StaffPages } from './staff/StaffPages.tsx';
import { order, request, reviewed, site } from './test/examples.ts';
import { customer, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

afterEach(cleanup);

const staff = (permissions: Permission[]) => ({ ...customer(permissions, ['staff.licensing']), organisationId: null });
/** Without the marks that keep a name in its direction. */
const plain = (text: string) => text.replace(/[\u2066-\u2069]/g, '').trim();
const rows = async (table: string) =>
  within(await screen.findByRole('region', { name: table }))
    .getAllByRole('row')
    .slice(1)
    .map((row) =>
      within(row)
        .getAllByRole('cell')
        .map((cell) => plain(cell.textContent)),
    );

const month = (at: string, change: Partial<Schema['MonthView']> = {}): Schema['MonthView'] => ({
  month: at,
  received: 0,
  approved: 0,
  refused: 0,
  medianHours: null,
  ...change,
});
const report: Schema['ReportView'] = {
  sites: 1203,
  editions: [
    { name: 'professional', sites: 1200 },
    { name: 'enterprise', sites: 3 },
  ],
  versions: [{ name: '1.4.0', sites: 1203 }],
  countries: [
    { name: 'MA', sites: 1100 },
    { name: null, sites: 103 },
  ],
  renewals: [
    { days: 7, sites: 0 },
    { days: 30, sites: 2 },
    { days: 90, sites: 5 },
  ],
  months: [month('2026-11-01'), month('2026-12-01', { received: 9, approved: 6, refused: 2, medianHours: 5.25 })],
};
const renewal: Schema['RenewalRow'] = {
  installationId: 'inst-1',
  siteName: 'Head office',
  customerId: 'org-1',
  customerName: 'Bank',
  licenceId: 'LIC-2026-1',
  edition: 'professional',
  model: 'subscription',
  until: '2027-01-20',
  waiting: false,
};

describe('renewals and reports', () => {
  it('LPT-U-130 the team renews a site without a new request, and goes to the review', async () => {
    let answer = () => refuse(409, 'portal.request.waiting');
    const view = { ...reviewed, uploaded: false, byTeam: true };
    const fake = fakePortal({
      'GET /api/v1/installations/inst-1': () => json(site),
      'GET /api/v1/licences': () => json([]),
      'GET /api/v1/requests': () => json([]),
      'POST /api/v1/installations/inst-1/renewal': () => answer(),
      'GET /api/v1/requests/r-1/review': () => json(view),
    });
    fake.portal.signIn(staff(['readSites', 'readRequests', 'reviewRequests']));
    await show(<StaffPages />, fake, { at: '/sites/inst-1' });
    const start = await screen.findByRole('button', { name: 'Start a renewal' });
    expect(screen.queryByRole('alert')).toBeNull();
    await userEvent.click(start);
    expect((await screen.findByRole('alert')).textContent).toContain('is being worked on already');
    answer = () => json({ requestId: 'r-1' });
    await userEvent.click(screen.getByRole('button', { name: 'Start a renewal' }));
    expect(await screen.findByText('Started by our team for a renewal')).toBeDefined();
    expect(screen.queryByText('Activation code')).toBeNull();
  });

  it('LPT-U-130 no renewal for a site without a licence or with one that was taken back, or for who only reads', async () => {
    for (const [permissions, licence] of [
      [['readSites', 'reviewRequests'], null],
      [['readSites', 'reviewRequests'], { ...site.licence, revoked: true }],
      [['readSites'], site.licence],
    ] as [Permission[], unknown][]) {
      const fake = fakePortal({ 'GET /api/v1/installations/inst-1': () => json({ ...site, licence }) });
      fake.portal.signIn(staff(permissions));
      await show(<StaffPages />, fake, { at: '/sites/inst-1' });
      expect(await screen.findByRole('heading', { name: 'Head office' })).toBeDefined();
      expect(screen.queryByRole('button', { name: 'Start a renewal' })).toBeNull();
      cleanup();
    }
  });

  it('LPT-U-130 an order leads to the site that uses it', async () => {
    const [first, ...others] = order.sites;
    const used = { ...order, sites: [{ ...first, installationId: 'inst/1' }, ...others] };
    const fake = fakePortal({ 'GET /api/v1/orders/o-1': () => json(used) });
    fake.portal.signIn(staff(['readOrders', 'readSites']));
    await show(<StaffPages />, fake, { at: '/orders/o-1' });
    const links = await screen.findAllByRole('link', { name: 'Go to the site that uses it' });
    expect(links.map((link) => link.getAttribute('href'))).toEqual(['/sites/inst%2F1']);
  });

  it('LPT-U-131 a person chooses the own e-mails; only administrators are asked about renewals', async () => {
    let saved = { renewals: true, licences: true };
    const fake = fakePortal({
      'GET /api/v1/notifications': () => json(saved),
      'PUT /api/v1/notifications': (body) => {
        saved = body as typeof saved;
        return nothing();
      },
    });
    fake.portal.signIn(customer(['readSites']));
    await show(<CustomerPages />, fake, { at: '/account' });
    const renewals = await screen.findByLabelText<HTMLInputElement>(/^Before a licence/);
    expect(renewals.checked).toBe(true);
    expect(screen.queryByRole('alert')).toBeNull();
    await userEvent.click(renewals);
    expect(fake.portal.changes()).toEqual([]);
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect((await screen.findByRole('status')).textContent).toBe('Saved.');
    expect(saved).toEqual({ renewals: false, licences: true });
    await userEvent.click(screen.getByLabelText('When a licence is ready'));
    expect(screen.queryByRole('status')).toBeNull();
    cleanup();

    fake.portal.signIn(customer(['readSites'], ['customer.user']));
    await show(<CustomerPages />, fake, { at: '/account' });
    expect(await screen.findByLabelText('When a licence is ready')).toBeDefined();
    expect(screen.queryByLabelText(/^Before a licence/)).toBeNull();
  });

  it('LPT-U-132 the reports: what ends soon, what is in use, and the months', async () => {
    const fake = fakePortal({
      'GET /api/v1/reports': () => json(report),
      'GET /api/v1/reports/renewals': () => json([renewal, { ...renewal, installationId: 'inst-2', waiting: true }]),
    });
    fake.portal.signIn(staff(['readReports', 'readSites']));
    await show(<StaffPages />, fake, { at: '/reports' });
    expect(await rows('Renewals to come')).toEqual([
      ['Head office', 'Bank', 'Professional', 'Subscription', 'Jan 20, 2027', '–'],
      ['Head office', 'Bank', 'Professional', 'Subscription', 'Jan 20, 2027', 'Waits for the team'],
    ]);
    expect(await rows('Edition')).toEqual([
      ['Professional', '1,200'],
      ['Enterprise', '3'],
    ]);
    expect(await rows('Country')).toEqual([
      ['Morocco', '1,100'],
      ['Not known', '103'],
    ]);
    expect(await rows('Requests by month')).toEqual([
      ['December 2026', '9', '6', '2', '5.3 h'],
      ['November 2026', '0', '0', '0', '–'],
    ]);
    expect(screen.getByText((text) => plain(text) === 'Sites with a licence: 1,203')).toBeDefined();
    const within90 = screen.getByRole<HTMLOptionElement>('option', { name: (name) => plain(name).includes('90') });
    expect(plain(within90.text)).toBe('90 days: 5');
    await userEvent.selectOptions(screen.getByLabelText('Ends within'), within90);
    await waitFor(() =>
      expect(fake.portal.calls.map((call) => call.to).filter((to) => to.includes('renewals'))).toEqual([
        'GET /api/v1/reports/renewals?days=30',
        'GET /api/v1/reports/renewals?days=90',
      ]),
    );
  });

  it('LPT-U-132 a customer sees who started a renewal, and who may not read reports has no such page', async () => {
    const fake = fakePortal({
      'GET /api/v1/requests/r-1/review': () => json({ ...request, uploaded: false, byTeam: true }),
    });
    fake.portal.signIn(customer(['readRequests']));
    await show(<CustomerPages />, fake, { at: '/requests/r-1' });
    expect(await screen.findByText('Started by our team for a renewal')).toBeDefined();
    cleanup();
    fake.portal.signIn(staff(['readSites']));
    await show(<StaffPages />, fake, { at: '/reports' });
    expect(await screen.findByRole('heading', { name: 'This page does not exist' })).toBeDefined();
    expect(screen.queryByRole('link', { name: 'Reports' })).toBeNull();
  });
});
