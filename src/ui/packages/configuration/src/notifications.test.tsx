import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, problem, type HarnessOptions } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import type { ChannelRecord } from './notifications/channels.ts';
import type { PushState } from './notifications/MobilePush.tsx';
import { renderConfig } from './test-support/fixtures.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const both = ['config.notifications.view', 'config.notifications.edit'];

const mail: ChannelRecord = {
  id: 'c-mail',
  version: 3,
  document: {
    instanceId: 'mail',
    kind: 'email',
    enabled: true,
    isDefault: true,
    email: {
      host: 'smtp.example.com',
      port: 587,
      from: 'wp@example.com',
      security: 'startTls',
      authentication: 'password',
      username: 'wp',
      password: 'secret-id-1',
      sessionMaxMessages: 50,
    },
  },
};
const sms: ChannelRecord = {
  id: 'c-sms',
  version: 1,
  document: {
    instanceId: 'sms',
    kind: 'sms',
    enabled: false,
    sms: { provider: 'twilio', account: 'AC1', from: '+1555', secret: 'secret-id-2' },
    quota: { perDay: 50 },
  },
};

interface Saved {
  document: ChannelRecord['document'];
  secrets: Record<string, string>;
}

/** The page with a service that keeps the channels; `refuse` answers a save instead of it. */
async function open(
  path: string,
  options: {
    channels?: ChannelRecord[];
    permissions?: string[];
    refuse?: (saved: Saved) => Response | undefined;
    routes?: HarnessOptions['routes'];
  } = {},
) {
  const channels = [...(options.channels ?? [mail, sms])];
  const saves: { version: string | null; body: Saved }[] = [];
  const store = (id: string, body: Saved, version: string | null) => {
    saves.push({ version, body });
    const refused = options.refuse?.(body);
    if (refused !== undefined) {
      return refused;
    }
    const at = channels.findIndex((c) => c.id === id);
    const channel = { id, document: body.document, version: (channels[at]?.version ?? 0) + 1 };
    channels.splice(at < 0 ? channels.length : at, 1, channel);
    return json(channel, at < 0 ? 201 : 200);
  };
  const h = await renderConfig({
    registry: true,
    permissions: options.permissions ?? both,
    initialEntries: [path],
    routes: {
      'GET /api/v1/notification-channels': () => ({ items: channels }),
      'POST /api/v1/notification-channels': ({ body }) => store('c-new', body as Saved, null),
      'PUT /api/v1/notification-channels/{id}': ({ params, body, request }) =>
        store(params['id'] ?? '', body as Saved, request.headers.get('If-Match')),
      'DELETE /api/v1/notification-channels/{id}': ({ params }) => {
        channels.splice(
          channels.findIndex((c) => c.id === params['id']),
          1,
        );
        return new Response(null, { status: 204 });
      },
      'GET /api/v1/notifications/push': () => push(),
      ...options.routes,
    },
  });
  return { h, saves, channels, user: userEvent.setup() };
}

/** How the site stands with the push relay. */
const push = (state: Partial<PushState> = {}): PushState => ({
  available: true,
  registeredAt: null,
  problem: 'notifications.push.not_registered',
  problemSince: null,
  phones: 0,
  pending: 0,
  ...state,
});
const works = { registeredAt: '2027-01-02T08:00:00Z', problem: null, phones: 3 };

const invalid = (...fields: [path: string, reason: string][]) =>
  problem(400, 'notifications.channel.invalid', {
    errors: fields.map(([path, reason]) => ({
      path: `/document${path}`,
      code: 'notifications.channel.invalid',
      args: { reason },
    })),
  });
const save = () => screen.getByRole('button', { name: 'Save' });

