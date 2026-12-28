import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderOperation, type HarnessOptions } from '@watchpoint/operation/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { webExtensions } from './extensions.ts';

const list = () => ({ items: [], nextCursor: null });
const start = (options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    extensions: webExtensions,
    initialEntries: ['/alarms'],
    ...options,
    platform: { kind: 'web', ...options.platform },
    routes: {
      'GET /api/v1/locations': list,
      'GET /api/v1/servers': list,
      'GET /api/v1/devices': list,
      'GET /api/v1/me/permissions': () => ({ permissions: [] }),
      ...options.routes,
    },
  });

const press = (name: string) => {
  fireEvent.click(screen.getByRole('button', { name }));
};
const panels = () => screen.queryAllByTestId('panel');
const activePanel = () => panels().findIndex((panel) => panel.dataset['active'] === 'true');
const tabs = () => screen.getAllByRole('tab').map((tab) => tab.textContent);

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe('WEB-U-010 one window', () => {
  it('WEB-U-010 shows 1, 2 or 4 tabs; each panel moves its own tab', async () => {
    await start();
    await screen.findByTestId('alarms-page');
    expect(panels()).toHaveLength(0);

    press('Two panels');
    expect(panels()).toHaveLength(2);
    expect(tabs()).toHaveLength(2);
    expect(activePanel()).toBe(0);
    const [first, second] = panels() as [HTMLElement, HTMLElement];
    expect(within(first).getByTestId('alarms-page')).toBeTruthy();
    expect(within(second).queryByTestId('alarms-page')).toBeNull();

    // What is used last is the active one, for the tab bar and for the navigator.
    fireEvent.pointerDown(second);
    expect(activePanel()).toBe(1);
    expect(screen.getAllByRole('tab')[1]?.getAttribute('aria-selected')).toBe('true');
    expect(within(first).getByTestId('alarms-page')).toBeTruthy();

    press('Four panels');
    expect(panels()).toHaveLength(4);
    expect(tabs()).toHaveLength(4);
    press('One panel');
    expect(panels()).toHaveLength(0);
    expect(tabs()).toHaveLength(4);
    expect(screen.getAllByRole('tab')[1]?.getAttribute('aria-selected')).toBe('true');
  });

  it('WEB-U-010 a tab chosen in the bar takes the place of the active panel; a closed one gives its place on', async () => {
    await start();
    await screen.findByTestId('alarms-page');
    press('New tab');
    press('New tab');
    press('Two panels');
    // The active tab (3) and the first one that was not on screen.
    expect(panels()).toHaveLength(2);
    expect(activePanel()).toBe(0);
    expect(within(panels()[1] as HTMLElement).getByTestId('alarms-page')).toBeTruthy();

    fireEvent.click(screen.getAllByRole('tab')[1] as HTMLElement);
    expect(activePanel()).toBe(0);
    expect(within(panels()[1] as HTMLElement).getByTestId('alarms-page')).toBeTruthy();

    const close = (at: number) => {
      fireEvent.click(screen.getAllByRole('button', { name: 'Close tab' })[at] as HTMLElement);
    };
    close(0);
    expect(panels()).toHaveLength(2);
    expect(screen.queryByTestId('alarms-page')).toBeNull();
    close(0);
    expect(panels()).toHaveLength(0);
    expect(tabs()).toHaveLength(1);
  });

  it('WEB-U-010 the tabs of all pages have a name, not an address', async () => {
    for (const [path, name] of [
      ['/alarms', 'Alarms'],
      ['/alarms/a1', 'Alarms'],
      ['/events?category=access', 'Events'],
      ['/commands', 'Commands'],
      ['/reports/runs', 'Reports'],
      ['/synoptics', 'Plans'],
      ['/explore', 'Explorer'],
    ] as const) {
      const h = await start({ initialEntries: [path] });
      await screen.findByRole('tablist');
      expect(tabs()).toEqual([name]);
      h.unmount();
    }
  });

  it('WEB-U-010 nothing of more windows; the desktop has no panels', async () => {
    const h = await start();
    await screen.findByTestId('alarms-page');
    expect(screen.queryByTestId('alarm-undock')).toBeNull();
    h.unmount();
    await start({ platform: { kind: 'desktop' } });
    await screen.findByTestId('alarms-page');
    expect(screen.queryByRole('button', { name: 'Two panels' })).toBeNull();
    expect(screen.queryByTestId('small-screen')).toBeNull();
  });
});

