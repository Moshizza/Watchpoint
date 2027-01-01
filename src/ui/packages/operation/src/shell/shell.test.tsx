import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { renderOperation } from '../test-support/harness.tsx';
import { TabLink } from './TabLink.tsx';
import { useLiveStale } from './useLiveStatus.ts';

const locations = {
  'GET /api/v1/locations': () => ({
    items: [
      {
        id: 'loc-1',
        parentId: null,
        name: { default: 'Warehouse', translations: {} },
        kind: 'building',
        path: '/loc-1',
        depth: 0,
      },
    ],
    nextCursor: null,
  }),
};

const linkLabel = 'open device';
const tabNames = () => screen.getAllByRole('tab').map((tab) => tab.textContent);

describe('shell', () => {
  it('UIO-U-007 navigator at the start side, context panel at the end side (LTR and RTL)', async () => {
    for (const culture of ['en', 'ar'] as const) {
      const h = await renderOperation({ signedIn: true, culture, routes: locations });
      const shell = await screen.findByTestId('app-shell');
      expect(shell.getAttribute('dir')).toBe(culture === 'ar' ? 'rtl' : 'ltr');
      // They stand in a row in the order of the text: the navigator on the start side, the context panel on the end side,
      // the bar over the content.
      const areas = [...shell.querySelectorAll('aside, header, main')].map((e) => e.getAttribute('data-testid'));
      expect(areas.filter((area) => area?.startsWith('app-shell'))).toEqual([
        'app-shell-navigator',
        'app-shell-header',
        'app-shell-main',
        'app-shell-context-panel',
      ]);
      expect(shell.innerHTML).not.toContain('flex-row-reverse');
      h.unmount();
    }
  });

  it('UIO-U-008 tabs: open, switch, close, back/forward per tab', async () => {
    const user = userEvent.setup();
    await renderOperation({ signedIn: true, routes: locations, initialEntries: ['/explore'] });
    await screen.findByRole('tablist');
    expect(tabNames()).toEqual(['Explorer']);

    await user.click(screen.getByRole('button', { name: 'New tab' }));
    expect(tabNames()).toEqual(['Explorer', 'Explorer']);

    // History is per tab: go somewhere in tab 2, then switch to tab 1, which is unaffected.
    await user.click(screen.getByRole('combobox', { name: 'Global search' }));
    await user.type(screen.getByRole('combobox', { name: 'Global search' }), 'Ware');
    await user.click(await screen.findByRole('option', { name: /Warehouse/ }));
    await waitFor(() => {
      expect(tabNames()).toEqual(['Explorer', 'Warehouse']);
    });
    expect((screen.getByRole('button', { name: 'Back' }) as HTMLButtonElement).disabled).toBe(false);

    await user.click(screen.getAllByRole('tab')[0] as HTMLElement);
    expect((screen.getByRole('button', { name: 'Back' }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(screen.getAllByRole('tab')[1] as HTMLElement);

    await user.click(screen.getByRole('button', { name: 'Back' }));
    await waitFor(() => {
      expect(tabNames()).toEqual(['Explorer', 'Explorer']);
    });
    expect((screen.getByRole('button', { name: 'Forward' }) as HTMLButtonElement).disabled).toBe(false);
    await user.click(screen.getByRole('button', { name: 'Forward' }));
    await waitFor(() => {
      expect(tabNames()).toEqual(['Explorer', 'Warehouse']);
    });

    await user.click(screen.getAllByRole('button', { name: 'Close tab' })[1] as HTMLElement);
    expect(tabNames()).toEqual(['Explorer']);
  });

  it('UIO-U-009 Ctrl-click and middle-click open a new tab', async () => {
    const user = userEvent.setup();
    const extension = {
      id: 'test',
      routes: [{ path: 'ext', element: <TabLink to="/devices/d1">{linkLabel}</TabLink> }],
    };
    await renderOperation({ signedIn: true, extensions: [extension], initialEntries: ['/ext'], routes: locations });
    const link = await screen.findByRole('link', { name: 'open device' });
    await user.click(link);
    await waitFor(() => {
      expect(tabNames()).toEqual(['Device']);
    });
    await user.click(screen.getByRole('button', { name: 'Back' }));
    const again = await screen.findByRole('link', { name: 'open device' });
    await user.keyboard('{Control>}');
    await user.click(again);
    await user.keyboard('{/Control}');
    await waitFor(() => {
      expect(tabNames()).toEqual(['/ext', 'Device']);
    });
    await user.click(screen.getAllByRole('tab')[0] as HTMLElement);
    fireEvent(
      await screen.findByRole('link', { name: 'open device' }),
      new MouseEvent('auxclick', { button: 1, bubbles: true }),
    );
    await waitFor(() => {
      expect(tabNames()).toHaveLength(3);
    });
  });

  it('UIO-U-010 global search finds devices and locations; keyboard navigation', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      routes: {
        ...locations,
        'GET /api/v1/devices': () => ({
          items: [
            {
              id: 'dev-1',
              type: { id: 'sensor', version: '1.0.0' },
              serverId: 's',
              parentId: null,
              nativeId: 'n1',
              name: null,
              displayName: 'Warehouse door',
              vendorName: '',
              locationId: 'loc-1',
              enabled: true,
              maintenance: false,
              orphaned: false,
            },
          ],
          nextCursor: null,
        }),
      },
    });
    await screen.findByRole('tablist');
    await user.keyboard('{Control>}k{/Control}');
    expect(document.activeElement).toBe(screen.getByRole('combobox', { name: 'Global search' }));
    await user.keyboard('wareh');
    const options = await screen.findAllByRole('option');
    await waitFor(() => {
      expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual([
        'DeviceWarehouse door',
        'LocationWarehouse',
      ]);
    });
    expect(options.length).toBeGreaterThan(0);
    expect(
      h.server.requests.some((r) => r.url.pathname === '/api/v1/devices' && r.url.searchParams.get('text') === 'wareh'),
    ).toBe(true);
    await user.keyboard('{ArrowDown}{Enter}');
    await waitFor(() => {
      expect(tabNames()).toEqual(['Warehouse']);
    });
  });

  it('UIO-U-011 connection banner on live disconnect; live values marked stale', async () => {
    const extension = { id: 'test', routes: [{ path: 'ext', element: <StaleProbe /> }] };
    const h = await renderOperation({
      signedIn: true,
      extensions: [extension],
      initialEntries: ['/ext'],
      routes: locations,
    });
    expect((await screen.findByTestId('stale')).textContent).toBe('fresh');
    expect(screen.queryByTestId('connection-banner')).toBeNull();
    act(() => {
      h.liveStatus.set('disconnected');
    });
    expect((await screen.findByTestId('connection-banner')).getAttribute('data-status')).toBe('disconnected');
    expect(screen.getByTestId('stale').textContent).toBe('stale');
    act(() => {
      h.liveStatus.set('connected');
    });
    await waitFor(() => {
      expect(screen.queryByTestId('connection-banner')).toBeNull();
    });
    expect(screen.getByTestId('stale').textContent).toBe('fresh');
  });

  it('UIO-U-187 the user menu is named with its user; a lost connection has the colours of a fault, not of an alarm', async () => {
    const h = await renderOperation({ signedIn: true, routes: locations });
    const menu = await screen.findByTestId('user-menu');
    const shown = menu.textContent ?? '';
    expect(shown).not.toBe('');
    expect(menu.getAttribute('aria-label')?.replace(/[\u2068\u2069]/g, '')).toBe(`User menu: ${shown}`);

    act(() => {
      h.liveStatus.set('disconnected');
    });
    const banner = await screen.findByTestId('connection-banner');
    const status = document.querySelector('[role=img][data-status=disconnected]');
    for (const element of [banner, status]) {
      expect(element?.className).toContain('text-wp-state-fault-fg');
      expect(element?.className).not.toContain('state-alarm');
    }
  });

  it('UIO-U-012 preferences are stored per user through the platform storage', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({ signedIn: true, routes: locations, storage: { 'wp.user-1.theme': '"light"' } });
    await screen.findByRole('tablist');
    await waitFor(() => {
      expect(document.documentElement.getAttribute('data-theme')).toBe('light');
    });
    await waitFor(() => {
      expect(h.storage.data.get('wp.user-1.lastRoute')).toBe('"/explore"');
    });
    await user.click(screen.getByRole('button', { name: /^User menu/ }));
    await user.selectOptions(screen.getByLabelText('Theme'), 'high-contrast');
    expect(h.storage.data.get('wp.user-1.theme')).toBe('"high-contrast"');
    expect(document.documentElement.getAttribute('data-theme')).toBe('high-contrast');
    expect([...h.storage.data.keys()].every((key) => !key.startsWith('wp.admin.'))).toBe(true);
  });
});

function StaleProbe() {
  return <span data-testid="stale">{useLiveStale() ? 'stale' : 'fresh'}</span>;
}
