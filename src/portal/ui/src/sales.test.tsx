import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Permission, Schema } from './api.ts';
import { StaffPages } from './staff/StaffPages.tsx';
import { order } from './test/examples.ts';
import { colleague, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

afterEach(cleanup);

const rights: Permission[] = [
  'readOrders',
  'writeOrders',
  'importOrders',
  'readOrganisations',
  'writeOrganisations',
  'readUsers',
  'writeUsers',
];
const staff = (permissions: Permission[]): Schema['MeView'] => ({
  id: 'me',
  displayName: 'Nadia',
  organisationId: null,
  roles: ['staff.sales'],
  permissions,
});
const seller = staff(rights);
const press = async (name: string) => userEvent.click(await screen.findByRole('button', { name }));
const type = async (name: string, text: string) => {
  const field = await screen.findByLabelText(name);
  await userEvent.clear(field);
  await userEvent.type(field, text);
};
const cells = (row: HTMLElement | null) =>
  within(row as HTMLElement)
    .getAllByRole('cell')
    .map((cell) => cell.textContent);

const codes = ['AAAAA-BBBBB-CCCCC-X7K2P', 'DDDDD-EEEEE-FFFFF-Q3M8A'] as const;
const entered: Schema['OrderView'] = {
  ...order,
  sites: order.sites.map((site, index) => ({ ...site, code: codes[index] ?? null })),
};
const bank: Schema['OrganisationView'] = {
  id: 'org-1',
  kind: 'customer',
  reference: 'C-1',
  name: 'Bank',
  requireSecondFactor: false,
  disabled: false,
  customers: null,
};
const integrator: Schema['OrganisationView'] = {
  ...bank,
  id: 'org-9',
  kind: 'partner',
  reference: 'P-1',
  name: 'Integrator',
  customers: [{ id: 'org-1', reference: 'C-1', name: 'Bank' }],
};
const edition: Schema['ProductView'] = {
  code: 'WP/PRO 1',
  name: 'Professional',
  kind: 'edition',
  value: 'professional',
  amount: 1,
  disabled: false,
};

describe('sales', () => {
  it('LPT-U-067 an order is entered line by line, and its codes are shown once', async () => {
    const fake = fakePortal({
      'GET /api/v1/products': () => json([edition, { ...edition, code: 'WP-OLD', disabled: true }]),
      'GET /api/v1/organisations': () => json([bank]),
      'POST /api/v1/orders': () => json(entered, 201),
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/orders/new' });
    await type('Number', ' SO-17 ');
    await type('Customer (our reference)', 'C-1');
    await waitFor(() => expect(document.querySelector('option[value="C-1"]')?.textContent).toBe('Bank'));
    expect(fake.portal.calls.some((call) => call.to === 'GET /api/v1/organisations?kind=customer&search=C-1')).toBe(
      true,
    );
    expect(document.querySelector('option[value="WP/PRO 1"]')).not.toBeNull();
    expect(document.querySelector('option[value="WP-OLD"]')).toBeNull();
    await userEvent.selectOptions(screen.getByLabelText('Kind of licence'), 'Subscription');
    await type('Valid until', '2030-01-31');
    await type('Only for these countries', 'ma fr');
    await type('Product code', 'WP/PRO 1');
    await type('Site', '2');
    await press('Add a line');
    await press('Add a line');
    const line = within(screen.getByRole('group', { name: 'Line 3' }));
    // Another line begins with the site of the one before.
    expect(line.getByLabelText<HTMLInputElement>('Site').value).toBe('2');
    await userEvent.type(line.getByLabelText('Product code'), 'WP-DU');
    await userEvent.clear(line.getByLabelText('Quantity'));
    await userEvent.type(line.getByLabelText('Quantity'), '12');
    await press('Remove line 2');
    await press('Enter the order');
    await screen.findByText(codes[0]);
    expect(fake.portal.changes()).toEqual([
      {
        to: 'POST /api/v1/orders',
        token: 'token-2',
        body: {
          number: 'SO-17',
          customer: 'C-1',
          partner: null,
          model: 'subscription',
          until: '2030-01-31',
          countries: 'MA FR',
          lines: [
            { line: 1, product: 'WP/PRO 1', quantity: 1, site: 2 },
            { line: 2, product: 'WP-DU', quantity: 12, site: 2 },
          ],
        },
      },
    ]);
    expect(screen.getByRole('status').textContent).toContain('shown only now');
    expect(screen.queryByRole('button', { name: 'Enter the order' })).toBeNull();
  });

  it('LPT-U-067 a file is sent as it is; every wrong line is named, and the codes are kept in a file', async () => {
    const answers = [
      () =>
        refuse(400, 'portal.order.csv_invalid', [
          { line: 3, what: 'until' },
          { line: 0, what: 'size' },
        ]),
      () => json([entered]),
    ];
    const fake = fakePortal({ 'POST /api/v1/orders/import': () => answers.shift()?.() ?? nothing() });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/orders/import' });
    const csv = 'order,customer\r\nSO-17,C-1';
    await userEvent.upload(await screen.findByLabelText(/CSV file/), new File([csv], 'o.csv', { type: 'text/csv' }));
    await press('Import');
    const alert = await screen.findByRole('alert');
    expect(
      within(alert)
        .getAllByRole('listitem')
        .map((item) => item.textContent.replace(/[\u2066-\u2069]/g, '')),
    ).toEqual([
      'Line 3: The date is not valid, is over, or is more than 10 years away.',
      'There is no order in it, or more than 1,000 lines.',
    ]);
    expect(fake.portal.changes()[0]?.body).toBe(csv);
    await press('Import');
    const table = within(await screen.findByRole('region', { name: 'Activation codes' }));
    expect(cells(table.getByText(codes[1]).closest('tr'))).toEqual(['SO-17', 'Bank', '2', codes[1]]);

    let kept: Blob | undefined;
    const make = vi.spyOn(URL, 'createObjectURL').mockImplementation((blob) => {
      kept = blob as Blob;
      return 'blob:codes';
    });
    // The page of the test would go there.
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockReturnValue();
    await press('Save as a file');
    expect(click).toHaveBeenCalledOnce();
    make.mockRestore();
    click.mockRestore();
    expect(await kept?.text()).toBe(`order,site,code\r\nSO-17,1,${codes[0]}\r\nSO-17,2,${codes[1]}\r\n`);
  });

  it('LPT-U-067 a file that is too long is not sent', async () => {
    const fake = fakePortal();
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/orders/import' });
    const input = await screen.findByLabelText(/CSV file/);
    await userEvent.upload(input, new File(['x'.repeat(256 * 1024 + 1)], 'o.csv', { type: 'text/csv' }));
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Import' }).disabled).toBe(true);
    await userEvent.upload(input, new File(['x'.repeat(256 * 1024)], 'o.csv', { type: 'text/csv' }));
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Import' }).disabled).toBe(false);
  });

  it('LPT-U-067 a lost code is replaced and an order is cancelled, each after a question', async () => {
    let now = order;
    const fake = fakePortal({
      'GET /api/v1/orders/o-1': () => json(now),
      'POST /api/v1/orders/o-1/sites/2/code': () => json({ ...entered.sites[1] }),
      'POST /api/v1/orders/o-1/cancel': () => {
        now = { ...order, cancelled: true };
        return json(now);
      },
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/orders/o-1' });
    const site = within(await screen.findByRole('region', { name: /Site 2/ }));
    await userEvent.click(site.getByRole('button', { name: 'Make a new code' }));
    expect(fake.portal.changes()).toEqual([]);
    await userEvent.click(site.getByRole('button', { name: 'Make it now' }));
    expect(await site.findByText(codes[1])).toBeTruthy();
    await press('Cancel the order');
    await press('Leave it as it is');
    expect(fake.portal.changes()).toHaveLength(1);
    await press('Cancel the order');
    await press('Cancel it now');
    // Nothing is left to do with an order that is over.
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Make a new code' })).toBeNull());
    expect(screen.queryByRole('button', { name: 'Cancel the order' })).toBeNull();
    expect(fake.portal.changes().map((call) => call.to)).toEqual([
      'POST /api/v1/orders/o-1/sites/2/code',
      'POST /api/v1/orders/o-1/cancel',
    ]);
  });

  it('LPT-U-125 orders and organisations are looked for by name or number', async () => {
    const fake = fakePortal({
      'GET /api/v1/orders': () => json([order]),
      'GET /api/v1/organisations': () => json([bank, { ...integrator, disabled: true }]),
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/orders' });
    await type('Number of the order or name of the customer', ' Bank{Enter}');
    await waitFor(() => expect(fake.portal.calls.at(-1)?.to).toBe('GET /api/v1/orders?search=Bank'));
    await userEvent.click(screen.getByRole('link', { name: 'Customers and partners' }));
    const row = (await screen.findByRole('link', { name: 'Integrator' })).closest('tr');
    expect(cells(row)).toEqual(['Integrator', 'P-1', 'Partner', 'Disabled']);
    await type('Name or reference', 'P-');
    await press('Search');
    await waitFor(() => expect(fake.portal.calls.at(-1)?.to).toBe('GET /api/v1/organisations?search=P-'));
  });

  it('LPT-U-125 a customer is added, changed, and given to a partner by its reference', async () => {
    let answer: Schema['OrganisationView'][] = [];
    const fake = fakePortal({
      'POST /api/v1/organisations': () => json(bank, 201),
      'GET /api/v1/organisations/org-1': () => json(bank),
      'PUT /api/v1/organisations/org-1': () => json(bank),
      'GET /api/v1/organisations/org-9': () => json(integrator),
      'GET /api/v1/organisations': () => json(answer),
      'GET /api/v1/users': () => json([]),
      'PUT /api/v1/organisations/org-9/customers/org-2': nothing,
      'DELETE /api/v1/organisations/org-9/customers/org-1': nothing,
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/customers/new' });
    await type('Our reference', 'C-1');
    await type('Name', 'Bank');
    await userEvent.click(screen.getByLabelText('Everybody of this customer needs a second factor'));
    await press('Save');
    await screen.findByRole('heading', { name: 'Bank' });
    await userEvent.click(screen.getByLabelText(/^Disabled: nobody/));
    await press('Save');
    expect((await screen.findByRole('status')).textContent).toBe('Saved.');
    cleanup();

    await show(<StaffPages />, fake, { at: '/customers/org-9' });
    // The portal looks for the whole reference: who asks for C-1 must not get C-10.
    await type('Customer (our reference)', 'C-1');
    await press('Add the customer');
    expect((await screen.findByRole('alert')).textContent).toContain('does not exist');
    expect(fake.portal.calls.map((call) => call.to)).toContain('GET /api/v1/organisations?kind=customer&reference=C-1');
    answer = [{ ...bank, id: 'org-2', reference: 'C-2' }];
    await type('Customer (our reference)', 'C-2');
    await press('Add the customer');
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
    await userEvent.click(await screen.findByRole('button', { name: /^Take out .*Bank/ }));
    await waitFor(() =>
      expect(fake.portal.changes().map((call) => [call.to, call.body])).toEqual([
        ['POST /api/v1/organisations', { kind: 'customer', reference: 'C-1', name: 'Bank', requireSecondFactor: true }],
        ['PUT /api/v1/organisations/org-1', { name: 'Bank', requireSecondFactor: false, disabled: true }],
        ['PUT /api/v1/organisations/org-9/customers/org-2', undefined],
        ['DELETE /api/v1/organisations/org-9/customers/org-1', undefined],
      ]),
    );
  });

  it('LPT-U-125 sales invites a person of a customer or partner, with the roles of that kind', async () => {
    const fake = fakePortal({
      'GET /api/v1/organisations/org-9': () => json(integrator),
      'GET /api/v1/users': () => json([{ ...colleague, organisationId: 'org-9', roles: ['partner.user'] }]),
      'GET /api/v1/users/u-2': () => json({ ...colleague, organisationId: 'org-9', roles: ['partner.user'] }),
      'POST /api/v1/users': () => json({ ...colleague, organisationId: 'org-9' }, 201),
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/customers/org-9' });
    expect(await screen.findByRole('link', { name: 'Karim' })).toBeTruthy();
    expect(fake.portal.calls.some((call) => call.to === 'GET /api/v1/users?staff=false&organisation=org-9')).toBe(true);
    await userEvent.click(screen.getByRole('link', { name: 'Add a person' }));
    await type('Name', 'Karim');
    await type('E-mail address', 'karim@example.com');
    const boxes = screen.getAllByRole('checkbox');
    expect(boxes).toHaveLength(2);
    await userEvent.click(boxes[0] as HTMLElement);
    await press('Add and send the invitation');
    expect(await screen.findByText(/invitation is on its way/)).toBeTruthy();
    expect(fake.portal.changes()[0]?.body).toMatchObject({ organisationId: 'org-9', roles: ['partner.admin'] });
  });

  it('LPT-U-126 the product table is read whole, and a product gives one thing', async () => {
    const pages = [
      Array.from({ length: 100 }, (_, i) => ({ ...edition, code: `A${i}` })),
      [edition, { ...edition, code: 'WP-DU', kind: 'deviceUnits', value: null, amount: 1000, disabled: true }],
    ];
    const fake = fakePortal({
      'GET /api/v1/products': () => json(pages[fake.portal.calls.at(-1)?.to.includes('after') ? 1 : 0]),
      'PUT /api/v1/products': json,
    });
    fake.portal.signIn(seller);
    await show(<StaffPages />, fake, { at: '/products' });
    const row = (await screen.findByRole('link', { name: 'WP-DU' })).closest('tr');
    expect(cells(row)).toEqual(['WP-DU', 'Professional', 'Device units: 1,000', 'Not sold any more']);
    expect(fake.portal.calls.at(-1)?.to).toBe('GET /api/v1/products?after=A99');
    await userEvent.click(screen.getByRole('link', { name: 'WP/PRO 1' }));
    expect((await screen.findByLabelText<HTMLSelectElement>('Edition')).value).toBe('professional');
    await userEvent.selectOptions(screen.getByLabelText('Gives'), 'Device units');
    await type('Number for each piece', '100');
    await userEvent.selectOptions(screen.getByLabelText('Gives'), 'Function');
    await type('Key of the function', 'int.salto');
    await press('Save');
    await waitFor(() =>
      expect(fake.portal.changes()[0]?.body).toEqual({
        code: 'WP/PRO 1',
        name: 'Professional',
        kind: 'feature',
        value: 'int.salto',
        amount: 1,
        disabled: false,
      }),
    );
  });

  it('LPT-U-126 the token of a program is shown once, and it ends after a question', async () => {
    const program: Schema['ServiceAccountView'] = {
      id: 's-1',
      name: 'ERP',
      createdAt: '2026-12-01T10:00:00Z',
      disabled: false,
      token: null,
    };
    const fake = fakePortal({
      'GET /api/v1/service-accounts': () => json([program, { ...program, id: 's-0', name: 'Old', disabled: true }]),
      'POST /api/v1/service-accounts': () => json({ ...program, token: 'wpp_0123' }),
      'DELETE /api/v1/service-accounts/s-1': nothing,
    });
    fake.portal.signIn(staff(['writeSettings']));
    await show(<StaffPages />, fake, { at: '/programs' });
    await type('Name', 'ERP');
    await press('Add a program');
    expect(await screen.findByText('wpp_0123')).toBeTruthy();
    expect(cells(screen.getByText('Old').closest('tr')).at(-1)).toBe('Ended');
    await userEvent.click(screen.getByRole('button', { name: /End the token of/ }));
    await press('End it now');
    await waitFor(() => expect(fake.portal.changes().at(-1)?.to).toBe('DELETE /api/v1/service-accounts/s-1'));
  });

  it('LPT-U-126 the record says who did what, with names', async () => {
    const line: Schema['AuditView'] = {
      id: 7,
      at: '2026-12-01T10:00:00Z',
      actorId: 'me',
      actorName: 'Nadia',
      action: 'order.created',
      subjectId: 'o-1',
      organisationId: 'org-1',
      organisationName: 'Bank',
      details: '{"number":"SO-17"}',
    };
    const fake = fakePortal({
      'GET /api/v1/audit': () =>
        json([line, { ...line, id: 6, actorId: null, actorName: null, action: 'request.received', details: '{}' }]),
    });
    fake.portal.signIn(staff(['readAudit']));
    await show(<StaffPages />, fake, { at: '/audit' });
    expect(cells((await screen.findByText('Nadia', { selector: 'td *' })).closest('tr')).slice(1)).toEqual([
      'Nadia',
      'Order entered',
      'Bank',
      '{"number":"SO-17"}',
    ]);
    expect(cells(screen.getByText('The portal').closest('tr')).slice(1)).toEqual([
      'The portal',
      'Licence request received',
      'Bank',
      '',
    ]);
  });

  it('LPT-U-067 who only reads sees orders and customers, and nothing to change them', async () => {
    const fake = fakePortal({
      'GET /api/v1/orders': () => json([order]),
      'GET /api/v1/orders/o-1': () => json(order),
      'GET /api/v1/organisations': () => json([integrator]),
      'GET /api/v1/organisations/org-9': () => json(integrator),
      'GET /api/v1/users': () => json([colleague]),
    });
    fake.portal.signIn(staff(['readOrders', 'readOrganisations', 'readUsers']));
    for (const [at, heading] of [
      ['/orders', 'Orders'],
      ['/orders/o-1', /^Order .*SO-17/],
      ['/customers', 'Customers and partners'],
      ['/customers/org-9', 'Integrator'],
    ] as const) {
      await show(<StaffPages />, fake, { at });
      await screen.findByRole('heading', { name: heading });
      await waitFor(() => expect(screen.queryByText('Loading')).toBeNull());
      const main = within(screen.getByRole('main'));
      const buttons = main.queryAllByRole('button').map((button) => button.textContent);
      expect(buttons, at).toEqual(at === '/orders' || at === '/customers' ? ['Search'] : []);
      expect(main.queryAllByRole('link', { name: /^(Add|Enter|Import|Karim)/ }), at).toEqual([]);
      cleanup();
    }
    for (const at of ['/products', '/programs', '/audit']) {
      await show(<StaffPages />, fake, { at });
      expect(await screen.findByRole('heading', { name: 'This page does not exist' }), at).toBeTruthy();
      cleanup();
    }
  });
});
