import { focusManager, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { applyTheme } from '@watchpoint/ui';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderOperation } from '../test-support/harness.tsx';
import type { OperationExtension } from './extensions.ts';
import { lookAgainMs, rememberedColours, rememberedSkin } from './SiteLook.tsx';

const look = () => document.documentElement.dataset;

describe('the look of the site', () => {
  beforeEach(() => {
    applyTheme('dark', document.documentElement, 'dawn');
  });
  afterEach(() => {
    vi.useRealTimers();
    focusManager.setFocused(undefined);
    applyTheme('dark', document.documentElement, 'dawn');
  });

  it('UIO-U-190 the sign-in page has it, in the theme of the user, and the next start begins with it', async () => {
    applyTheme('light');
    const h = await renderOperation({
      routes: { 'GET /api/v1/system/info': () => ({ siteName: 'HQ', appearance: { skin: 'ocean' } }) },
    });
    await screen.findByLabelText('Login');
    await waitFor(() => expect(look()).toMatchObject({ skin: 'ocean', theme: 'light' }));
    expect(rememberedSkin(h.storage)).toBe('ocean');
  });

  it('UIO-U-189 another look arrives within a minute, and at once when the window comes to the front; no answer changes nothing', async () => {
    let skin: string | undefined = 'ocean';
    let reachable = true;
    await renderOperation({
      signedIn: true,
      routes: {
        'GET /api/v1/system/info': () =>
          reachable
            ? { siteName: 'HQ', ...(skin === undefined ? {} : { appearance: { skin } }) }
            : new Response(null, { status: 503 }),
      },
    });
    await waitFor(() => expect(look()['skin']).toBe('ocean'));

    // Its window comes to the front; from here on the clock of the query is that of the test.
    vi.useFakeTimers();
    skin = 'stone';
    act(() => focusManager.setFocused(false));
    act(() => focusManager.setFocused(true));
    await act(() => vi.advanceTimersByTimeAsync(10));
    expect(look()['skin']).toBe('stone');

    skin = undefined;
    await act(() => vi.advanceTimersByTimeAsync(lookAgainMs - 1_000));
    expect(look()['skin']).toBe('stone');
    await act(() => vi.advanceTimersByTimeAsync(1_500));
    expect(look()['skin']).toBe('dawn');

    skin = 'beacon';
    await act(() => vi.advanceTimersByTimeAsync(lookAgainMs + 500));
    reachable = false;
    await act(() => vi.advanceTimersByTimeAsync(lookAgainMs + 500));
    expect(look()['skin']).toBe('beacon');
  });

  it('UIO-U-191 after the sign-in the look follows what is read for the person: a publish in this window shows at once', async () => {
    let skin = 'ocean';
    const known: { client?: QueryClient } = {};
    function Probe() {
      known.client = useQueryClient();
      return null;
    }
    await renderOperation({
      extensions: [{ id: 'probe', topBar: <Probe /> } as OperationExtension],
      routes: { 'GET /api/v1/system/info': () => ({ siteName: 'HQ', appearance: { skin } }) },
    });
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText('Login'), 'admin');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    await waitFor(() => expect(known.client).toBeDefined());
    skin = 'stone';
    await act(() => known.client?.invalidateQueries({ queryKey: ['/api/v1/system/info'] }));
    await waitFor(() => expect(look()['skin']).toBe('stone'));
  });

  it('UIO-U-212 its own colours come with it and begin the next start; without them the skin is as it was', async () => {
    const own = { dark: { 'state-normal': '#4488ff' } };
    let colours: typeof own | undefined = own;
    const known: { client?: QueryClient } = {};
    function Probe() {
      known.client = useQueryClient();
      return null;
    }
    const h = await renderOperation({
      signedIn: true,
      extensions: [{ id: 'probe', topBar: <Probe /> } as OperationExtension],
      routes: {
        'GET /api/v1/system/info': () => ({
          siteName: 'HQ',
          appearance: { skin: 'ocean', ...(colours === undefined ? {} : { colours }) },
        }),
      },
    });
    const shown = () => document.documentElement.style.getPropertyValue('--wp-state-normal');
    await waitFor(() => expect(shown()).toBe('#4488ff'));
    expect(rememberedColours(h.storage)).toEqual(own);

    colours = undefined;
    await act(() => known.client?.invalidateQueries({ queryKey: ['/api/v1/system/info'] }));
    await waitFor(() => expect(shown()).not.toBe('#4488ff'));
    expect(rememberedColours(h.storage)).toEqual({});
    expect([null, 'x', 'null', '[1'].map((text) => rememberedColours({ get: () => text }))).toEqual([{}, {}, {}, {}]);
  });
});
