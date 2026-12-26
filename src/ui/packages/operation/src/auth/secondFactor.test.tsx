import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QRCodeSVG } from 'qrcode.react';
import { describe, expect, it, vi } from 'vitest';
import { problem, renderOperation, tokens } from '../test-support/harness.tsx';
import { secondFactorMs } from './SecondFactorStep.tsx';

type User = ReturnType<typeof userEvent.setup>;

const locations = { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }) };

/** With the keyboard only, as at a workstation without a mouse. */
async function signIn(user: User) {
  await user.type(await screen.findByLabelText('Login'), 'admin');
  await user.type(screen.getByLabelText('Password'), 'secret{Enter}');
}

const wrong = () => problem(401, 'identity.signin.mfa_invalid');

describe('second factor', () => {
  it('UIO-U-139 the code of the authenticator app after the password; a wrong one is said and asked again', async () => {
    const user = userEvent.setup();
    const bodies: Record<string, unknown>[] = [];
    const h = await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        ...locations,
        'POST /api/v1/auth/sign-in': () => ({ next: 'mfa', mfaToken: 'm-1', methods: ['totp', 'recovery'] }),
        'POST /api/v1/auth/mfa/verify': ({ body }) => {
          bodies.push(body as Record<string, unknown>);
          return bodies.length === 1 ? wrong() : tokens();
        },
      },
    });

    await signIn(user);
    const field = await screen.findByLabelText('Code from your authenticator app');
    await waitFor(() => expect(document.activeElement).toBe(field));
    expect(field.getAttribute('autocomplete')).toBe('one-time-code');
    expect(h.auth.session).toBeUndefined();

    await user.keyboard('000000{Enter}');
    expect((await screen.findByRole('alert')).textContent).toContain('The code was not accepted');
    expect((field as HTMLInputElement).value).toBe('');
    await waitFor(() => expect(document.activeElement).toBe(field));

    // As the application shows it.
    await user.keyboard('123 456{Enter}');
    await waitFor(() => expect(h.auth.session?.sessionId).toBe('session-1'));
    await waitFor(() => expect(screen.queryByTestId('second-factor')).toBeNull());
    expect(bodies[1]).toMatchObject({ mfaToken: 'm-1', method: 'totp', code: '123456' });
  });

  it('UIO-U-140 a recovery code; after five wrong codes the sign-in starts again', async () => {
    const user = userEvent.setup();
    const bodies: Record<string, unknown>[] = [];
    await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        'POST /api/v1/auth/sign-in': () => ({ next: 'mfa', mfaToken: 'm-1', methods: ['totp', 'recovery'] }),
        'POST /api/v1/auth/mfa/verify': ({ body }) => {
          bodies.push(body as Record<string, unknown>);
          return wrong();
        },
      },
    });

    await signIn(user);
    await user.click(await screen.findByRole('button', { name: 'Use a recovery code' }));
    const field = screen.getByLabelText('Recovery code');
    await waitFor(() => expect(document.activeElement).toBe(field));
    for (let attempt = 1; attempt <= 5; attempt++) {
      await user.type(field, 'ABCDE-FGHJK{Enter}');
      await waitFor(() => expect(bodies).toHaveLength(attempt));
    }

    expect(bodies[0]).toMatchObject({ method: 'recovery', code: 'ABCDE-FGHJK' });
    expect((await screen.findByLabelText<HTMLInputElement>('Password')).value).toBe('');
    expect(screen.getByRole('status').textContent).toContain('too many codes were wrong');
  });

  it('UIO-U-140 the step ends with the time the server gives it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const user = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
      await renderOperation({
        initialEntries: ['/sign-in'],
        routes: { 'POST /api/v1/auth/sign-in': () => ({ next: 'mfa', mfaToken: 'm-1', methods: ['totp'] }) },
      });
      await signIn(user);
      await screen.findByTestId('second-factor');
      expect(screen.queryByRole('button', { name: 'Use a recovery code' })).toBeNull();
      await vi.advanceTimersByTimeAsync(secondFactorMs);
      expect(await screen.findByLabelText('Login')).not.toBeNull();
      expect(screen.getByRole('status').textContent).toContain('took too long');
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-141 the first set-up: QR code and key, a code, then the recovery codes until they are kept', async () => {
    const user = userEvent.setup();
    const key = ['ABCD', 'EFGH', 'IJ23', '4567'];
    const uri = `otpauth://totp/Watchpoint:admin?secret=${key.join('')}&issuer=Watchpoint`;
    let begun = 0;
    let confirmed = 0;
    const h = await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        ...locations,
        'POST /api/v1/auth/sign-in': () => ({ next: 'mfaEnrolment', enrolmentToken: 'e-1' }),
        'POST /api/v1/auth/mfa/enrol/totp': () => {
          begun++;
          return { secret: key.join(''), otpAuthUri: uri };
        },
        'POST /api/v1/auth/mfa/enrol/totp/confirm': () =>
          ++confirmed === 1
            ? problem(400, 'common.validation.failed', {
                errors: [{ path: '/code', code: 'identity.mfa.code_invalid', args: {} }],
              })
            : { tokens: tokens(), recoveryCodes: ['AAAAA-BBBBB', 'CCCCC-DDDDD'] },
      },
    });

    await signIn(user);
    const code = await screen.findByLabelText(/Enter the six digits/);
    // The picture is the address of the server, and the key beside it is for who cannot scan.
    const { container } = render(<QRCodeSVG value={uri} size={192} marginSize={4} />);
    const drawing = (root: ParentNode) => [...root.querySelectorAll('path')].map((path) => path.getAttribute('d'));
    expect(drawing(screen.getByTestId('second-factor-qr'))).toEqual(drawing(container));
    expect(screen.getByText('ABCD EFGH IJ23 4567')).not.toBeNull();

    await user.type(code, '000000{Enter}');
    expect((await screen.findByRole('alert')).textContent).toBe('The verification code is not valid.');
    await user.type(code, '123456{Enter}');

    const codes = await screen.findByTestId('recovery-codes');
    expect(
      within(codes)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual(['AAAAA-BBBBB', 'CCCCC-DDDDD']);
    expect(begun).toBe(1);
    const next = within(codes).getByRole<HTMLButtonElement>('button', { name: 'Continue' });
    expect(next.disabled).toBe(true);
    await user.click(within(codes).getByRole('checkbox'));
    await user.click(next);
    await waitFor(() => expect(screen.queryByTestId('recovery-codes')).toBeNull());
    expect(screen.queryByLabelText('Login')).toBeNull();
    expect(h.auth.session?.sessionId).toBe('session-1');
  });

  it('UIO-U-141 a set-up whose time is over starts the sign-in again', async () => {
    const user = userEvent.setup();
    await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        'POST /api/v1/auth/sign-in': () => ({ next: 'mfaEnrolment', enrolmentToken: 'e-1' }),
        'POST /api/v1/auth/mfa/enrol/totp': () => ({ secret: 'ABCD', otpAuthUri: 'otpauth://totp/x' }),
        'POST /api/v1/auth/mfa/enrol/totp/confirm': () => problem(401, 'identity.token.invalid'),
      },
    });
    await signIn(user);
    await user.type(await screen.findByLabelText(/Enter the six digits/), '123456{Enter}');
    expect(await screen.findByLabelText('Login')).not.toBeNull();
    expect(screen.getByRole('status').textContent).toContain('Please sign in again');
  });
});
