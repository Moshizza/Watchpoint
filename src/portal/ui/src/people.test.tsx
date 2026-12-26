import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import type { Permission } from './api.ts';
import { CustomerPages } from './customers/CustomerPages.tsx';
import { StaffPages } from './staff/StaffPages.tsx';
import { colleague, customer, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

afterEach(cleanup);

const administrator: Permission[] = ['readUsers', 'writeUsers'];
const press = async (name: string) => userEvent.click(await screen.findByRole('button', { name }));

describe('people', () => {
  it('LPT-U-111 an administrator sees the people of the organisation, page by page', async () => {
    const first = Array.from({ length: 100 }, (_, i) => ({ ...colleague, id: `u-${i}`, displayName: `Person ${i}` }));
    const pages = [
      first,
      [{ ...colleague, id: 'last', displayName: 'Person 100', disabled: true, secondFactor: false }],
    ];
    const fake = fakePortal({ 'GET /api/v1/users': () => json(pages.shift()) });
    fake.portal.signIn(customer(administrator));
    await show(<CustomerPages />, fake, { at: '/people' });
    expect(await screen.findByText('Person 99')).toBeTruthy();
    await press('Show more');
    const row = (await screen.findByText('Person 100')).closest('tr');
    expect([...(row?.cells ?? [])].map((cell) => cell.textContent)).toEqual([
      'Person 100',
      'karim@example.com',
      'User',
      'Off',
      'Disabled',
    ]);
    expect(screen.queryByRole('button', { name: 'Show more' })).toBeNull();
    expect(fake.portal.calls.filter((call) => call.to.includes('/users')).map((call) => call.to)).toEqual([
      'GET /api/v1/users?staff=false',
      'GET /api/v1/users?staff=false&after=u-99',
    ]);
  });

  it('LPT-U-111 an administrator adds a person with roles of the own kind of organisation', async () => {
    const fake = fakePortal({
      'POST /api/v1/users': () => json({ ...colleague, id: 'u-9' }, 201),
      'GET /api/v1/users/u-9': () => json({ ...colleague, id: 'u-9' }),
    });
    fake.portal.signIn({ ...customer(administrator, ['partner.admin']), organisationId: 'org-9' });
    await show(<CustomerPages />, fake, { at: '/people/new' });
    await userEvent.type(await screen.findByLabelText('Name'), 'Karim');
    await userEvent.type(screen.getByLabelText('E-mail address'), 'karim@example.com');
    await userEvent.selectOptions(screen.getByLabelText('Language of the e-mails'), 'ar');
    const add = screen.getByRole<HTMLButtonElement>('button', { name: 'Add and send the invitation' });
    expect(add.disabled).toBe(true);
    await userEvent.click(screen.getByLabelText('User'));
    await userEvent.click(add);
    expect(await screen.findByText('invitation is on its way', { exact: false })).toBeTruthy();
    expect(fake.portal.changes()[0]?.body).toEqual({
      organisationId: 'org-9',
      email: 'karim@example.com',
      displayName: 'Karim',
      language: 'ar',
      roles: ['partner.user'],
    });
  });

  it('LPT-U-111 an account is changed, and its second factor reset only after a second question', async () => {
    const fake = fakePortal({
      'GET /api/v1/users/u-2': () => json(colleague),
      'PUT /api/v1/users/u-2': () => json(colleague),
      'POST /api/v1/users/u-2/invitation': () => refuse(429, 'portal.user.too_many_links'),
      'DELETE /api/v1/users/u-2/second-factor': () => nothing(),
    });
    fake.portal.signIn(customer(administrator));
    await show(<CustomerPages />, fake, { at: '/people/u-2' });
    await userEvent.click(await screen.findByLabelText('Administrator'));
    await userEvent.click(screen.getByLabelText('Disabled: this person cannot sign in'));
    await press('Save');
    expect((await screen.findByRole('status')).textContent).toBe('Saved.');
    await press('Send a new link for the password');
    expect((await screen.findByRole('alert')).textContent).toContain('five links a day');
    await press('Reset the second factor');
    await press('Leave it as it is');
    await press('Reset the second factor');
    expect(fake.portal.changes()).toHaveLength(2);
    await press('Reset now');
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('is reset'));
    expect(fake.portal.changes().map((call) => call.to)).toEqual([
      'PUT /api/v1/users/u-2',
      'POST /api/v1/users/u-2/invitation',
      'DELETE /api/v1/users/u-2/second-factor',
    ]);
    expect(fake.portal.changes()[0]?.body).toEqual({
      displayName: 'Karim',
      language: 'fr',
      roles: ['customer.user', 'customer.admin'],
      disabled: true,
    });
  });

  it('LPT-U-111 nobody is offered to take the own role away, and only who may write accounts sees them', async () => {
    const fake = fakePortal({ 'GET /api/v1/users/me': () => json({ ...colleague, id: 'me' }) });
    fake.portal.signIn(customer(administrator));
    await show(<CustomerPages />, fake, { at: '/people/me' });
    expect(await screen.findByText('This is your own account', { exact: false })).toBeTruthy();
    expect(screen.queryByRole('checkbox')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Reset the second factor' })).toBeNull();
    cleanup();

    fake.portal.signIn(customer([], ['customer.user']));
    await show(<CustomerPages />, fake, { at: '/people' });
    expect(await screen.findByRole('heading', { name: 'This page does not exist' })).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'People' })).toBeNull();
  });

  it('LPT-U-111 a staff administrator gives roles to the staff, also none', async () => {
    const somebody = { ...colleague, organisationId: null, roles: ['staff.viewer'], email: null };
    const fake = fakePortal({
      'GET /api/v1/users': () => json([somebody]),
      'GET /api/v1/users/u-2': () => json(somebody),
      'PUT /api/v1/users/u-2': () => json(somebody),
    });
    fake.portal.signIn({ ...customer(['readUsers', 'writeStaff'], ['staff.admin']), organisationId: null });
    await show(<StaffPages />, fake, { at: '/people' });
    await userEvent.click(await screen.findByRole('link', { name: 'Karim' }));
    await userEvent.click(await screen.findByLabelText('Reader'));
    await press('Save');
    await screen.findByRole('status');
    expect(fake.portal.changes()[0]?.body).toMatchObject({ roles: [] });
    expect(fake.portal.calls.some((call) => call.to === 'GET /api/v1/users?staff=true')).toBe(true);
    expect(screen.queryByRole('button', { name: 'Send a new link for the password' })).toBeNull();
  });
});
