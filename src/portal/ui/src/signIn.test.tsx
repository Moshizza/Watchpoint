import { QrCode } from '@watchpoint/ui';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { CustomerPages } from './customers/CustomerPages.tsx';
import { StaffPages } from './staff/StaffPages.tsx';
import { colleague, customer, fakePortal, json, nothing, refuse, show } from './test/fakePortal.tsx';

beforeEach(() => localStorage.clear());
afterEach(cleanup);

const type = async (label: string, text: string) => userEvent.type(await screen.findByLabelText(label), text);
const press = async (name: string) => userEvent.click(await screen.findByRole('button', { name }));

describe('sign-in', () => {
  it('LPT-U-108 a person signs in with the password and the code, and a refusal is explained', async () => {
    const fake = fakePortal({
      'POST /api/v1/session': (body) => {
        if ((body as { password: string }).password !== 'right') {
          return refuse(401, 'portal.signIn.refused');
        }
        fake.portal.session = { ...fake.portal.session, stage: 'secondFactor', csrfToken: 'token-2' };
        return json({ stage: 'secondFactor' });
      },
      'POST /api/v1/session/second-factor': () => {
        fake.portal.signIn(customer());
        return json({ stage: 'complete' });
      },
    });
    await show(<CustomerPages />, fake);

    await type('E-mail address', ' amina@example.com ');
    await type('Password', 'wrong');
    await press('Sign in');
    expect((await screen.findByRole('alert')).textContent).toContain('The sign-in was refused');

    await userEvent.clear(screen.getByLabelText('Password'));
    await type('Password', 'right');
    await press('Sign in');
    await type('Code', '123456');
    await press('Sign in');
    expect(await screen.findByText('Amina')).toBeTruthy();
    expect(fake.portal.changes()).toEqual([
      { to: 'POST /api/v1/session', body: { email: 'amina@example.com', password: 'wrong' }, token: 'token-1' },
      { to: 'POST /api/v1/session', body: { email: 'amina@example.com', password: 'right' }, token: 'token-1' },
      { to: 'POST /api/v1/session/second-factor', body: { code: '123456' }, token: 'token-2' },
    ]);
  });

  it('LPT-U-109 who needs a second factor sets it up and sees the recovery codes until they are kept', async () => {
    const fake = fakePortal({
      'POST /api/v1/session/second-factor/setup': () => json({ secret: 'ABCDEFGH', uri: 'otpauth://totp/x' }),
      'POST /api/v1/session/second-factor/confirm': (body) => {
        if ((body as { code: string }).code !== '111111') {
          return refuse(400, 'portal.secondFactor.code_wrong');
        }
        fake.portal.signIn(customer());
        return json({ codes: ['CODE-ONE', 'CODE-TWO'] });
      },
    });
    fake.portal.session = { ...fake.portal.session, stage: 'secondFactorSetup' };
    await show(<CustomerPages />, fake);
    await press('Set up the second factor');
    expect(await screen.findByText('ABCD EFGH')).toBeTruthy();
    const { container } = render(<QrCode value="otpauth://totp/x" title="" />);
    const drawing = (root: ParentNode | null) => root?.querySelector('path:last-of-type')?.getAttribute('d');
    const shown = screen.getByRole('img', { name: 'Code to scan with the authenticator app' });
    expect(drawing(shown)).toBe(drawing(container));
    expect(drawing(shown)?.length).toBeGreaterThan(100);
    expect(screen.getByRole('link', { name: 'Open in the app on this device' }).getAttribute('href')).toBe(
      'otpauth://totp/x',
    );
    await type('Code', '222222');
    await press('Turn on');
    expect((await screen.findByRole('alert')).textContent).toContain('This code is not right');
    await userEvent.clear(screen.getByLabelText('Code'));
    await type('Code', '111111');
    await press('Turn on');
    expect(await screen.findByText('CODE-TWO')).toBeTruthy();

    await press('I have kept these codes');
    expect(await screen.findByRole('heading', { name: 'Sites' })).toBeTruthy();
    expect(screen.queryByText('CODE-TWO')).toBeNull();
  });

  it('LPT-U-110 the link for a password leaves the address at once, and an old one leads to a new one', async () => {
    window.history.replaceState(null, '', '/set-password#user=u-1&token=a%2Bb');
    const answers = [refuse(400, 'portal.password.link_invalid'), nothing()];
    const fake = fakePortal({ 'POST /api/v1/session/password': () => answers.shift() ?? refuse(500) });
    await show(<CustomerPages />, fake, { at: '/set-password' });
    await type('New password', 'one two three four');
    await waitFor(() => expect(window.location.href).not.toContain('token'));
    await type('Repeat the password', 'one two three five');
    await press('Save the password');
    expect((await screen.findByRole('alert')).textContent).toContain('not the same');
    expect(fake.portal.changes()).toEqual([]);

    await userEvent.clear(screen.getByLabelText('Repeat the password'));
    await type('Repeat the password', 'one two three four');
    await press('Save the password');
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('no longer valid'));
    expect(screen.getByRole('link', { name: 'Ask for a new link' }).getAttribute('href')).toBe('/forgotten');
    expect(fake.portal.changes()[0]?.body).toEqual({ userId: 'u-1', token: 'a+b', password: 'one two three four' });
    await press('Save the password');
    expect(await screen.findByText('Your new password is saved.')).toBeTruthy();
    cleanup();

    await show(<CustomerPages />, fakePortal(), { at: '/set-password' });
    expect((await screen.findByRole('alert')).textContent).toContain('no longer valid');
  });

  it('LPT-U-110 who forgot the password gets the same answer for every address', async () => {
    const fake = fakePortal({ 'POST /api/v1/session/password/forgotten': () => new Response(null, { status: 202 }) });
    await show(<CustomerPages />, fake, { at: '/forgotten' });
    await type('E-mail address', 'nobody@example.com');
    await press('Send the link');
    expect((await screen.findByRole('status')).textContent).toContain('If there is an account with this address');
  });

  it('LPT-U-112 each page sends the people of the other one there, and shows them nothing', async () => {
    const go = vi.fn();
    const fake = fakePortal();
    fake.portal.signIn({ ...customer(['writeStaff'], ['staff.admin']), organisationId: null });
    await show(<CustomerPages go={go} />, fake);
    await waitFor(() => expect(go).toHaveBeenCalledWith('/staff'));
    expect(screen.queryByText('Amina')).toBeNull();
    cleanup();

    fake.portal.signIn(customer());
    await show(<StaffPages go={go} />, fake);
    await waitFor(() => expect(go).toHaveBeenLastCalledWith('/'));
    expect(screen.queryByText('Amina')).toBeNull();
  });

  it('LPT-U-112 the staff signs in with the company account only, and a refusal is shown', async () => {
    const fake = fakePortal();
    await show(<StaffPages />, fake, { at: '/sign-in?refused=1' });
    expect((await screen.findByRole('alert')).textContent).toContain('second factor');
    expect(screen.getByRole('link', { name: 'Sign in with the company account' }).getAttribute('href')).toBe(
      '/api/v1/session/staff',
    );
    expect(screen.queryByLabelText('Password')).toBeNull();
    cleanup();

    fake.portal.session = { ...fake.portal.session, staffSignIn: false };
    await show(<StaffPages />, fake);
    expect(await screen.findByText('not set up on this portal', { exact: false })).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Sign in with the company account' })).toBeNull();
  });

  it('LPT-U-114 a session that is over leads to the sign-in, and signing out forgets what was shown', async () => {
    const fake = fakePortal({
      'GET /api/v1/users': () => {
        fake.portal.session = { ...fake.portal.session, stage: 'none', user: null };
        return refuse(401);
      },
      'DELETE /api/v1/session': () => {
        fake.portal.session = { ...fake.portal.session, stage: 'none', user: null };
        return nothing();
      },
    });
    fake.portal.signIn(customer(['readUsers', 'writeUsers']));
    await show(<CustomerPages />, fake, { at: '/people' });
    expect(await screen.findByLabelText('Password')).toBeTruthy();
    cleanup();

    fake.portal.signIn(customer());
    await show(<CustomerPages />, fake);
    await press('Sign out');
    expect(await screen.findByLabelText('Password')).toBeTruthy();
    expect(screen.queryByText('Amina')).toBeNull();
  });

  it('LPT-U-114 the next person at the same computer never sees what the one before saw', async () => {
    const first = customer(['readUsers', 'writeUsers']);
    let hold = false;
    const fake = fakePortal({
      'GET /api/v1/users': () => (hold ? new Promise<Response>(() => undefined) : json([colleague])),
      'DELETE /api/v1/session': () => {
        fake.portal.session = { ...fake.portal.session, stage: 'none', user: null };
        return nothing();
      },
      'POST /api/v1/session': () => {
        fake.portal.signIn({ ...first, id: 'other', displayName: 'Bilal', organisationId: 'org-2' });
        return json({ stage: 'complete' });
      },
    });
    fake.portal.signIn(first);
    await show(<CustomerPages />, fake, { at: '/people' });
    await screen.findByText('Karim');
    await press('Sign out');
    hold = true;
    const seen: boolean[] = [];
    const watch = new MutationObserver(() => seen.push(document.body.textContent.includes('Karim')));
    await type('E-mail address', 'bilal@example.com');
    await type('Password', 'right');
    watch.observe(document.body, { childList: true, subtree: true });
    await press('Sign in');
    await screen.findByText('Bilal');
    await screen.findByText('Loading...');
    watch.disconnect();
    expect(seen).not.toContain(true);
  });

  it('LPT-U-114 a portal that cannot be reached is said, and asked again', async () => {
    let down = true;
    const fake = fakePortal({
      'GET /api/v1/session': () => {
        if (down) {
          throw new TypeError('no connection');
        }
        return json(fake.portal.session);
      },
    });
    await show(<CustomerPages />, fake);
    expect((await screen.findByRole('alert', undefined, { timeout: 8000 })).textContent).toContain('cannot be reached');
    down = false;
    await press('Try again');
    expect(await screen.findByLabelText('Password')).toBeTruthy();
  }, 15_000);
});