describe('notification channels', () => {
  it('UIF-U-167 the page lists the channels with their kind, limits and state', async () => {
    const { user } = await open('/config/notifications');
    const table = await screen.findByTestId('channels');
    const rowOf = (id: string) => plain(within(table).getByTestId(`channel-${id}`).textContent);
    expect(rowOf('c-mail')).toBe('mailE-mail2,000 an hourOn · Preferred');
    // Its own limit, and the usual ones for the rest.
    expect(rowOf('c-sms')).toBe('smsSMS (Twilio)100 an hour · 50 a day · 20 an hour to one personOff');
    expectNoUntranslatedText(document.body);
    await user.click(within(table).getByRole('link', { name: 'mail' }));
    expect(await screen.findByRole('heading', { name: 'mail', level: 1 })).toBeTruthy();
  });

  it('UIF-U-167 who may only look changes nothing; without the right there is nothing to see', async () => {
    const { h } = await open('/config/notifications/channels/c-mail', { permissions: ['config.notifications.view'] });
    await screen.findByTestId('channel-editor');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Send a test message' })).toBeNull();
    expect(screen.getByLabelText<HTMLInputElement>('Mail server').closest('fieldset')?.disabled).toBe(true);
    h.unmount();
    const other = await open('/config/notifications', { permissions: ['config.alarms.view'] });
    expect(await screen.findByTestId('config-forbidden')).toBeTruthy();
    expect(other.h.server.requests.some((r) => r.url.pathname.includes('notification-channels'))).toBe(false);
  });

  it('UIF-U-160 a new SMS channel: only the fields of its provider, the password next to the document', async () => {
    const { user, saves } = await open('/config/notifications/channels/new', { channels: [] });
    await screen.findByTestId('channel-editor');
    await user.click(screen.getByRole('radio', { name: 'SMS' }));
    await user.type(screen.getByLabelText('Name'), 'sms-1');
    await user.type(screen.getByLabelText('Account SID'), 'AC1');
    await user.type(screen.getByLabelText('Auth token or API key secret'), 'never mind');
    // Another provider: what was typed for the first one goes, the password too.
    await user.selectOptions(screen.getByLabelText('Provider'), 'Other provider');
    expect(screen.queryByLabelText('Account SID')).toBeNull();
    await user.type(screen.getByLabelText('Address'), 'https://sms.example.com');
    await user.selectOptions(screen.getByLabelText('Sign-in'), 'Token in a header');
    await user.type(screen.getByLabelText('Word before the password'), 'Bearer');
    const password = screen.getByLabelText<HTMLInputElement>('Password or token');
    expect(password.type).toBe('password');
    await user.type(password, 'key-value');
    await user.type(screen.getByLabelText('Messages per day'), '40');
    expectNoUntranslatedText(document.body);
    await user.click(save());
    // It opens under its id, and the password is nowhere in the page.
    expect(await screen.findByRole('heading', { name: 'sms-1', level: 1 })).toBeTruthy();
    expect(saves).toEqual([
      {
        version: null,
        body: {
          document: {
            instanceId: 'sms-1',
            kind: 'sms',
            enabled: true,
            isDefault: false,
            sms: {
              provider: 'generic',
              method: 'POST',
              format: 'json',
              bodyTemplate: '{"to":"{{to}}","text":"{{text}}"}',
              authentication: 'header',
              short: false,
              url: 'https://sms.example.com',
              authScheme: 'Bearer',
            },
            quota: { perDay: 40 },
          },
          secrets: { '/sms/secret': 'key-value' },
        },
      },
    ]);
    expect(screen.queryByDisplayValue('key-value')).toBeNull();
  });

  it('UIF-U-161 a stored password: kept, replaced, removed, and asked for again after a change of address', async () => {
    const { user, saves } = await open('/config/notifications/channels/c-mail', {
      refuse: ({ document: d, secrets }) =>
        (d['email'] as { host: string }).host !== 'smtp.example.com' && secrets['/email/password'] === undefined
          ? invalid(['/email/password', 'enter_again'])
          : undefined,
    });
    const field = await screen.findByLabelText<HTMLInputElement>('Password');
    expect(field.value).toBe('');
    expect(screen.getByText('Stored. Type a new one to replace it.')).toBeTruthy();
    expect(document.body.innerHTML).not.toContain('secret-id-1');

    const host = screen.getByLabelText('Mail server');
    await user.clear(host);
    await user.type(host, 'other.example.com');
    await user.click(save());
    expect(await screen.findByText(/^The address changed, so enter the password again/)).toBeTruthy();
    expect(screen.getByLabelText('Password').getAttribute('aria-invalid')).toBe('true');
    expect(saves[0]).toMatchObject({ version: '"3"', body: { secrets: {} } });

    await user.type(screen.getByLabelText('Password'), 'again');
    await user.click(save());
    expect(await screen.findByText('Saved and published.')).toBeTruthy();
    expect(saves[1]?.body.secrets).toEqual({ '/email/password': 'again' });
    expect(screen.getByLabelText<HTMLInputElement>('Password').value).toBe('');

    // Another way to sign in takes the password out of the channel.
    await user.selectOptions(screen.getByLabelText('Sign-in'), 'None');
    await user.click(save());
    await waitFor(() => {
      expect(saves).toHaveLength(3);
    });
    expect(saves[2]?.body.document['email']).not.toHaveProperty('password');
    expect(saves[2]?.body.document['email']).toMatchObject({ authentication: 'none', sessionMaxMessages: 50 });
  });

  it('UIF-U-162 what is wrong stands at its field, also a folded one, in words', async () => {
    const { user } = await open('/config/notifications/channels/c-mail', {
      refuse: () =>
        invalid(['/email/port', 'out_of_range'], ['/email/tls/pinSha256', 'pin'], ['/email/oAuth', 'missing']),
    });
    await user.selectOptions(await screen.findByLabelText('Certificate check'), 'One fixed key');
    await user.type(screen.getByLabelText('Fingerprint of the key (SHA-256)'), 'abc');
    await user.click(save());
    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText('The channel was not saved. Check the marked fields.')).toBeTruthy();
    expect(within(alert).getByText('This is needed.')).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByLabelText('Port'));
    const describedBy = (label: string) =>
      (screen.getByLabelText(label).getAttribute('aria-describedby') ?? '')
        .split(' ')
        .map((id) => document.getElementById(id)?.textContent ?? '')
        .join('');
    expect(describedBy('Port')).toBe('This number is too small or too large.');
    expect(describedBy('Fingerprint of the key (SHA-256)')).toContain('64 hexadecimal digits');
    expect(screen.getByLabelText('Fingerprint of the key (SHA-256)').closest('details')?.open).toBe(true);
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-163 somebody else changed the channel: nothing is overwritten, and what was typed is kept or dropped as its author says', async () => {
    const theirs = {
      ...mail,
      version: 4,
      document: {
        ...mail.document,
        email: { ...(mail.document['email'] as object), port: 465, password: 'secret-id-9' },
      },
    };
    const attempt = async (button: string) => {
      const page = await open('/config/notifications/channels/c-mail', {
        refuse: ({ document }) =>
          (document['email'] as { port: number }).port === 465
            ? undefined
            : problem(412, 'common.concurrency.stale', {}),
      });
      await page.user.type(await screen.findByLabelText('Mail server'), '.org');
      await page.user.type(screen.getByLabelText('Password'), 'typed');
      page.channels[0] = theirs;
      await page.user.click(save());
      const diff = await screen.findByTestId('field-diff');
      expect(within(diff).getByText('E-mail › port')).toBeTruthy();
      expect(within(diff).getByText('E-mail › password')).toBeTruthy();
      expect(diff.textContent).not.toContain('secret-id');
      expect(diff.textContent).not.toContain('/email/host');
      expect(screen.getByLabelText<HTMLInputElement>('Password').value).toBe('typed');
      await page.user.click(screen.getByRole('button', { name: button }));
      expect(screen.getByLabelText<HTMLInputElement>('Port').value).toBe('465');
      expect(screen.queryByTestId('field-diff')).toBeNull();
      return page;
    };

    const kept = await attempt('Reload and keep my changes');
    await kept.user.click(save());
    await waitFor(() => {
      expect(kept.saves).toHaveLength(2);
    });
    expect(kept.saves[1]?.version).toBe('"4"');
    expect(kept.saves[1]?.body.secrets).toEqual({ '/email/password': 'typed' });
    expect(kept.saves[1]?.body.document['email']).toMatchObject({ host: 'smtp.example.com.org', port: 465 });
    cleanup();

    const dropped = await attempt('Reload and drop my changes');
    expect(screen.getByLabelText<HTMLInputElement>('Mail server').value).toBe('smtp.example.com');
    expect(screen.getByLabelText<HTMLInputElement>('Password').value).toBe('');
    expect((save() as HTMLButtonElement).disabled).toBe(true);
    expect(dropped.saves).toHaveLength(1);
  });

  it('UIF-U-164 a test message goes through the channel as it is saved', async () => {
    const tests: unknown[] = [];
    let success = true;
    const { user } = await open('/config/notifications/channels/c-mail', {
      routes: {
        'POST /api/v1/notifications/test': ({ body }) => {
          tests.push(body);
          return success ? { success, detail: null } : { success, detail: 'smtp 550' };
        },
      },
    });
    const send = await screen.findByRole<HTMLButtonElement>('button', { name: 'Send a test message' });
    expect(send.disabled).toBe(true);
    await user.type(screen.getByLabelText('Send to this e-mail address'), 'ada@example.com');
    await user.click(send);
    expect((await screen.findByTestId('test-outcome')).textContent).toBe(
      'The message was sent. Check that it arrived.',
    );
    expect(tests).toEqual([{ channelInstance: 'mail', address: 'ada@example.com' }]);
    success = false;
    await user.click(send);
    await waitFor(() => {
      expect(plain(screen.getByTestId('test-outcome').textContent)).toBe('The message was not sent: smtp 550');
    });
    await user.type(screen.getByLabelText('Mail server'), 'x');
    expect(send.disabled).toBe(true);
    expect(screen.getByText('Save first: the test uses the stored settings.')).toBeTruthy();
  });

  it('UIF-U-165 a modem at a server or behind a gateway, and the note that it was never tried', async () => {
    const { user, saves } = await open('/config/notifications/channels/c-sms');
    await user.selectOptions(await screen.findByLabelText('Provider'), 'GSM modem');
    expect(screen.getByRole('note').textContent).toContain('has not been tried with a real modem yet');
    await user.type(screen.getByLabelText('Server the modem is connected to'), 'server-1');
    await user.type(screen.getByLabelText('Serial port'), '/dev/ttyUSB0');
    await user.type(screen.getByLabelText('PIN of the SIM card'), '1234');
    await user.click(save());
    await waitFor(() => {
      expect(saves[0]?.body).toMatchObject({
        document: {
          sms: {
            provider: 'modem',
            short: false,
            modem: { node: 'server-1', port: '/dev/ttyUSB0', baud: 115200, parity: 'none', flowControl: 'none' },
          },
        },
        secrets: { '/sms/secret': '1234' },
      });
    });
    expect(saves[0]?.body.document['sms']).not.toHaveProperty('account');
    await user.click(screen.getByRole('radio', { name: 'A gateway in the network' }));
    expect(screen.queryByLabelText('Serial port')).toBeNull();
    await user.type(screen.getByLabelText('Address of the gateway'), '10.0.0.5');
    await user.type(screen.getByLabelText('Port'), '4001');
    await user.click(save());
    await waitFor(() => {
      expect((saves[1]?.body.document['sms'] as { modem: unknown }).modem).toEqual({ host: '10.0.0.5', tcpPort: 4001 });
    });
  });

  it('UIF-U-166 leaving with unsaved changes asks first; a channel is deleted after a question', async () => {
    const { user, channels } = await open('/config/notifications/channels/c-mail');
    await user.type(await screen.findByLabelText('Mail server'), 'x');
    await user.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Notifications' }));
    const question = await screen.findByRole('dialog', { name: 'Leave without saving?' });
    await user.click(within(question).getByRole('button', { name: 'Cancel' }));
    await user.click(screen.getByRole('button', { name: 'Revert' }));
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    const sure = await screen.findByRole('dialog', { name: (name) => plain(name) === 'Delete the channel mail?' });
    await user.click(within(sure).getByRole('button', { name: 'Delete' }));
    await waitFor(() => {
      expect(channels.map((c) => c.id)).toEqual(['c-sms']);
    });
    expect(await screen.findByTestId('channels')).toBeTruthy();
    expect(screen.queryByTestId('channel-c-mail')).toBeNull();
  });
});

