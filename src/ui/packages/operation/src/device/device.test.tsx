import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { device, liveState, loc } from '../test-support/fixtures.ts';
import { problem, renderOperation } from '../test-support/harness.tsx';

const detail = {
  ...device('d1', 'Front door', { maintenance: true, serverId: 'srv-1' }),
  tags: [],
  attributes: {
    pollInterval: { k: 'dur', v: 'PT1H30M' },
    label: { k: 'obj', v: { default: 'Main entrance', translations: { fr: 'Entrée principale' } } },
    channels: { k: 'int', v: 12 },
  },
  customFields: { owner: { k: 'str', v: 'Facilities' } },
};
const typesBundle = {
  types: { door: { sensor: { name: 'Door sensor' } } },
  capabilities: {
    door: {
      name: 'Door',
      properties: {
        position: { name: 'Position', values: { open: 'Open', forced: 'Forced open' } },
        battery: { name: 'Battery' },
      },
    },
    health: {
      name: 'Health',
      properties: {
        faults: { name: 'Faults', values: { tamper: 'Tamper detected' } },
        connectivity: { name: 'Connectivity', values: { online: 'Online' } },
      },
    },
  },
};
const routes = {
  'GET /api/v1/locations': () => ({
    items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B')],
    nextCursor: null,
  }),
  'GET /api/v1/servers': () => ({
    items: [
      {
        id: 'srv-1',
        connectionId: 'c',
        name: null,
        displayName: 'NVR 1',
        vendorName: '',
        nativeId: 'n',
        locationId: 'loc-a',
        enabled: true,
        maintenance: false,
      },
    ],
    nextCursor: null,
  }),
  'GET /api/v1/devices/{id}': ({ url }: { url: URL }) =>
    url.pathname.endsWith('/d2') ? device('d2', 'Lobby camera') : detail,
  'GET /api/v1/devices/{id}/state': () => ({
    lastEvents: { 'door.forced': { time: '2026-01-02T10:00:00Z', severity: 'alarm' } },
  }),
  'GET /api/v1/devices/{id}/links': () => ({
    items: [{ id: 'l1', kind: 'camera-of', fromId: 'd1', toId: 'd2' }],
    nextCursor: null,
  }),
  'GET /api/v1/devices': () => ({ items: [device('c1', 'Child sensor', { parentId: 'd1' })], nextCursor: null }),
};
const prop = (value: object, quality = 'good', lastSeen: string | null = null) => ({
  value,
  quality,
  sourceTime: '2026-01-02T10:00:00Z',
  receivedTime: '2026-01-02T10:00:01Z',
  lastSeen,
  sequence: 1,
});

async function openDevice(extra: Record<string, unknown> = {}, culture: 'en' | 'fr' | 'ar' | 'en-XA' | 'ar-XB' = 'en') {
  const h = await renderOperation({
    signedIn: true,
    culture,
    typesBundle,
    initialEntries: ['/devices/d1'],
    routes: { ...routes, ...extra },
  });
  await screen.findByRole('heading', { name: 'Front door' });
  return h;
}
const live = async (h: Awaited<ReturnType<typeof openDevice>>, state: object) => {
  // The device is subscribed a moment after it renders (interest is batched).
  await waitFor(() => {
    expect(h.live.subscriptions.has('devices')).toBe(true);
  });
  act(() => {
    h.live.emitSnapshot('devices', [state], 1);
  });
};

