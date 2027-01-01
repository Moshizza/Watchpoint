import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import type { ApiClient } from '@watchpoint/api-client';
import { ApiClientProvider } from '@watchpoint/api-client/react';
import { initI18n } from '@watchpoint/i18n';
import type { Location } from '@watchpoint/model';
import type { ReactNode } from 'react';
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { NavTree, type NavNode } from '../explorer/NavTree.tsx';
import { TransferDialog } from '../alarms/dialogs.tsx';
import { usePeopleNames } from '../reports/hooks.ts';
import { PlanSearch } from '../synoptics/PlanSearch.tsx';
import type { KeptQuery } from './keptQuery.ts';
import { useConnections, useDeviceChildren, useDeviceCustomFields, useLocations, useServers } from './queries.ts';

beforeAll(() => initI18n({ culture: 'en' }));
afterEach(cleanup);
const all = Array.from({ length: 2500 }, (_, index) => ({ id: String(index), name: `N${String(index)}` }));
/** 100 at once when nobody says how many, never more than 1,000; with `id`, those. */
const request = (_: string, path: string) => {
  const { searchParams } = new URL(path, 'http://server');
  const ids = searchParams.getAll('id');
  if (ids.length > 100) {
    return Promise.reject(new Error('too many ids'));
  }
  const found = ids.length === 0 ? all : all.filter(({ id }) => ids.includes(id));
  const from = Number(searchParams.get('cursor') ?? 0);
  const to = from + Math.min(Number(searchParams.get('limit') ?? 100), 1000);
  return Promise.resolve({ items: found.slice(from, to), nextCursor: to < found.length ? String(to) : null });
};
const wrapper = ({ children }: { children: ReactNode }) => (
  <QueryClientProvider client={new QueryClient()}>
    <ApiClientProvider client={{ request } as unknown as ApiClient}>{children}</ApiClientProvider>
  </QueryClientProvider>
);

type Whole = KeptQuery<{ items: readonly { id: string }[] }>;
const none = {} as Whole;

describe('lists of the operation side that are needed as a whole', () => {
  it.each<[string, () => Whole]>([
    ['places', () => useLocations() as KeptQuery<{ items: Location[] }>],
    ['servers', useServers],
    ['connections', useConnections],
    ['devices of an open server', () => useDeviceChildren([{ server: 's', roots: true }])[0] ?? none],
  ])('UIO-U-175 all %s are read, however many pages they have', async (_, read) => {
    const { result } = renderHook(read, { wrapper });
    await waitFor(() => expect(result.current.data?.items).toHaveLength(all.length));
  });

  it('UIO-U-175 all custom fields, and the names of more people than one request may ask for', async () => {
    const fields = renderHook(() => useDeviceCustomFields(true), { wrapper });
    await waitFor(() => expect(fields.result.current.data?.items).toHaveLength(all.length));
    const chosen = all.slice(0, 180).map(({ id }) => id);
    const names = renderHook(() => usePeopleNames('users', chosen, true), { wrapper });
    await waitFor(() => expect(names.result.current.data?.items).toHaveLength(180));
  });

  it('UIO-U-176 an alarm can be given to each user and each group', async () => {
    render(<TransferDialog open onOpenChange={() => undefined} onTransfer={() => undefined} />, { wrapper });
    const target = () => screen.getByTestId<HTMLSelectElement>('transfer-target');
    await waitFor(() => expect(target().options).toHaveLength(all.length + 1));
    fireEvent.click(screen.getByRole('radio', { name: 'Group' }));
    expect(target().options).toHaveLength(all.length + 1);
  });

  it('UIO-U-177 a search that stops before the last match says so', () => {
    render(<PlanSearch entries={all} onChoose={() => undefined} onClose={() => undefined} />, { wrapper });
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'N1' } });
    expect(screen.getByText(/^There are more\./)).toBeDefined();
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'N1234' } });
    expect(screen.queryByText(/^There are more\./)).toBeNull();
  });

  it('UIO-U-178 a node with 20,000 devices draws the rows on screen only, and the keys go through all of them', () => {
    const node = (id: string): NavNode => ({ id, label: `Device ${id}`, kind: 'device', hasChildren: false });
    const devices = Array.from({ length: 20_000 }, (_, index) => node(String(index + 1)));
    const nodes: NavNode[] = [{ ...node('s'), label: 'Server', hasChildren: true }];
    let visible: readonly NavNode[] = [];
    const chosen: string[] = [];
    render(
      <NavTree
        label="Servers"
        nodes={nodes}
        lazyChildren={new Map([['s', { nodes: devices }]])}
        onSelect={({ id }) => chosen.push(id)}
        onVisible={(now) => {
          visible = now;
        }}
      />,
      { wrapper },
    );
    fireEvent.click(screen.getByRole('button', { name: 'Expand' }));
    const rows = screen.getAllByRole('treeitem');
    expect(rows.length).toBeLessThan(50);
    expect(visible).toHaveLength(rows.length);
    // Who does not see the page hears how many there are.
    expect(rows[3]?.getAttribute('aria-posinset')).toBe('3');
    expect(rows[3]?.getAttribute('aria-setsize')).toBe('20000');
    const tree = screen.getByRole('tree');
    for (let step = 0; step < 300; step += 1) {
      fireEvent.keyDown(tree, { key: 'ArrowDown' });
    }
    // The focus stays with the tree, which says on which row one is.
    const on = document.getElementById(tree.getAttribute('aria-activedescendant') ?? '');
    expect(on?.textContent).toBe('Device 300');
    fireEvent.keyDown(tree, { key: 'Enter' });
    expect(chosen).toEqual(['300']);
  });
});
