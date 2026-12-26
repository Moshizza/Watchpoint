import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import type { ContactRecord } from './notifications/contacts.ts';
import { draftOf, renderConfig, type ConfigOptions } from './test-support/fixtures.tsx';

const firm: ContactRecord = {
  id: 'c1',
  version: 2,
  name: 'Security firm',
  email: 'firm@example.com',
  phone: null,
  language: 'fr',
  timeZone: null,
  preferredChannels: ['email'],
  notes: null,
};

async function open(
  path: string,
  options: { permissions?: string[]; refuse?: () => Response } = {},
  more: Partial<ConfigOptions> = {},
) {
  const saves: { version: string | null; body: unknown }[] = [];
  await renderConfig({
    registry: true,
    permissions: options.permissions ?? ['config.notifications.view', 'config.notifications.edit'],
    initialEntries: [path],
    ...more,
    routes: {
      'GET /api/v1/notification-channels': () => ({ items: [] }),
      'GET /api/v1/rosters': () => ({ items: [] }),
      'GET /api/v1/notification-contacts': () => ({ items: [firm] }),
      'GET /api/v1/notification-contacts/{id}': () => firm,
      'PUT /api/v1/notification-contacts/{id}': ({ body, request }) => {
        saves.push({ version: request.headers.get('If-Match'), body });
        return options.refuse?.() ?? json({ ...firm, version: 3 });
      },
      ...more.routes,
    },
  });
  return { saves, user: userEvent.setup() };
}

const save = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });

const shown = async () => {
  const name = await screen.findByLabelText<HTMLInputElement>('Name');
  await waitFor(() => {
    expect(name.value).toBe('Security firm');
  });
  return name;
};

describe('external contacts', () => {
  it('UIF-U-174 the contacts are listed with their addresses, and opened', async () => {
    const { user } = await open('/config/notifications', { permissions: ['config.notifications.view'] });
    const row = await screen.findByTestId('contact-c1');
    expect(within(row).getByText('firm@example.com')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New contact' })).toBeNull();
    expectNoUntranslatedText(row);
    await user.click(within(row).getByRole('link', { name: 'Security firm' }));
    expect((await shown()).closest('fieldset')?.disabled).toBe(true);
  });

  it('UIF-U-175 a contact is changed and saved against the version read; what is empty is left out', async () => {
    const { user, saves } = await open('/config/notifications/contacts/c1');
    await shown();
    await user.clear(screen.getByLabelText('E-mail', { selector: '[type=email]' }));
    await user.type(screen.getByLabelText('Phone'), '+33612345678');
    await user.click(screen.getByRole('checkbox', { name: 'SMS' }));
    await user.click(screen.getByRole('checkbox', { name: 'E-mail' }));
    expectNoUntranslatedText(screen.getByTestId('object-editor'));
    await user.click(save());
    await waitFor(() => {
      expect(saves).toEqual([
        {
          version: '"2"',
          body: { name: 'Security firm', phone: '+33612345678', language: 'fr', preferredChannels: ['sms'] },
        },
      ]);
    });
  });

  it('UIF-U-176 what the service refuses about a contact stands at its field in words', async () => {
    const { user } = await open('/config/notifications/contacts/c1', {
      refuse: () =>
        problem(400, 'notifications.contact.invalid', {
          errors: [
            { path: '/phone', code: 'notifications.address.invalid', args: { reason: 'e164' } },
            { path: '/email', code: 'notifications.contact.invalid', args: { reason: 'no_address' } },
          ],
        }),
    });
    await user.type(await shown(), '!');
    await user.click(save());
    await screen.findByTestId('config-error');
    const at = (label: string) =>
      document.getElementById(`${screen.getByLabelText(label, { selector: 'input:not([type=checkbox])' }).id}-problems`)
        ?.textContent;
    expect(at('Phone')).toBe('This address is invalid.');
    expect(at('E-mail')).toBe('A contact needs an e-mail address or a phone number.');
    expect(document.body.textContent).not.toMatch(/⟦|\{/);
  });

  it('UIF-U-177 what is deleted in the draft shows no empty form, and can be kept after all', async () => {
    const inUse = {
      severity: 'error' as const,
      code: 'notifications.contact.in_use',
      args: { reason: 'Guards' },
      object: { type: 'notifications.contact', id: 'c1' },
      path: null,
      fixes: [],
    };
    let draft = draftOf();
    const { user } = await open(
      '/config/notifications/contacts/c1',
      {},
      {
        draft,
        routes: {
          'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': () =>
            draft.entries.length > 0
              ? { source: 'draft', document: null, liveVersion: 2 }
              : {
                  source: 'live',
                  document: { content: { name: firm.name, email: firm.email }, version: 2 },
                  liveVersion: 2,
                },
          'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
            const { ref, operation } = body as { ref: { type: string; id: string }; operation: 'delete' };
            const entry = { entryId: 'e1', ref, operation, baseVersion: 2, updatedAt: '2026-12-17T10:00:00Z' };
            draft = draftOf({ version: 5, entries: [entry], problems: [inUse] });
            return { draft, entry, problems: [inUse] };
          },
          'DELETE /api/v1/drafts/{id}/entries/{entryId}': () => (draft = draftOf({ version: 6 })),
        },
      },
    );
    await shown();
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    await screen.findByText('Deleted in the draft. It is gone when the draft is published.');
    const editor = screen.getByTestId('object-editor');
    expect(editor.textContent).toMatch(/named in on-call rosters: .?Guards/);
    expect(within(editor).queryByLabelText('Name')).toBeNull();
    expect(within(editor).queryByText('This field is required.')).toBeNull();
    expect(within(editor).queryByText('Saved in the draft.')).toBeNull();
    expect(within(editor).queryByRole('button', { name: 'Save' })).toBeNull();
    expect(within(editor).queryByRole('button', { name: 'Delete' })).toBeNull();
    await user.click(within(editor).getByRole('button', { name: 'Keep it' }));
    await shown();
    expect(editor.textContent).not.toMatch(/named in on-call rosters|Deleted in the draft/);
  });
});