describe('device page', () => {
  it('UIO-U-022 header shows state, cause, breadcrumb and flags', async () => {
    const h = await openDevice();
    await live(h, liveState('d1', 'alarm', { cause: 'door.position', serverUnavailable: true }));
    await waitFor(() => {
      expect(screen.getByTestId('state-cause').textContent?.replace(/[\u2066-\u2069]/g, '')).toBe('Cause: Position');
    });
    const article = screen.getByRole('article');
    expect(within(article).getAllByText('Alarm').length).toBeGreaterThan(0);
    const crumbs = screen.getByRole('navigation', { name: 'Location' });
    expect(
      within(crumbs)
        .getAllByRole('link')
        .map((l) => l.textContent),
    ).toEqual(['Campus', 'Building B']);
    expect(crumbs.textContent).toContain('NVR 1');
    expect(
      within(screen.getByRole('list', { name: 'Flags' }))
        .getAllByRole('listitem')
        .map((i) => i.textContent),
    ).toEqual(['Maintenance', 'Server unavailable']);
  });

  it('UIO-U-023 overview groups properties by capability with translated names', async () => {
    const h = await openDevice();
    live(
      h,
      liveState('d1', 'normal', {
        properties: { 'door.position': prop({ k: 'enum', v: 'forced' }), 'door.battery': prop({ k: 'int', v: 87 }) },
      }),
    );
    const section = await screen.findByRole('region', { name: 'Door' });
    expect(within(section).getByText('Position')).not.toBeNull();
    expect(within(section).getByText('Forced open')).not.toBeNull();
    expect(within(section).getByText('Battery')).not.toBeNull();
    expect(within(section).getByText('87')).not.toBeNull();
  });

  it('UIO-U-096 measurement value shows the unit of the device attribute unit', async () => {
    const withUnit = { ...detail, attributes: { ...detail.attributes, unit: { k: 'str', v: 'Cel' } } };
    const h = await openDevice({ 'GET /api/v1/devices/{id}': () => withUnit });
    live(
      h,
      liveState('d1', 'normal', {
        properties: { 'measurement.value': prop({ k: 'dec', v: '35.2' }), 'door.battery': prop({ k: 'int', v: 87 }) },
      }),
    );
    const value = await screen.findByTestId('property-measurement.value');
    await waitFor(() => {
      expect(value.textContent).toContain('35.2\u00a0°C');
    });
    // The unit attribute applies to measurement.value only.
    expect(screen.getByTestId('property-door.battery').textContent).not.toContain('°C');
  });

  it('UIO-U-024 stale and uncertain quality rendering', async () => {
    const h = await openDevice();
    live(
      h,
      liveState('d1', 'normal', {
        properties: {
          'door.position': prop({ k: 'enum', v: 'open' }, 'uncertain'),
          'door.battery': prop({ k: 'int', v: 5 }, 'stale', '2026-01-02T09:00:00Z'),
        },
      }),
    );
    const position = await screen.findByTestId('property-door.position');
    expect(position.getAttribute('data-quality')).toBe('uncertain');
    expect(within(position).getByTestId('quality-marker').textContent).toBe('Uncertain');
    const battery = screen.getByTestId('property-door.battery');
    expect(within(battery).getByTestId('stale-marker')).not.toBeNull();
    expect(within(position).queryByTestId('stale-marker')).toBeNull();
  });

  it('UIO-U-025 health section with translated faults', async () => {
    const h = await openDevice();
    live(
      h,
      liveState('d1', 'fault', {
        health: {
          connectivity: 'online',
          faults: ['tamper', 'unknownFault'],
          reason: null,
          lastContact: '2026-01-02T10:00:00Z',
          since: null,
        },
      }),
    );
    const health = await screen.findByRole('region', { name: 'Health' });
    expect(within(health).getByText('Online')).not.toBeNull();
    expect(within(health).getByText('Tamper detected')).not.toBeNull();
    expect(within(health).getByText('unknownFault')).not.toBeNull();
  });

  it('UIO-U-026 last events section', async () => {
    const h = await openDevice();
    await live(h, liveState('d1', 'normal'));
    const events = await screen.findByRole('region', { name: 'Last events' });
    await waitFor(() => {
      expect(within(events).getAllByRole('listitem')).toHaveLength(1);
    });
    expect(within(events).getByRole('listitem').getAttribute('data-severity')).toBe('alarm');
  });

  it('UIO-U-027 children and links tabs', async () => {
    const user = userEvent.setup();
    await openDevice();
    await user.click(screen.getByRole('tab', { name: 'Children' }));
    expect(await screen.findByText('Child sensor')).not.toBeNull();
    await user.click(screen.getByRole('tab', { name: 'Links' }));
    const group = await screen.findByRole('region', { name: 'camera-of' });
    expect(await within(group).findByRole('link', { name: 'Lobby camera' })).not.toBeNull();
  });

  it('UIO-U-028 attributes tab formats durations, numbers and localized names', async () => {
    const user = userEvent.setup();
    await openDevice();
    await user.click(screen.getByRole('tab', { name: 'Attributes' }));
    const attributes = await screen.findByRole('region', { name: 'Attributes' });
    expect(within(attributes).getByText('Main entrance')).not.toBeNull();
    expect(within(attributes).getByText('12')).not.toBeNull();
    expect(within(attributes).getByText(/1\s*h/i)).not.toBeNull();
    expect(within(screen.getByRole('region', { name: 'Custom fields' })).getByText('Facilities')).not.toBeNull();
  });

  it('UIO-U-029 unknown device id shows the not found view', async () => {
    await renderOperation({
      signedIn: true,
      initialEntries: ['/devices/nope'],
      routes: { ...routes, 'GET /api/v1/devices/{id}': () => problem(404, 'registry.device.not_found') },
    });
    expect((await screen.findByTestId('not-found')).textContent).toContain('Device not found');
  });

  it('UIO-U-030 pseudo-locale render of explorer and device page has no untranslated text', async () => {
    const user = userEvent.setup();
    const data = new Set([
      // Data and server-provided type texts are not part of the UI bundles.
      'Door',
      'Position',
      'Open',
      'Online',
      'Tamper detected',
      'door.forced',
      'Campus / Building B',
      'channels',
      'label',
      'Main entrance',
      'pollInterval',
      'owner',
      'Front door',
      'Child sensor',
      'Campus',
      'Building B',
      'NVR 1',
      'Door sensor',
      'Administrator',
      'Main campus',
      'Lobby camera',
      '/',
      'camera-of',
      'Facilities',
    ]);
    const pseudo = { 'en-XA': /^\[.*~.*\]$/s, 'ar-XB': /^⟦.*⟧$/s } as const;
    for (const culture of ['en-XA', 'ar-XB'] as const) {
      const h = await openDevice({}, culture);
      await live(
        h,
        liveState('d1', 'fault', {
          cause: 'door.position',
          health: { connectivity: 'online', faults: ['tamper'], reason: null, lastContact: null, since: null },
        }),
      );
      const untranslated: string[] = [];
      const check = () => {
        for (const element of document.body.querySelectorAll('*')) {
          const own = [...element.childNodes]
            .filter((node) => node.nodeType === Node.TEXT_NODE)
            .map((node) => node.textContent?.replace(/[\u2066-\u2069]/g, '').trim() ?? '')
            .filter((text) => text !== '');
          const attributes = ['aria-label', 'placeholder', 'title'].flatMap((name) => element.getAttribute(name) ?? []);
          for (const text of [...own, ...attributes]) {
            if (!pseudo[culture].test(text) && !data.has(text) && /\p{L}/u.test(text) && !/^\d/.test(text)) {
              untranslated.push(text);
            }
          }
        }
      };
      // Every tab: Children renders the explorer's device list, with its filters and columns.
      const article = screen.getByRole('article');
      for (const tab of within(article).getAllByRole('tab')) {
        await user.click(tab);
        await new Promise((resolve) => setTimeout(resolve, 50));
        check();
      }
      expect([...new Set(untranslated)]).toEqual([]);
      h.unmount();
    }
  });
});
