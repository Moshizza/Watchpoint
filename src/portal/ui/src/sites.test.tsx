import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import type { Permission, Schema } from './api.ts';
import { CustomerPages } from './customers/CustomerPages.tsx';
import { licenceState } from './shared/licence.ts';
import { order, request, requestRow, site } from './test/examples.ts';
import { customer, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

afterEach(cleanup);

const rights: Permission[] = ['readSites', 'readLicences', 'readRequests', 'createRequests'];
const partner = {
  ...customer([...rights, 'readOrders', 'readOrganisations'], ['partner.user']),
  organisationId: 'org-9',
};
const cells = (row: HTMLElement | null) =>
  [...((row as HTMLTableRowElement | null)?.cells ?? [])].map((c) => c.textContent);
const press = async (name: string) => userEvent.click(await screen.findByRole('button', { name }));

describe('customers and partners', () => {
  it('LPT-U-051 the sites with what their licence is worth; only a partner needs the name of the customer', async () => {
    const without = { ...site, id: 'inst-2', name: 'Branch', licence: null, lastCheckInAt: null };
    const fake = fakePortal({ 'GET /api/v1/installations': () => json([site, without]) });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake);
    const link = await screen.findByRole('link', { name: 'Head office' });
    expect(link.getAttribute('href')).toBe('/sites/inst-1');
    expect(cells(link.closest('tr'))).toEqual([
      'Head office',
      'Valid',
      'Jun 30, 2099',
      expect.stringContaining('12/20/26'),
    ]);
    expect(cells(screen.getByRole('link', { name: 'Branch' }).closest('tr'))).toEqual([
      'Branch',
      'No licence',
      '–',
      'Never',
    ]);
    expect(screen.queryByRole('link', { name: 'Orders' })).toBeNull();
    cleanup();

    fake.portal.signIn(partner);
    await show(<CustomerPages />, fake);
    expect(cells((await screen.findByRole('link', { name: 'Branch' })).closest('tr'))[1]).toBe('Bank');
    expect(screen.getByRole('link', { name: 'Orders' })).toBeTruthy();
  });

  it('LPT-U-051 a licence is over after its last day, and a perpetual one only loses its support', () => {
    const licence = site.licence;
    if (licence === null || licence === undefined) {
      throw new Error('The example has no licence.');
    }
    const at = (until: string, model: 'subscription' | 'perpetual' = 'subscription', now = '2026-06-30T23:59:59Z') =>
      licenceState({ ...licence, model, until }, Date.parse(now));
    expect(at('2026-06-30')).toBe('ends');
    expect(at('2026-06-29')).toBe('over');
    expect(at('2026-06-30', 'subscription', '2026-07-01T00:00:00Z')).toBe('over');
    expect(at('2026-09-28')).toBe('ends');
    expect(at('2026-09-29')).toBe('valid');
    expect(at('2026-06-29', 'perpetual')).toBe('supportOver');
    expect(at('2026-07-30', 'perpetual')).toBe('supportEnds');
    expect(licenceState({ ...licence, revoked: true })).toBe('revoked');
  });

  it('LPT-U-052 LPT-U-053 a site with its licence, its files and its requests; what was taken back has no file', async () => {
    const line = {
      licenceId: 'LIC-2026-1',
      installationId: 'inst-1',
      siteName: '',
      customerId: 'org-1',
      customerName: '',
    };
    const fake = fakePortal({
      'GET /api/v1/installations/inst-1': () => json({ ...site, duplicate: true }),
      'GET /api/v1/licences': () =>
        json([
          { ...line, version: 2, issuedAt: '2026-06-01T08:00:00Z', revokedAt: null },
          { ...line, version: 1, issuedAt: '2026-01-01T08:00:00Z', revokedAt: '2026-05-01T08:00:00Z' },
        ]),
      'GET /api/v1/requests': () => json([requestRow]),
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/sites/inst-1' });
    expect((await screen.findByRole('alert')).textContent).toContain('runs twice');
    expect(screen.getByText('Device units').nextSibling?.textContent).toBe('1,600');
    expect(screen.getByText('Web seats').nextSibling?.textContent).toBe('Unlimited');
    expect(screen.getByText('Country').nextSibling?.textContent).toBe('Morocco');

    const files = await screen.findByRole('region', { name: 'All licences of this site' });
    const file = within(files).getAllByRole('link');
    expect(file.map((one) => one.getAttribute('href'))).toEqual(['/api/v1/licences/LIC-2026-1/2/file']);
    expect(file[0]?.hasAttribute('download')).toBe(true);
    expect(within(files).getByText('Taken back on', { exact: false })).toBeTruthy();
    expect(await screen.findByText('Renewal')).toBeTruthy();
    expect(fake.portal.calls.map((call) => call.to)).toContain('GET /api/v1/requests?newest=true&installation=inst-1');
  });

  it('LPT-U-142 a code for messages to phones is made when it is asked for, and only where there can be one', async () => {
    const answers = [
      refuse(409, 'portal.push.no_licence'),
      json({ code: 'WPPUSH1.first', expiresAt: '2027-01-09T08:00:00Z' }),
      json({ code: 'WPPUSH1.second', expiresAt: '2027-01-10T08:00:00Z' }),
    ];
    const fake = fakePortal({
      'GET /api/v1/installations/inst-1': () => json({ ...site, pushCode: true }),
      'GET /api/v1/licences': () => json([]),
      'GET /api/v1/requests': () => json([]),
      'POST /api/v1/installations/inst-1/push-code': () => answers.shift() ?? refuse(500),
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/sites/inst-1' });
    await press('Create a code');
    expect((await screen.findByRole('alert')).textContent).toContain('no valid licence');
    await press('Create a code');
    const field = await screen.findByLabelText<HTMLTextAreaElement>('Code for messages to phones');
    expect(field.value).toBe('WPPUSH1.first');
    expect(screen.getByText('Good until', { exact: false }).textContent).toContain('1/9/27');
    expect(screen.queryByRole('alert')).toBeNull();

    await press('Copy');
    expect((await screen.findByRole('status')).textContent).toBe('Copied.');
    expect(await navigator.clipboard.readText()).toBe('WPPUSH1.first');
    await press('Create a new code');
    await waitFor(() => expect(field.value).toBe('WPPUSH1.second'));
    expect(screen.queryByText('Copied.')).toBeNull();
    cleanup();

    const without = fakePortal({
      'GET /api/v1/installations/inst-1': () => json(site),
      'GET /api/v1/licences': () => json([]),
      'GET /api/v1/requests': () => json([]),
    });
    without.portal.signIn(customer(rights));
    await show(<CustomerPages />, without, { at: '/sites/inst-1' });
    await screen.findByText('Device units');
    expect(screen.queryByRole('button', { name: 'Create a code' })).toBeNull();
  });

  it('LPT-U-054 a request file goes to the portal as it is, and a wrong one is explained', async () => {
    const answers = [refuse(400, 'portal.request.refused'), json({ requestId: 'r-1', status: 'submitted' })];
    const fake = fakePortal({
      'POST /api/v1/requests/upload': () => answers.shift() ?? refuse(500),
      'GET /api/v1/requests/r-1/review': () => json(request),
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/upload' });
    const input = await screen.findByLabelText<HTMLInputElement>('Request file (.wprq)');
    const text = '{ "signed" :  "é" }\r\n';

    await userEvent.upload(input, new File(['x'.repeat(256 * 1024 + 1)], 'long.wprq'));
    await press('Send');
    expect((await screen.findByRole('alert')).textContent).toContain('not a valid licence request');
    expect(fake.portal.changes()).toEqual([]);

    await userEvent.upload(input, new File([text], 'request.wprq'));
    await press('Send');
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Check the activation code'));
    await press('Send');
    expect(await screen.findByText('The request has arrived.')).toBeTruthy();
    expect(fake.portal.changes().map((call) => call.body)).toEqual([text, text]);
  });

  it('LPT-U-055 a request says where it stands and what the team wrote', async () => {
    const fake = fakePortal({
      'GET /api/v1/requests': () => json([{ ...requestRow, status: 'needsCorrection' }]),
      'GET /api/v1/requests/r-1/review': () =>
        json({ ...request, request: { ...requestRow, status: 'needsCorrection' }, message: 'The country is wrong.' }),
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/requests' });
    const row = (await screen.findByText('Correction needed')).closest('tr');
    expect(cells(row).slice(1)).toEqual(['Renewal', 'Head office', 'Correction needed']);
    await userEvent.click(within(row as HTMLElement).getByRole('link'));
    expect(await screen.findByRole('heading', { name: /Renewal.*Head office/ })).toBeTruthy();
    expect(screen.getByText('The country is wrong.')).toBeTruthy();
    expect(screen.getByText('Send a new one', { exact: false })).toBeTruthy();
    expect(screen.getByText('Names of the servers').nextSibling?.textContent).toBe('node-1, node-2');
  });

  it('LPT-U-139 what the site did not know is said, and is no zero', async () => {
    const known = { ...request.usage, remoteHosts: null, features: null };
    const fake = fakePortal({ 'GET /api/v1/requests/r-1/review': () => json({ ...request, usage: known }) });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/requests/r-1' });
    expect((await screen.findByText('Remote hosts')).nextSibling?.textContent).toBe('Not known');
    expect(screen.getByText('Mobile users').nextSibling?.textContent).toBe('0');
  });

  it("LPT-U-056 the thread of a request: the team without names, and a comment of one's own", async () => {
    const comments: Schema['CommentView'][] = [
      { at: '2026-12-24T10:00:00Z', author: null, fromTeam: true, internal: false, text: 'Which country?' },
    ];
    const fake = fakePortal({
      'GET /api/v1/requests/r-1/review': () => json({ ...request, comments: [...comments] }),
      'POST /api/v1/requests/r-1/comments': (body) => {
        comments.push({
          at: '2026-12-24T11:00:00Z',
          author: 'Amina',
          fromTeam: false,
          internal: false,
          text: (body as { text: string }).text,
        });
        return nothing();
      },
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/requests/r-1' });
    const thread = await screen.findByRole('region', { name: 'Comments' });
    expect(within(thread).getByText('Licensing team')).toBeTruthy();
    const send = within(thread).getByRole<HTMLButtonElement>('button', { name: 'Send' });
    expect(send.disabled).toBe(true);
    await userEvent.type(within(thread).getByLabelText('New comment'), '  Morocco  ');
    await userEvent.click(send);
    expect(await within(thread).findByText('Morocco')).toBeTruthy();
    expect(within(thread).getByLabelText<HTMLTextAreaElement>('New comment').value).toBe('');
    expect(fake.portal.changes()[0]?.body).toEqual({ text: 'Morocco', internal: false });
  });

  it('LPT-U-057 a partner sees its orders with the state of the codes, and a customer no order at all', async () => {
    const fake = fakePortal({
      'GET /api/v1/orders': () => json([order, { ...order, id: 'o-2', number: 'SO-18', cancelled: true }]),
      'GET /api/v1/orders/o-1': () => json(order),
    });
    fake.portal.signIn(partner);
    await show(<CustomerPages />, fake, { at: '/orders' });
    const link = await screen.findByRole('link', { name: 'SO-17' });
    expect(cells(link.closest('tr')).at(-1)).toBe('1 of 2 used');
    expect(cells(screen.getByRole('link', { name: 'SO-18' }).closest('tr')).at(-1)).toBe('Cancelled');
    await userEvent.click(link);
    const part = await screen.findByRole('region', { name: /Site 1/ });
    expect(
      within(part)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual(['Edition: Professional', 'Device units: 1,200', 'Function: int.salto']);
    expect(within(part).getByText('X7K2P')).toBeTruthy();
    expect(screen.getByText('Support until').nextSibling?.textContent).toBe('Jan 31, 2030');
    cleanup();

    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/orders' });
    expect(await screen.findByRole('heading', { name: 'This page does not exist' })).toBeTruthy();
  });

  it('LPT-U-058 days, numbers, countries and states follow the language', async () => {
    const fake = fakePortal({
      'GET /api/v1/installations/inst-1': () => json(site),
      'GET /api/v1/licences': () => json([]),
      'GET /api/v1/requests': () => json([]),
    });
    fake.portal.signIn(customer(rights));
    await show(<CustomerPages />, fake, { at: '/sites/inst-1', culture: 'fr' });
    expect((await screen.findByText('Valable jusqu’au')).nextSibling?.textContent).toBe('30 juin 2099');
    expect(screen.getByText('Unités d’équipement').nextSibling?.textContent).toMatch(/^1\s600$/);
    cleanup();
    await show(<CustomerPages />, fake, { at: '/sites/inst-1', culture: 'ar' });
    expect((await screen.findByText('صالح حتى')).nextSibling?.textContent).toMatch(/30.*2099/);
    expect(screen.getByText('البلد').nextSibling?.textContent).toBe('المغرب');
    expect(document.documentElement.dir).toBe('rtl');
  });
});
