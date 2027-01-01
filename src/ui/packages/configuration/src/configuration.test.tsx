import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useApiQuery } from '@watchpoint/api-client/react';
import { useT } from '@watchpoint/i18n';
import type { OperationExtension } from '@watchpoint/operation';
import { problem, renderOperation, type HarnessOptions } from '@watchpoint/operation/testing';
import { describe, expect, it } from 'vitest';
import { configurationExtension } from './app/ConfigurationApp.tsx';
import { ConfigPage } from './shared/ConfigPage.tsx';
import { configSections } from './shared/routes.ts';

const empty = { items: [], nextCursor: null };

function render(permissions: string[], options: HarnessOptions = {}) {
  return renderOperation({
    signedIn: true,
    ...options,
    extensions: [configurationExtension, ...(options.extensions ?? [])],
    routes: {
      'GET /api/v1/me/permissions': () => ({ permissions }),
      'GET /api/v1/locations': () => empty,
      'GET /api/v1/servers': () => empty,
      ...options.routes,
    },
  });
}

const activeTab = () => screen.getAllByRole('tab').find((tab) => tab.getAttribute('aria-selected') === 'true');
const radio = (name: string) => screen.getByRole<HTMLInputElement>('radio', { name });

describe('configuration shell', () => {
  it('UIF-U-001 side switch shows only with a config.* permission', async () => {
    const without = await render(['operate.events.view', 'admin.audit.view']);
    await waitFor(() =>
      expect(without.server.requests.some((r) => r.url.pathname === '/api/v1/me/permissions')).toBe(true),
    );
    await screen.findByTestId('app-shell');
    expect(screen.queryByTestId('side-switch')).toBeNull();
    // Without the permission, the shortcut does nothing either.
    fireEvent.keyDown(document, { key: 'C', ctrlKey: true, shiftKey: true });
    expect(screen.queryByTestId('config-navigator')).toBeNull();
    without.unmount();

    await render(['config.registry.view']);
    expect(await screen.findByTestId('side-switch')).toBeTruthy();
    expect(radio('Operation').checked).toBe(true);
  });

  it('UIF-U-001 Ctrl+Shift+C switches sides and both sides keep their tabs', async () => {
    const user = userEvent.setup();
    await render(['config.registry.view', 'config.alarms.view'], { initialEntries: ['/explore'] });
    await screen.findByTestId('side-switch');

    act(() => {
      fireEvent.keyDown(document, { key: 'C', ctrlKey: true, shiftKey: true });
    });
    const navigator = await screen.findByTestId('config-navigator');
    expect(radio('Configuration').checked).toBe(true);
    expect(activeTab()?.textContent).toContain('Configuration');

    // Open two configuration pages, the second in a new tab.
    await user.click(within(navigator).getByRole('link', { name: 'Devices' }));
    expect(await screen.findByRole('heading', { name: 'Devices', level: 1 })).toBeTruthy();
    fireEvent.click(within(navigator).getByRole('link', { name: 'Alarm rules' }), { ctrlKey: true });
    await waitFor(() =>
      expect(screen.getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Devices', 'Alarm rules']),
    );

    // Back to operation: its own tab, its own navigator.
    await user.click(radio('Operation'));
    await waitFor(() => expect(screen.queryByTestId('config-navigator')).toBeNull());
    expect(screen.getAllByRole('tab')).toHaveLength(1);
    expect(activeTab()?.textContent).not.toContain('Devices');

    // And again: the configuration tabs are still there, the last active one selected.
    act(() => {
      fireEvent.keyDown(document, { key: 'c', ctrlKey: true, shiftKey: true });
    });
    await screen.findByTestId('config-navigator');
    expect(screen.getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Devices', 'Alarm rules']);
    expect(activeTab()?.textContent).toBe('Alarm rules');
  });

  it('UIF-U-001 a /config path opens on the configuration side', async () => {
    await render(['config.alarms.view'], { initialEntries: ['/config/procedures'] });
    expect(await screen.findByRole('heading', { name: 'Procedures', level: 1 })).toBeTruthy();
    expect(screen.getByTestId('config-navigator')).toBeTruthy();
    expect((await screen.findByRole<HTMLInputElement>('radio', { name: 'Configuration' })).checked).toBe(true);
  });

  it('UIF-U-002 navigator sections are gated per permission', async () => {
    const cases: { permissions: string[]; sections: string[] }[] = [
      {
        permissions: ['config.registry.view'],
        sections: ['devices', 'customFields', 'locations', 'tags', 'appearance'],
      },
      {
        permissions: ['config.alarms.view', 'config.alarms.edit'],
        sections: ['alarmRules', 'procedures', 'drafts', 'versions'],
      },
      { permissions: ['config.users.view'], sections: ['users', 'groups', 'directories'] },
      { permissions: ['config.rights.view', 'admin.sessions.view'], sections: ['rightsCopy', 'sessions'] },
      { permissions: ['admin.workstations.view'], sections: ['workstations'] },
      {
        permissions: ['config.integrations.view', 'config.calendars.edit', 'admin.audit.view'],
        sections: ['integrations', 'calendars', 'audit', 'drafts', 'versions'],
      },
      { permissions: ['config.maintenance'], sections: [] },
    ];
    for (const { permissions, sections } of cases) {
      const h = await render(permissions, { initialEntries: ['/config'] });
      const navigator = await screen.findByTestId('config-navigator');
      await waitFor(() => {
        const shown = [...navigator.querySelectorAll('[data-section]')].map((node) =>
          node.getAttribute('data-section'),
        );
        expect(shown).toEqual(configSections.map((s) => s.id).filter((id) => sections.includes(id)));
      });
      if (sections.length === 0) {
        expect(within(navigator).getByText('You have no configuration permission.')).toBeTruthy();
      }
      h.unmount();
    }
  });

  it('UIF-U-002 a section page without its permission shows the forbidden message', async () => {
    await render(['config.registry.view'], { initialEntries: ['/config/users'] });
    expect(await screen.findByTestId('config-forbidden')).toBeTruthy();
    expect(screen.getByText('You are not allowed to open this page.')).toBeTruthy();
  });

  it('UIF-U-003 a 403 from the API shows a translated message inside the page', async () => {
    function Probe() {
      const t = useT('app');
      const query = useApiQuery<{ items: unknown[] }>('/api/v1/probe', undefined, { retry: false });
      return (
        <ConfigPage path="/config/devices" title={t('config.sections.devices')} error={query.error ?? undefined}>
          <p>{t('config.notYet')}</p>
        </ConfigPage>
      );
    }
    const probe: OperationExtension = { id: 'probe', routes: [{ path: 'config/probe', element: <Probe /> }] };
    for (const culture of ['en', 'fr'] as const) {
      const h = await render(['config.registry.view'], {
        culture,
        initialEntries: ['/config/probe'],
        extensions: [probe],
        routes: { 'GET /api/v1/probe': () => problem(403, 'common.forbidden') },
      });
      const alert = await screen.findByTestId('config-forbidden');
      expect(alert.textContent).toContain(
        culture === 'en' ? 'You are not allowed to do this.' : "Vous n'avez pas le droit de faire cela.",
      );
      expect(alert.textContent).toContain('trace-1');
      // The shell is still there: no crash.
      expect(screen.getByTestId('config-navigator')).toBeTruthy();
      h.unmount();
    }
  });
});