describe('WEB-U-012 narrow screens', () => {
  it('WEB-U-012 the side panels open over the content, one at a time; the notice can be closed', async () => {
    await start();
    await screen.findByTestId('alarms-page');
    const hidden = (id: string) => screen.getByTestId(id).className.split(' ').includes('max-lg:hidden');
    const shown = () => [!hidden('app-shell-navigator'), !hidden('app-shell-context-panel')];
    expect(shown()).toEqual([false, false]);
    press('Open or close the navigator');
    expect(shown()).toEqual([true, false]);
    press('Open or close the selection details');
    expect(shown()).toEqual([false, true]);
    press('Open or close the selection details');
    expect(shown()).toEqual([false, false]);

    expect(screen.getByTestId('small-screen').className).toContain('md:hidden');
    press('Close the notice');
    expect(screen.queryByTestId('small-screen')).toBeNull();
  });
});

describe('WEB-U-028 the tabs after a reload', () => {
  const state = (user: string) => ({
    user,
    tabs: { paths: ['/explore', '/alarms', '/explore'], panels: [1, 2], active: 1 },
  });

  it('WEB-U-028 the same person has the tabs and panels of before', async () => {
    await start({ initialEntries: [{ pathname: '/alarms', state: state('user-1') }] });
    await screen.findByTestId('alarms-page');
    expect(tabs()).toHaveLength(3);
    expect(panels()).toHaveLength(2);
    expect(activePanel()).toBe(0);
    press('New tab');
    expect(tabs()).toHaveLength(4);
    expect(new Set(screen.getAllByRole('tab')).size).toBe(4);
  });

  it('WEB-U-028 what is not of this page, or damaged, is left alone', async () => {
    const wrong = [
      { from: '/alarms' },
      { user: 'user-1', tabs: { paths: ['/explore'], panels: [0], active: 0 } },
      { user: 'user-1', tabs: { paths: ['/alarms'], panels: [0, 0], active: 0 } },
      { user: 'user-1', tabs: { paths: ['/alarms', '/explore'], panels: [1], active: 0 } },
      { user: 'user-1', tabs: { paths: ['/alarms'], panels: 'x', active: 0 } },
    ];
    for (const one of wrong) {
      const h = await start({ initialEntries: [{ pathname: '/alarms', state: one }] });
      await screen.findByTestId('alarms-page');
      expect(tabs()).toHaveLength(1);
      h.unmount();
    }
  });

  it('WEB-U-028 the next person gets neither the tabs nor the page of the one before', async () => {
    const kept = await start({ initialEntries: [{ pathname: '/alarms', state: state('user-2') }] });
    await screen.findByTestId('alarms-page');
    expect(tabs()).toHaveLength(1);
    kept.unmount();

    await start({ signedIn: false, initialEntries: [{ pathname: '/alarms', state: state('user-2') }] });
    fireEvent.change(await screen.findByLabelText('Login'), { target: { value: 'admin' } });
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'secret' } });
    press('Sign in');
    await screen.findByRole('tablist');
    expect(screen.queryByTestId('alarms-page')).toBeNull();
  });
});

describe('WEB-U-029 a slow connection', () => {
  it('WEB-U-029 is said for a minute after the node dropped updates', async () => {
    const h = await start();
    await waitFor(() => {
      expect(screen.getByTestId('alarms-page')).toBeTruthy();
    });
    vi.useFakeTimers();
    act(() => {
      h.liveStatus.slow();
    });
    expect(screen.getByTestId('connection-banner').textContent).toBe(
      'The connection is slow. Some updates are grouped.',
    );
    act(() => {
      vi.advanceTimersByTime(40_000);
      h.liveStatus.slow();
      vi.advanceTimersByTime(40_000);
    });
    expect(screen.getByTestId('connection-banner')).toBeTruthy();
    act(() => {
      h.liveStatus.set('disconnected');
    });
    expect(screen.getByTestId('connection-banner').textContent).toContain('Disconnected');
    act(() => {
      h.liveStatus.set('connected');
      vi.advanceTimersByTime(20_000);
    });
    expect(screen.queryByTestId('connection-banner')).toBeNull();
  });
});