describe('mobile push', () => {
  const section = () => screen.findByRole('region', { name: 'Mobile push' });
  const text = async () => plain((await screen.findByTestId('push-state')).textContent);

  it('UIF-U-260 a code of the licensing portal registers the site, and its channel appears', async () => {
    const codes: unknown[] = [];
    const channels: ChannelRecord[] = [mail];
    const { user } = await open('/config/notifications', {
      routes: {
        'GET /api/v1/notification-channels': () => ({ items: channels }),
        'POST /api/v1/notifications/push/registration': ({ body }) => {
          codes.push(body);
          if (codes.length === 1) {
            return problem(422, 'notifications.push.code_refused', {});
          }
          channels.push({
            id: 'c-push',
            version: 1,
            document: { instanceId: 'push-default', kind: 'push', enabled: true, push: { detailed: false } },
          });
          return push(works);
        },
      },
    });
    expect(await text()).toContain('This site is not registered for mobile push.');
    expect(await text()).toContain('No phone is registered yet');
    const register = within(await section()).getByRole<HTMLButtonElement>('button', { name: 'Register' });
    expect(register.disabled).toBe(true);
    await user.type(screen.getByLabelText('Registration code'), ' WPPUSH1.wrong ');
    await user.click(register);
    expect(await within(await section()).findByText(/Get a new one from the licensing portal/)).toBeTruthy();
    // What was typed is still there.
    await user.clear(screen.getByLabelText('Registration code'));
    await user.type(screen.getByLabelText('Registration code'), 'WPPUSH1.right');
    await user.click(register);
    await waitFor(async () => {
      expect(await text()).toContain('Mobile push works.');
    });
    expect(codes).toEqual([{ code: 'WPPUSH1.wrong' }, { code: 'WPPUSH1.right' }]);
    expect(screen.queryByLabelText('Registration code')).toBeNull();
    expect(screen.queryByDisplayValue(/WPPUSH1/)).toBeNull();
    expect(plain((await screen.findByTestId('channel-c-push')).textContent)).toBe('push-defaultMobile pushNo limitOn');
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-261 what is wrong is said with what helps; a new code is asked for only when wanted', async () => {
    const { h, user } = await open('/config/notifications', {
      routes: {
        'GET /api/v1/notifications/push': () =>
          push({
            ...works,
            problem: 'notifications.push.licence_revoked',
            problemSince: '2027-01-02T09:00:00Z',
            pending: 2,
          }),
      },
    });
    expect(await text()).toContain('get a new registration code from the licensing portal');
    expect(await text()).toContain('3 phones are registered. The relay does not know 2 of them yet');
    expect(await text()).not.toContain('Mobile push works.');
    await user.click(screen.getByRole('button', { name: 'Register again' }));
    expect(screen.getByLabelText('Registration code')).toBeTruthy();
    await user.click(within(await section()).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByLabelText('Registration code')).toBeNull();
    expectNoUntranslatedText(document.body);
    h.unmount();

    // Without a relay there is nothing to register at; who may only look registers nothing.
    const none = await open('/config/notifications', {
      routes: {
        'GET /api/v1/notifications/push': () => push({ available: false, problem: 'notifications.push.no_relay' }),
      },
    });
    expect(await text()).toContain('No push relay is set on this server');
    expect(screen.queryByLabelText('Registration code')).toBeNull();
    none.h.unmount();
    await open('/config/notifications', { permissions: ['config.notifications.view'] });
    expect(await text()).toContain('This site is not registered');
    expect(screen.queryByLabelText('Registration code')).toBeNull();
  });

  it('UIF-U-262 the channel: what a locked phone shows, and a test to ones own phones', async () => {
    const tests: unknown[] = [];
    const { user, saves } = await open('/config/notifications/channels/c-push', {
      channels: [{ id: 'c-push', version: 1, document: { instanceId: 'push-default', kind: 'push', enabled: true } }],
      routes: {
        'POST /api/v1/notifications/test': ({ body }) => {
          tests.push(body);
          return tests.length === 1
            ? { success: true }
            : { success: false, detail: 'notifications.push.not_handed_over' };
        },
      },
    });
    await screen.findByTestId('channel-editor');
    await user.click(screen.getByRole('checkbox', { name: /Show the title and the text on a locked phone/ }));
    await user.click(save());
    await waitFor(() => {
      expect(saves[0]?.body.document['push']).toEqual({ detailed: true });
    });
    const test = screen.getByRole('button', { name: 'Send a test message' });
    await waitFor(() => {
      expect((test as HTMLButtonElement).disabled).toBe(false);
    });
    await user.click(test);
    await waitFor(() => {
      expect(screen.getByTestId('test-outcome').dataset['success']).toBe('true');
    });
    await user.click(test);
    await waitFor(() => {
      expect(plain(screen.getByTestId('test-outcome').textContent)).toContain('could not be handed over to Apple');
    });
    expect(tests[0]).toEqual({ channelInstance: 'push-default', address: '' });
    expectNoUntranslatedText(document.body);
  });
});
