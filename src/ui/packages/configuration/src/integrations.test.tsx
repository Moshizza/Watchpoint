import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import appAr from '../../i18n/locales/ar/app.json' with { type: 'json' };
import appEn from '../../i18n/locales/en/app.json' with { type: 'json' };
import appFr from '../../i18n/locales/fr/app.json' with { type: 'json' };
import type { ConnectionRecord } from './integrations/integrationsApi.ts';
import { locationNamed, reviewItems } from './integrations/discovery.ts';
import { decodeConnection, decodeJob } from './integrations/live.ts';
import { compareVersions, docFor, signatureOf } from './integrations/packageState.ts';
import {
  durationSeconds,
  initialValues,
  plainSchema,
  rowsOfCsv,
  settingsDocument,
  settingsFields,
  settingsProblems,
} from './integrations/settings.ts';
import { timelineSegments } from './integrations/StateTimeline.tsx';
import { testSteps } from './integrations/testSteps.ts';
import {
  acme,
  connection,
  discoveredData,
  integrationPermissions,
  packagesData,
  inventoryData,
  pkg,
  reconciliationData,
  renderIntegrations,
  settingsData,
  type IntegrationOptions,
} from './test-support/integrations.tsx';
import { locationsData, tagsData } from './test-support/registry.tsx';

type Harness = Awaited<ReturnType<typeof renderIntegrations>>;

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;
const button = (text: string) => screen.findByRole('button', { name: named(text) });
const sent = (h: Harness, method: string, path: string) =>
  h.server.requests.filter((r) => r.method === method && r.url.pathname === path);
const packagesPage = '/config/integrations/packages';
const connectionPage = '/config/integrations/connections/c1';

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

/** XMLHttpRequest whose upload is driven by the test (`client.upload` needs its progress events). */
function stubUpload(status: number, body: unknown) {
  const uploads: { progress(loaded: number): void; finish(): void }[] = [];
  class FakeXhr {
    status = status;
    responseText = JSON.stringify(body);
    upload: { onprogress?: (e: { lengthComputable: boolean; loaded: number; total: number }) => void } = {};
    onload?: () => void;
    open = vi.fn();
    setRequestHeader = vi.fn();
    send = () => {
      uploads.push({
        progress: (loaded) => this.upload.onprogress?.({ lengthComputable: true, loaded, total: 100 }),
        finish: () => this.onload?.(),
      });
    };
  }
  vi.stubGlobal('XMLHttpRequest', FakeXhr);
  return uploads;
}

const upload = async (h: Harness, uploads: { finish(): void }[]) => {
  const user = userEvent.setup();
  await user.click(await button('Install a package'));
  const dialog = await screen.findByTestId('install-dialog');
  await user.upload(within(dialog).getByLabelText(/Drop a .wpkg file/), new File(['x'], 'nvr.wpkg'));
  await waitFor(() => {
    expect(uploads).toHaveLength(1);
  });
  return { user, dialog, h };
};

describe('packages', () => {
  it('UIF-U-031 packages grid states and signature badges (dev-signed warning)', async () => {
    await renderIntegrations({ initialEntries: [packagesPage] });
    const grid = await screen.findByTestId('data-grid');
    await within(grid).findAllByText('Acme video');
    const row = (text: string) => within(grid).getByText(text).closest('[role="row"]') as HTMLElement;
    const marks = (text: string) => {
      const found = within(row(text));
      const signature = found.getByTestId('package-signature');
      return [found.getByTestId('package-state').textContent, signature.textContent, signature.dataset['tone']];
    };

    // 1.10.0 is newer than 1.2.0: versions compare as numbers, and the older active one is superseded.
    expect(marks('1.10.0')).toEqual(['Active', 'Signed', 'good']);
    expect(marks('1.2.0')).toEqual(['Superseded', 'Signed', 'good']);
    expect(marks('1.0.0')).toEqual(['Active', 'Delivered with Watchpoint', 'good']);
    expect(marks('0.1.0')).toEqual(['Active', 'Development key', 'bad']);
    expect(marks('2.0.0')).toEqual(['Invalid', 'Not signed', 'bad']);
    expect(marks('3.0.0')).toEqual(['Disabled', 'Signed', 'good']);
    expect(row('1.10.0').textContent).toContain('1 connection');
    expect(row('1.2.0').textContent).toContain('No connection');
    expect(row('1.10.0').textContent).toContain('Acme NVR');
    expectNoUntranslatedText(document.body);

    expect(compareVersions('1.0.0-beta.2', '1.0.0-beta.11')).toBeLessThan(0);
    expect(compareVersions('1.0.0', '1.0.0-rc.1')).toBeGreaterThan(0);
    // A package refused before its signature was checked claims nothing about it.
    expect(
      signatureOf(
        pkg('x', '1.0.0', {
          state: 'invalid',
          problems: [{ severity: 'error', source: '', path: '', code: 'irt.package.unreadable', args: {} }],
        }),
      ),
    ).toBe('unknown');
  });

  it('UIF-U-125 packages and connections sort by their headers, by keyboard too', async () => {
    const user = userEvent.setup();
    await renderIntegrations({
      initialEntries: [packagesPage],
      connections: [connection(), connection({ id: 'c9', name: { default: 'Annex recorder', translations: {} } })],
    });
    const grid = await screen.findByTestId('data-grid');
    await within(grid).findAllByText('Acme video');
    const column = (index: number) =>
      within(grid)
        .getAllByRole('row')
        .slice(1)
        .map((row) => row.querySelectorAll('td')[index]?.textContent ?? '');
    const header = (name: string) => within(grid).getByRole('columnheader', { name });
    // Versions sort as versions: 1.10.0 is after 1.2.0.
    within(header('Version')).getByRole('button').focus();
    await user.keyboard('{Enter}');
    const ascending = column(1);
    expect(header('Version').getAttribute('aria-sort')).toBe('ascending');
    expect(ascending.indexOf('1.2.0')).toBeLessThan(ascending.indexOf('1.10.0'));
    await user.keyboard(' ');
    expect(column(1)).toEqual([...ascending].reverse());
    // A column that cannot be sorted is no button.
    expect(within(header('Signature')).queryByRole('button')).toBeNull();

    await user.click(screen.getByRole('link', { name: named('Connections') }));
    const connections = await screen.findByTestId('data-grid');
    const name = await within(connections).findByRole('button', { name: 'Name' });
    const names = () =>
      within(connections)
        .getAllByRole('row')
        .slice(1)
        .map((row) => row.querySelector('td')?.textContent ?? '');
    await waitFor(() => {
      expect(names().length).toBeGreaterThan(1);
    });
    const byName = names();
    await user.click(name);
    expect(names()).toEqual(byName);
    await user.click(name);
    expect(names()).toEqual([...byName].reverse());
  });

  it('UIF-U-032 package details renders sanitised Markdown docs', async () => {
    const doc = [
      '# Acme setup',
      '<script>window.hacked = true</script>',
      '<img src="x" onerror="window.hacked = true">',
      '[bad](javascript:alert(1)) and [site](https://acme.test/help)',
      '![tracker](https://evil.test/pixel.png)',
    ].join('\n\n');
    const h = await renderIntegrations({
      initialEntries: [`${packagesPage}/${acme}/1.10.0`],
      routes: {
        'GET /api/v1/packages/{id}/versions/{version}': () => ({
          ...pkg(acme, '1.10.0'),
          docs: ['README.fr.md', 'README.md'],
        }),
        'GET /api/v1/packages/{id}/versions/{version}/docs/{path}': () =>
          new Response(doc, { status: 200, headers: { 'Content-Type': 'text/markdown' } }),
      },
    });
    const docs = await screen.findByTestId('package-docs');
    expect(await within(docs).findByRole('heading', { name: 'Acme setup' })).toBeTruthy();
    expect(sent(h, 'GET', `/api/v1/packages/${acme}/versions/1.10.0/docs/README.md`)).toHaveLength(1);
    expect(docs.querySelector('script, img, iframe, [onerror]')).toBeNull();
    expect(docs.innerHTML).not.toContain('javascript:');
    expect(within(docs).getAllByRole('link')).toHaveLength(1);
    expect(within(docs).getByRole('link', { name: 'site' }).getAttribute('rel')).toContain('noopener');
    expect(docFor(['README.md', 'README.fr.md'], 'fr')).toBe('README.fr.md');
    expect(docFor(['README.md', 'README.fr.md'], 'ar')).toBe('README.md');

    // Versions with enable/disable; disabling one that is in use asks first.
    const user = userEvent.setup();
    await user.click(await button('Disable version 1.10.0'));
    expect(sent(h, 'POST', `/api/v1/packages/${acme}/versions/1.10.0/disable`)).toHaveLength(0);
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Disable' }));
    await waitFor(() => {
      expect(sent(h, 'POST', `/api/v1/packages/${acme}/versions/1.10.0/disable`)).toHaveLength(1);
    });
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-150 removing a version asks first, sends DELETE and shows a refusal', async () => {
    const h = await renderIntegrations({
      initialEntries: [`${packagesPage}/${acme}/1.10.0`],
      routes: {
        'GET /api/v1/packages/{id}/versions/{version}': () => ({ ...pkg(acme, '1.10.0'), docs: [] }),
        'DELETE /api/v1/packages/{id}/versions/{version}': () =>
          problem(409, 'irt.package.in_use', { args: { package: acme, version: '1.10.0', count: 2 } }),
      },
    });
    const user = userEvent.setup();
    await user.click(await button('Remove version 1.10.0'));
    expect(sent(h, 'DELETE', `/api/v1/packages/${acme}/versions/1.10.0`)).toHaveLength(0);
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('removed from every node');
    const confirm = within(dialog).getByRole('button', { name: 'Remove' });
    expect(within(screen.getByTestId('confirm-dialog')).getByTestId('destructive-sign')).toBeTruthy();
    await user.click(confirm);
    expect(await screen.findByText(/used by 2 connections and cannot be removed/)).toBeTruthy();
    expect(sent(h, 'DELETE', `/api/v1/packages/${acme}/versions/1.10.0`)).toHaveLength(1);
  });

  it('UIF-U-235 the page of a package that was removed leads back to the packages', async () => {
    const h = await renderIntegrations({
      initialEntries: [`${packagesPage}/${acme}/1.10.0`],
      routes: { 'DELETE /api/v1/packages/{id}/versions/{version}': () => ({}) },
    });
    const user = userEvent.setup();
    await user.click(await button('Remove version 1.10.0'));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Remove' }));
    await waitFor(() => {
      expect(sent(h, 'DELETE', `/api/v1/packages/${acme}/versions/1.10.0`)).toHaveLength(1);
    });
    expect(await button('Install a package')).toBeTruthy();
  });

  it('UIF-U-033 install dialog upload progress and verification result before enable', async () => {
    const record = pkg(acme, '2.0.0', { signedByDevelopmentKey: true });
    const uploads = stubUpload(201, record);
    const h = await renderIntegrations({
      initialEntries: [packagesPage],
      routes: { 'POST /api/v1/packages/{id}/versions/{version}/disable': () => ({ ...record, state: 'disabled' }) },
    });
    const { user, dialog } = await upload(h, uploads);
    act(() => uploads[0]?.progress(40));
    expect(within(dialog).getByRole('progressbar').getAttribute('value')).toBe('0.4');
    expect(plain(dialog.textContent)).toContain('Sending nvr.wpkg');
    act(() => uploads[0]?.progress(100));
    expect(dialog.textContent).toContain('Checking the package');
    act(() => uploads[0]?.finish());

    const result = await within(dialog).findByTestId('install-result');
    expect(plain(result.textContent)).toContain('Acme video 2.0.0');
    expect(within(result).getByTestId('package-signature').textContent).toBe('Development key');
    expect(within(result).getByRole('alert').textContent).toContain('development key');
    // Both decisions are equally close (same place, same weight).
    const disable = within(dialog).getByRole('button', { name: 'Disable' });
    const keep = within(dialog).getByRole('button', { name: 'Keep enabled' });
    expect(disable.parentElement).toBe(keep.parentElement);
    expect(disable.className).toBe(keep.className);
    expectNoUntranslatedText(document.body);
    await user.click(disable);
    await waitFor(() => {
      expect(sent(h, 'POST', `/api/v1/packages/${acme}/versions/2.0.0/disable`)).toHaveLength(1);
      expect(screen.queryByTestId('install-dialog')).toBeNull();
    });
  });

  it('UIF-U-033 a refused package shows its problems and offers no enable', async () => {
    const uploads = stubUpload(
      422,
      pkg('bad.pkg', '1.0.0', {
        state: 'invalid',
        problems: [{ severity: 'error', source: 'signature.sig', path: '', code: 'irt.package.unsigned', args: {} }],
      }),
    );
    const h = await renderIntegrations({ initialEntries: [packagesPage] });
    const { dialog } = await upload(h, uploads);
    act(() => uploads[0]?.finish());
    const result = await within(dialog).findByTestId('install-result');
    expect(result.textContent).toContain('The package was refused.');
    expect(within(result).getByTestId('package-problems').textContent).toContain('The package is not signed.');
    expect(within(dialog).queryByRole('button', { name: /enable/i })).toBeNull();
  });

  it('UIF-U-034 install gated by config.integrations.install', async () => {
    const permissions = integrationPermissions.filter((code) => code !== 'config.integrations.install');
    const h = await renderIntegrations({ initialEntries: [packagesPage], permissions });
    await within(await screen.findByTestId('data-grid')).findAllByText('Acme video');
    expect(screen.queryByRole('button', { name: 'Install a package' })).toBeNull();
    h.unmount();

    await renderIntegrations({ initialEntries: [`${packagesPage}/${acme}/1.10.0`], permissions });
    await screen.findByTestId('version-1.10.0');
    expect(screen.queryByRole('button', { name: named('Disable version 1.10.0') })).toBeNull();
  });
});

const openWizard = (options: IntegrationOptions = {}) =>
  renderIntegrations({ initialEntries: ['/config/integrations/new'], ...options });

type User = ReturnType<typeof userEvent.setup>;

async function toSettings(user: User) {
  await user.click(await screen.findByRole('button', { name: /Acme NVR/ }));
  await user.click(await button('Next'));
  return screen.findByTestId('settings-form');
}

async function toTest(user: User) {
  const form = await toSettings(user);
  await user.type(within(form).getByLabelText(/^Host/), 'nvr.local');
  await user.type(screen.getByLabelText(/^Password/), 's3cret');
  await user.click(await button('Next'));
  return screen.findByTestId('wizard-test');
}

async function toPlacement(user: User) {
  await toTest(user);
  await user.click(await button('Test the connection'));
  await screen.findByTestId('test-result');
  await user.click(await button('Next'));
  return screen.findByTestId('wizard-placement');
}

/** Creates the connection and lets it connect. */
async function toDiscovery(user: User, h: Harness) {
  const placement = await toPlacement(user);
  await user.selectOptions(within(placement).getByLabelText('Default location'), 'bldg');
  await user.click(await button('Create and start'));
  await screen.findByTestId('wizard-discovery');
  act(() => {
    h.live.emitSnapshot(
      'connections',
      [
        {
          id: 'c2',
          state: 'connected',
          reasonKey: null,
          since: '2026-12-20T09:00:00.000Z',
          restartCount: 0,
          lastConnectedAt: null,
        },
      ],
      1,
    );
  });
}

const jobRoutes = {
  'GET /api/v1/jobs/{id}': () => ({
    jobId: 'job-1',
    kind: 'irt.discovery',
    status: 'succeeded',
    progress: 100,
    progressMessageKey: null,
    result: inventoryData,
    error: null,
  }),
};

async function toReview(user: User, options: IntegrationOptions = {}) {
  const h = await openWizard({ ...options, routes: { ...jobRoutes, ...options.routes } });
  await toDiscovery(user, h);
  const review = await screen.findByTestId('discovery-review');
  await within(review).findByText('Encoder');
  return { h, review };
}

describe('connection wizard', () => {
  it('UIF-U-123 a member a nested object no longer declares is not sent back', () => {
    const fields = settingsFields({
      type: 'object',
      properties: {
        tls: { type: 'object', properties: { enabled: { type: 'boolean' }, mode: { type: 'string' } } },
        headers: { type: 'object' },
      },
    });
    const stored = { tls: { enabled: true, ciphers: 'x' }, headers: { any: 1 } };
    expect(settingsDocument(fields, initialValues(fields, stored), stored)).toEqual({
      tls: { enabled: true },
      headers: { any: 1 },
    });
  });

  it('UIF-U-035 wizard step 1 type search and filter', async () => {
    await openWizard();
    const user = userEvent.setup();
    const list = await screen.findByTestId('connector-choices');
    await within(list).findByText('Acme NVR');
    // Active packages only, the newest version of each.
    expect(within(list).getAllByRole('button')).toHaveLength(3);
    expect(plain(list.textContent)).toContain('Acme video 1.10.0');
    expect(plain(list.textContent)).not.toContain('1.2.0');
    expect(within(list).getAllByTestId('package-signature')).toHaveLength(1);

    await user.type(screen.getByRole('searchbox', { name: 'Search systems' }), 'probe');
    expect(within(list).getAllByRole('button')).toHaveLength(1);
    expect(list.textContent).toContain('Network probe');
    await user.clear(screen.getByRole('searchbox', { name: 'Search systems' }));
    await user.selectOptions(screen.getByRole('combobox', { name: 'Category' }), 'accessControl');
    expect(within(list).getAllByRole('button')).toHaveLength(1);
    expect(list.textContent).toContain('Dev door');
    expect((await button('Next')).hasAttribute('disabled')).toBe(true);
    await user.click(within(list).getByRole('button'));
    expect((await button('Next')).hasAttribute('disabled')).toBe(false);
  });

  it('UIF-U-036 wizard step 2 settings form from schema endpoint incl. secrets', async () => {
    const h = await openWizard();
    const user = userEvent.setup();
    const form = await toSettings(user);
    expect(within(form).getByRole('region', { name: 'Network' })).toBeTruthy();
    expect(within(form).getByLabelText<HTMLInputElement>(/^Port/).value).toBe('8000');
    // What the package grouped comes first.
    const before = within(form).getByLabelText(/^Host/).compareDocumentPosition(within(form).getByLabelText(/^Tls/));
    expect(before & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(within(form).queryByLabelText(/^Ca file/)).toBeNull();
    await user.click(within(form).getByLabelText(/^Tls/));
    expect(within(form).getByLabelText(/^Ca file/)).toBeTruthy();
    await user.click(within(form).getByLabelText(/^Tls/));

    // Nothing leaves the step while required values are missing.
    await user.click(await button('Next'));
    expect(screen.queryByTestId('wizard-test')).toBeNull();
    expect(screen.getAllByText('This field is required.').length).toBeGreaterThanOrEqual(2);

    await user.type(within(form).getByLabelText(/^Host/), 'nvr.local');
    const password = screen.getByLabelText<HTMLInputElement>(/^Password/);
    expect(password.type).toBe('password');
    await user.type(password, 's3cret');
    expect(password.value).toBe('s3cret');
    await user.type(
      screen.getByLabelText((text) => plain(text) === 'Name of a new Community'),
      'site-a',
    );
    await user.click(await button('Add'));
    await user.type(await screen.findByLabelText((text) => plain(text) === 'Community “site-a”'), 'public');
    await user.click(await button('Add a row'));
    await user.type(within(form).getByLabelText(named('Id, row 1')), 'ch1');
    await user.type(within(form).getByLabelText(named('Port, row 1')), '9000');
    expectNoUntranslatedText(document.body);

    await user.click(await button('Next'));
    await user.click(await button('Test the connection'));
    await screen.findByTestId('test-result');
    expect(sent(h, 'POST', '/api/v1/connections/test')[0]?.body).toEqual({
      packageId: acme,
      packageVersion: '1.10.0',
      serverType: 'acme.nvr',
      settings: { host: 'nvr.local', channels: [{ id: 'ch1', port: 9000 }] },
      secrets: { password: 's3cret', 'community:site-a': 'public' },
    });
  });

  it('UIF-U-036 the settings model: durations, untouched defaults, stored members, CSV rows', () => {
    const fields = settingsFields(settingsData.settings);
    expect(fields.map((f) => [f.key, f.widget, f.group, f.advanced])).toEqual([
      ['host', 'scalar', 'network', false],
      ['port', 'scalar', 'network', false],
      ['tls', 'scalar', '', false],
      ['caFile', 'scalar', '', false],
      ['polling/interval', 'duration', '', true],
      ['channels', 'table', '', false],
    ]);
    const values = initialValues(fields, { host: 'a', extra: 1 });
    expect(settingsDocument(fields, values, { host: 'a', extra: 1 })).toEqual({ host: 'a', extra: 1 });
    const slow = { ...values, 'polling/interval': 'PT0.1S' };
    const document = settingsDocument(fields, slow, { host: 'a' });
    expect(document).toEqual({ host: 'a', polling: { interval: 'PT0.1S' } });
    const plainSettings = plainSchema(settingsData.settings);
    expect(settingsProblems(settingsData.settings, plainSettings, document)).toEqual([
      {
        path: '/polling/interval',
        key: 'config.integrations.settings.minimumDuration',
        args: { seconds: 0.2 },
      },
    ]);
    expect(settingsProblems(settingsData.settings, plainSettings, { host: 'a', port: 0 }).map((p) => p.path)).toEqual([
      '/port',
    ]);
    expect([durationSeconds('PT0.25S'), durationSeconds('P1DT1M'), durationSeconds('5s')]).toEqual([
      0.25,
      86_460,
      undefined,
    ]);
    const channels = settingsData.settings.properties?.['channels'] ?? {};
    expect(
      rowsOfCsv(channels, [
        ['id', 'port', 'other'],
        ['a', '80', 'x'],
        ['', '', ''],
        ['b', '', ''],
      ]),
    ).toEqual([{ id: 'a', port: 80 }, { id: 'b' }]);
  });

  it('UIF-U-037 wizard step 3 test result steps; failure blocks unless save anyway', async () => {
    let answer: object = {
      success: false,
      failure: 'authenticationFailed',
      message: null,
      identity: null,
    };
    await openWizard({ routes: { 'POST /api/v1/connections/test': () => answer } });
    const user = userEvent.setup();
    await toTest(user);
    await user.click(await button('Test the connection'));
    const outcomes = async () => {
      const result = await screen.findByTestId('test-result');
      return ['reachability', 'authentication', 'version'].map(
        (step) => within(result).getByTestId(`test-${step}`).dataset['outcome'],
      );
    };
    expect(await outcomes()).toEqual(['passed', 'failed', 'notChecked']);
    expect(screen.getByTestId('test-result').textContent).toMatch(/The test failed \(.*\d\.\d.* s\)/);
    expect(screen.queryByRole('button', { name: 'Next' })).toBeNull();
    await user.click(await button('Continue anyway'));
    const dialog = await screen.findByRole('dialog');
    expect(screen.queryByTestId('wizard-placement')).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    // A success with a message is a warning: it does not block. The version was not reported.
    answer = { success: true, failure: null, message: { key: 'messages.slow', args: {} }, identity: null };
    await user.click(await button('Test again'));
    await waitFor(() => {
      expect(screen.getByTestId('test-result').dataset['outcome']).toBe('warning');
    });
    expect(await outcomes()).toEqual(['passed', 'passed', 'notChecked']);
    expect(screen.getByTestId('test-result').textContent).toContain('The recorder answers slowly.');
    expectNoUntranslatedText(document.body);
    await user.click(await button('Next'));
    expect(await screen.findByTestId('wizard-placement')).toBeTruthy();

    // Changed settings are untested settings.
    await user.click(await button('Previous'));
    await user.click(await button('Previous'));
    await user.type(await screen.findByLabelText(/^Host/), 'x');
    await user.click(await button('Next'));
    await user.click(await button('Continue anyway'));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Continue anyway' }));
    expect(await screen.findByTestId('wizard-placement')).toBeTruthy();

    const identity = { model: 'N1', version: '4.2', serial: null };
    expect(testSteps({ success: true, failure: null, message: null, identity }, false)).toEqual({
      reachability: 'passed',
      authentication: 'notChecked',
      version: 'passed',
    });
    expect(testSteps({ success: false, failure: 'internalError', message: null }, true)).toEqual({
      reachability: 'notChecked',
      authentication: 'notChecked',
      version: 'notChecked',
    });
  });

  it('UIF-U-038 wizard step 4 placement and host mode options', async () => {
    let refuse = true;
    const h = await openWizard({
      routes: {
        'GET /api/v1/hosts': () => ({
          items: [
            { id: 'h1', kind: 'remote', name: { default: 'Site B', translations: {} }, state: 'online', enabled: true },
            { id: 'h2', kind: 'remote', name: { default: 'Off', translations: {} }, state: 'offline', enabled: false },
            {
              id: 'h3',
              kind: 'isolated',
              name: { default: 'Local', translations: {} },
              state: 'online',
              enabled: true,
            },
          ],
          nextCursor: null,
        }),
        'POST /api/v1/connections': () =>
          refuse
            ? problem(400, 'common.validation.failed', {
                errors: [{ path: '/settings/host', code: 'acme.host_unknown', args: { host: 'nvr.local' } }],
              })
            : json(connection({ id: 'c2', status: { ...connection().status, state: 'starting' } }), 201),
      },
    });
    const user = userEvent.setup();
    const placement = await toPlacement(user);
    const mode = within(placement).getByLabelText('Where it runs');
    await within(mode).findByText('On a remote host');
    expect(
      within(mode)
        .getAllByRole('option')
        .map((o) => o.textContent),
    ).toEqual(['Automatic (recommended)', 'In the service', 'In its own process', 'On a remote host']);
    expect(within(placement).getByTestId<HTMLInputElement>('localized-default-input').value).toBe('Acme NVR');
    expect((await button('Create and start')).hasAttribute('disabled')).toBe(true);
    await user.selectOptions(within(placement).getByLabelText('Default location'), 'bldg');
    await user.click(within(placement).getByLabelText('Import new devices automatically'));
    await user.selectOptions(mode, 'remote');
    expect((await button('Create and start')).hasAttribute('disabled')).toBe(true);
    const host = within(placement).getByLabelText('Remote host');
    expect(within(host).queryByText('Off')).toBeNull();
    await user.selectOptions(host, 'h1');
    expect(placement.textContent).toContain('created and started at once');
    expectNoUntranslatedText(document.body);

    // The server's answer about a setting leads back to the field, with the connector's own text.
    await user.click(await button('Create and start'));
    expect(plain((await screen.findByTestId('wizard-settings')).textContent)).toContain('No recorder at nvr.local.');
    refuse = false;
    await user.click(await button('Next'));
    await user.click(await button('Next'));
    await user.click(await button('Create and start'));
    await screen.findByTestId('wizard-discovery');
    expect(sent(h, 'POST', '/api/v1/connections').at(-1)?.body).toEqual({
      packageId: acme,
      packageVersion: '1.10.0',
      serverType: 'acme.nvr',
      settings: { host: 'nvr.local' },
      secrets: { password: 's3cret' },
      name: { default: 'Acme NVR', translations: {} },
      locationId: 'bldg',
      autoImport: true,
      startNow: true,
      hostMode: 'remote',
      hostId: 'h1',
    });
  });

  it('UIF-U-039 wizard step 5 discovery job progress via jobs topic', async () => {
    let status = 'running';
    const h = await openWizard({
      routes: { 'GET /api/v1/jobs/{id}': () => ({ ...jobRoutes['GET /api/v1/jobs/{id}'](), status, progress: 0 }) },
    });
    const user = userEvent.setup();
    await toDiscovery(user, h);
    await waitFor(() => {
      expect(h.live.subscriptions.get('jobs')?.filter).toEqual({ ids: ['job-1'] });
      expect(sent(h, 'GET', '/api/v1/jobs/job-1').length).toBeGreaterThan(0);
    });
    const job = { id: 'job-1', status: 'running', progress: 0, progressMessageKey: null, errorCode: null };
    // No progress reported yet: an indeterminate bar, not 0 %.
    expect(screen.getByTestId('discovery-progress').hasAttribute('value')).toBe(false);
    act(() => {
      h.live.emitSnapshot('jobs', [job], 1);
      h.live.emitDelta('jobs', { ...job, progress: 35, progressMessageKey: 'jobs.irt.discovery.running' }, 2);
    });
    await waitFor(() => {
      expect(screen.getByTestId('discovery-progress').getAttribute('value')).toBe('35');
    });
    expectNoUntranslatedText(document.body);
    // The end arrives on the topic; the result is read from REST, then the registry's list is filled.
    status = 'succeeded';
    act(() => {
      h.live.emitDelta('jobs', { ...job, status: 'succeeded', progress: 100 }, 3);
    });
    await screen.findByTestId('discovery-review');
    expect(sent(h, 'POST', '/api/v1/connections/c2/rediscover')).toHaveLength(1);

    expect(
      decodeJob(['j', 'irt.discovery', 'failed', 40, null, 'irt.connection.not_running', [new Date(0), 60]]),
    ).toEqual({
      id: 'j',
      status: 'failed',
      progress: 40,
      progressMessageKey: null,
      errorCode: 'irt.connection.not_running',
    });
  });

  it('UIF-U-039 a failed discovery says why and can be tried again', async () => {
    let failed = true;
    const h = await openWizard({
      routes: {
        'GET /api/v1/jobs/{id}': () =>
          failed
            ? {
                ...jobRoutes['GET /api/v1/jobs/{id}'](),
                status: 'failed',
                result: null,
                error: { code: 'irt.connection.not_found', args: { connection: 'c2' } },
              }
            : jobRoutes['GET /api/v1/jobs/{id}'](),
        'POST /api/v1/connections/{id}/discover': () => ({ jobId: failed ? 'job-1' : 'job-2' }),
      },
    });
    const user = userEvent.setup();
    await toDiscovery(user, h);
    expect(plain((await screen.findByRole('alert')).textContent)).toContain('Connection c2 was not found.');
    failed = false;
    await user.click(await button('Try again'));
    expect(await screen.findByTestId('discovery-review')).toBeTruthy();
  });

  it('UIF-U-243 a discovery the node refuses is one message, read out once', async () => {
    const h = await openWizard({
      routes: {
        'POST /api/v1/connections/{id}/discover': () =>
          problem(409, 'irt.connection.not_found', { args: { connection: 'c2' } }),
      },
    });
    await toDiscovery(userEvent.setup(), h);
    const again = await button('Try again');
    const alerts = screen.getAllByRole('alert');
    expect(alerts).toHaveLength(1);
    expect(alerts[0]?.contains(again)).toBe(true);
    expect(alerts[0]?.textContent).toContain('Discovery failed.');
    expect(plain(alerts[0]?.textContent)).toContain('Connection c2 was not found.');
  });

  it('UIF-U-040 discovery review selection (all/none/subtree)', async () => {
    const user = userEvent.setup();
    const { review } = await toReview(user);
    const count = () => plain(within(review).getByTestId('review-count').textContent);
    const box = (name: string) =>
      within(review).getByRole<HTMLInputElement>('checkbox', { name: named(`Select ${name}`) });
    expect(count()).toBe('0 of 4 selected');
    await user.click(await button('Select all'));
    expect(count()).toBe('4 of 4 selected');
    expect(box('Recorder').checked).toBe(true);
    await user.click(await button('Select none'));
    expect(count()).toBe('0 of 4 selected');
    await user.click(box('Encoder'));
    expect(count()).toBe('3 of 4 selected');
    expect([box('Entrance').checked, box('Parking').checked, box('Roof').checked]).toEqual([true, true, false]);
    await user.click(box('Entrance'));
    expect(count()).toBe('2 of 4 selected');
    expect([box('Encoder').checked, box('Encoder').indeterminate, box('Recorder').indeterminate]).toEqual([
      false,
      true,
      true,
    ]);
    expect(box('Old camera').disabled).toBe(true);
    expectNoUntranslatedText(document.body);

    // Parents in a circle are still listed once.
    const [first] = discoveredData;
    if (first === undefined) {
      throw new Error('no data');
    }
    const circle = reviewItems([
      { ...first, nativeId: 'a', parentNativeId: 'b' },
      { ...first, nativeId: 'b', parentNativeId: 'a' },
    ]);
    expect(
      circle
        .filter((item) => item.kind === 'device')
        .map((item) => item.nativeId)
        .sort(),
    ).toEqual(['a', 'b']);
  });

  it('UIF-U-041 discovery review set location/tags for selection', async () => {
    const user = userEvent.setup();
    const { h, review } = await toReview(user);
    const row = (name: string) => plain(within(review).getByText(name).closest('[role="row"]')?.textContent);
    await user.click(within(review).getByRole('checkbox', { name: named('Select Roof') }));
    await user.selectOptions(within(review).getByRole('combobox', { name: 'Location' }), 'store');
    await user.click(await button('Set the location'));
    await user.click(await within(review).findByRole('checkbox', { name: 'Camera' }));
    await user.click(await button('Set the tags'));
    expect(row('Roof')).toContain('Campus › Store');
    expect(row('Roof')).toContain('Camera');
    expect(row('Encoder')).toContain('Campus › Building A');
    await user.click(await button('Select all'));
    await user.click(await button('Import 4 devices'));
    await screen.findByTestId('import-summary');
    expect(sent(h, 'POST', '/api/v1/connections/c2/discovered/import')[0]?.body).toEqual({
      nativeIds: ['enc', 'cam-1', 'cam-2', 'cam-3'],
      overrides: { 'cam-3': { locationId: 'store', tags: ['t-cam'] } },
      defaultLocation: 'bldg',
    });
  });

  it('UIF-U-258 a suggested place is shown, and used only when the person says so', async () => {
    const user = userEvent.setup();
    const places: Record<string, string> = { enc: 'building a', 'cam-1': 'STORE ', 'cam-3': 'Nowhere' };
    const { h, review } = await toReview(user, {
      routes: {
        'GET /api/v1/connections/{id}/discovered': () => ({
          items: discoveredData.map((d) => ({
            ...d,
            vendorAttributes:
              places[d.nativeId] === undefined ? {} : { suggestedLocation: { k: 'str', v: places[d.nativeId] } },
          })),
          nextCursor: null,
        }),
      },
    });
    const row = (name: string) => plain(within(review).getByText(name).closest('[role="row"]')?.textContent);
    await user.click(await button('Select all'));
    expect(row('Encoder'), 'suggested is where it goes anyway').not.toContain('Suggested');
    expect(row('Entrance')).toContain('Campus › Building ASuggested by the system: Campus › Store');
    expect(row('Parking')).not.toContain('Suggested');
    expect(row('Roof')).toContain('Campus › Building ASuggested by the system: Nowhere. No location');
    expectNoUntranslatedText(document.body);

    await user.click(await button('Use the suggested locations for 2 devices'));
    expect(row('Entrance')).toContain('Campus › Store');
    expect(row('Entrance')).not.toContain('Suggested');
    await user.click(await button('Import 4 devices'));
    await screen.findByTestId('import-summary');
    expect(sent(h, 'POST', '/api/v1/connections/c2/discovered/import')[0]?.body).toEqual({
      nativeIds: ['enc', 'cam-1', 'cam-2', 'cam-3'],
      overrides: { enc: { locationId: 'bldg' }, 'cam-1': { locationId: 'store' } },
      defaultLocation: 'bldg',
    });
  });

  it('UIF-U-258 a name that more than one location has suggests none', () => {
    const [campus, building] = locationsData;
    if (campus === undefined || building === undefined) {
      throw new Error('no data');
    }
    const twin = { ...building, id: 'twin', name: { default: 'Bâtiment', translations: { en: 'building a' } } };
    expect(locationNamed('Building A', [campus, building])).toBe('bldg');
    expect(locationNamed('bâtiment', [campus, building, twin])).toBe('twin');
    expect(locationNamed('Building A', [campus, building, twin])).toBeUndefined();
    expect(locationNamed('Hall', [campus, building])).toBeUndefined();
  });

  it('UIF-U-041 discovery review keeps a row control while data arrives and after a choice', async () => {
    let answerTags = () => {};
    const tags = new Promise<void>((resolve) => {
      answerTags = resolve;
    });
    const user = userEvent.setup();
    const { review } = await toReview(user, {
      routes: {
        'GET /api/v1/tags': async () => {
          await tags;
          return { items: tagsData, nextCursor: null };
        },
      },
    });
    const box = () => within(review).getByRole<HTMLInputElement>('checkbox', { name: named('Select Roof') });
    const roof = box();
    answerTags();
    await within(review).findByRole('checkbox', { name: 'Camera' });
    // A click that began before the tags arrived still lands, and keyboard focus stays on the row.
    await user.click(roof);
    expect(box()).toBe(roof);
    expect(roof.checked).toBe(true);
    expect(document.activeElement).toBe(roof);
  });

  it('UIF-U-040 discovery review shows no devices before the list of found devices answers', async () => {
    let answerList = () => {};
    const list = new Promise<void>((resolve) => {
      answerList = resolve;
    });
    const user = userEvent.setup();
    const h = await openWizard({
      routes: {
        ...jobRoutes,
        'GET /api/v1/connections/{id}/discovered': async () => {
          await list;
          return { items: discoveredData, nextCursor: null };
        },
      },
    });
    await toDiscovery(user, h);
    const review = await screen.findByTestId('discovery-review');
    await waitFor(() => {
      expect(sent(h, 'GET', '/api/v1/connections/c2/discovered')).toHaveLength(1);
    });
    // The job's inventory names the devices already, but not which of them are new.
    expect(within(review).queryByText('Encoder')).toBeNull();
    answerList();
    await within(review).findByText('Encoder');
    expect(plain(within(review).getByTestId('review-count').textContent)).toBe('0 of 4 selected');
  });

  it('UIF-U-042 unknown types flagged and not importable', async () => {
    const user = userEvent.setup();
    const { review } = await toReview(user);
    expect(within(review).getByTestId('unknown-odd').textContent).toBe('Unknown type');
    expect(plain(review.textContent)).toContain('1 device has a type this version does not know');
    expect(within(review).getByRole<HTMLInputElement>('checkbox', { name: named('Select Odd sensor') }).disabled).toBe(
      true,
    );
    const status = new Map(
      reviewItems(discoveredData, inventoryData, reconciliationData).map((item) => [item.nativeId, item.status]),
    );
    expect([status.get('odd'), status.get('old'), status.get('cam-1')]).toEqual([
      'unknownType',
      'registered',
      'importable',
    ]);
  });

  it('UIF-U-131 says why the import was refused, and keeps the selection', async () => {
    const user = userEvent.setup();
    const { review } = await toReview(user, {
      routes: {
        'POST /api/v1/connections/{id}/discovered/import': () =>
          problem(403, 'config.approval.required', { args: { types: ['registry.device'] } }),
      },
    });
    await user.click(within(review).getByRole('checkbox', { name: named('Select Entrance') }));
    await user.click(await button('Import 1 device'));
    expect(plain((await within(review).findByRole('alert')).textContent)).toContain(
      'These changes need approval before they are published.',
    );
    expect(plain(within(review).getByTestId('review-count').textContent)).toBe('1 of 4 selected');
    // The settings changed since the page read them: the way that works is offered now.
    expect(await button('Add 1 device to the draft')).toBeTruthy();
    expect(screen.queryByRole('button', { name: named('Import 1 device') })).toBeNull();
  });

  it('UIF-U-149 where devices need approval they go into a draft, and each one left out has its reason', async () => {
    const user = userEvent.setup();
    const sent: { ifMatch: string | null; body: Record<string, unknown> }[] = [];
    const draft = (version: number, entries: number) => ({
      id: 'draft-1',
      name: { default: 'Import of devices', translations: {} },
      owner: 'u1',
      collaborators: [],
      status: 'open',
      entries: Array.from({ length: entries }, (_, i) => ({
        entryId: `e${String(i)}`,
        ref: { type: 'registry.device', id: `d${String(i)}` },
        operation: 'create',
        baseVersion: null,
        updatedAt: '2026-12-25T10:00:00Z',
      })),
      problems: [],
      errors: 0,
      warnings: 0,
      version,
    });
    const { h, review } = await toReview(user, {
      routes: {
        'GET /api/v1/config/settings': () => ({
          publishCommentRequired: false,
          approvalRequiredFor: ['registry.device'],
        }),
        'POST /api/v1/drafts': () => draft(1, 0),
        'GET /api/v1/drafts/{id}': () => draft(sent.length + 1, sent.length),
        'POST /api/v1/drafts/{id}/discovered': ({ request, body }) => {
          sent.push({
            ifMatch: request.headers.get('If-Match'),
            body: body as Record<string, unknown>,
          });
          return {
            draft: draft(2, 1),
            added: 1,
            refused: [
              {
                nativeId: 'cam-2',
                code: 'registry.discovered.parent_missing',
                args: { nativeId: 'cam-2', parentNativeId: 'enc-9' },
              },
            ],
          };
        },
      },
    });
    await user.click(within(review).getByRole('checkbox', { name: named('Select Entrance') }));
    await user.click(within(review).getByRole('checkbox', { name: named('Select Parking') }));
    expect(screen.queryByRole('button', { name: named('Import 2 devices') })).toBeNull();
    expect(plain(review.textContent)).toContain('Devices need approval here');
    await user.click(await button('Add 2 devices to the draft'));
    const summary = await screen.findByTestId('draft-summary');
    expect(plain(summary.textContent)).toContain('1 of 2 devices are in the draft “Import of devices”.');
    expect(plain(summary.textContent)).toContain('Parking: cam-2 belongs to enc-9, which is not registered.');
    expect(within(summary).getByRole('link', { name: 'Open the draft' }).getAttribute('href')).toContain(
      '/config/drafts/draft-1',
    );
    expect(sent).toHaveLength(1);
    expect(sent[0]?.ifMatch).toBe('"1"');
    expect(sent[0]?.body).toMatchObject({ connectionId: expect.any(String) as string, nativeIds: ['cam-1', 'cam-2'] });
    // The one left out stays selected, and the next try goes to the same draft.
    expect(plain(within(review).getByTestId('review-count').textContent)).toBe('1 of 4 selected');
    await user.click(await button('Add 1 device to the draft'));
    await waitFor(() => {
      expect(sent).toHaveLength(2);
    });
    expect(sent[1]?.ifMatch).toBe('"2"');
    expect(h.stored).toHaveLength(0);
  });

  it('UIF-U-043 import applies at once to exactly the selection; summary', async () => {
    const user = userEvent.setup();
    let imported = false;
    const { h, review } = await toReview(user, {
      routes: {
        // The server imports one of the two and leaves the other.
        'POST /api/v1/connections/{id}/discovered/import': () => {
          imported = true;
          return { imported: 1, leftOut: null };
        },
        'GET /api/v1/connections/{id}/discovered': () => ({
          items: discoveredData.map((d) => (imported && d.nativeId === 'cam-1' ? { ...d, status: 'imported' } : d)),
          nextCursor: null,
        }),
      },
    });
    await user.click(within(review).getByRole('checkbox', { name: named('Select Entrance') }));
    await user.click(within(review).getByRole('checkbox', { name: named('Select Roof') }));
    await user.click(await button('Import 2 devices'));
    const summary = await screen.findByTestId('import-summary');
    expect(plain(summary.textContent)).toContain('1 of 2 devices imported.');
    expect(plain(summary.textContent)).toContain('Not imported: Roof');
    expect(h.stored).toHaveLength(0);
    expect(plain(within(review).getByTestId('review-count').textContent)).toBe('0 of 3 selected');
    expectNoUntranslatedText(document.body);
    await user.click(screen.getByRole('link', { name: 'Finish' }));
    expect(await screen.findByTestId('connection-status')).toBeTruthy();
  });

  it('UIF-U-227 a running import says how far it is, then what was refused and why', async () => {
    const user = userEvent.setup();
    let importedNow = 7;
    let answer = () => {};
    const written = new Promise<void>((resolve) => {
      answer = resolve;
    });
    const { review } = await toReview(user, {
      routes: {
        'GET /api/v1/connections/{id}/discovered/counts': () => ({ new: 4, ignored: 0, imported: importedNow }),
        'POST /api/v1/connections/{id}/discovered/import': async () => {
          importedNow = 9;
          await written;
          return {
            imported: 2,
            leftOut: {
              refused: 1,
              dependent: 1,
              first: [
                {
                  nativeId: 'enc',
                  name: 'Encoder',
                  reason: { key: 'errors.registry.device.duplicate_native_id', args: { nativeId: 'enc' } },
                },
              ],
            },
          };
        },
        'GET /api/v1/connections/{id}/discovered': () => ({
          items: discoveredData.map((d) =>
            importedNow === 9 && ['cam-2', 'cam-3'].includes(d.nativeId) ? { ...d, status: 'imported' } : d,
          ),
          nextCursor: null,
        }),
      },
    });
    await user.click(await button('Select all'));
    await user.click(await button('Import 4 devices'));
    const progress = await within(review).findByRole<HTMLProgressElement>('progressbar', {
      name: 'Importing: 2 of 4 devices',
    });
    expect([progress.value, progress.max]).toEqual([2, 4]);
    expect(within(review).getByRole<HTMLButtonElement>('button', { name: named('Import 4 devices') }).disabled).toBe(
      true,
    );
    expectNoUntranslatedText(document.body);

    answer();
    const summary = await screen.findByTestId('import-summary');
    expect(plain(summary.textContent)).toContain('2 of 4 devices imported.');
    const leftOut = plain(within(summary).getByTestId('import-left-out').textContent);
    expect(leftOut).toContain('The registry refused 1 item of the inventory.');
    expect(leftOut).toContain('Encoder (enc): ');
    expect(leftOut).toContain('1 item that belongs to them is left out too.');
    expect(plain(summary.textContent)).not.toContain('Not imported');
    expect(within(review).queryByRole('progressbar')).toBeNull();
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-228 an import that ends early says what is in, and the same button goes on with the rest', async () => {
    const user = userEvent.setup();
    let tries = 0;
    const { h, review } = await toReview(user, {
      routes: {
        'POST /api/v1/connections/{id}/discovered/import': () => {
          tries++;
          return tries === 1 ? problem(409, 'registry.write.busy') : { imported: 1, leftOut: null };
        },
        // How far it is cannot be read: the import goes on without it.
        'GET /api/v1/connections/{id}/discovered/counts': () => problem(503, 'storage.unavailable'),
        'GET /api/v1/connections/{id}/discovered': () => ({
          items: discoveredData.map((d) =>
            (tries > 0 && d.nativeId === 'cam-1') || (tries > 1 && d.nativeId === 'cam-3')
              ? { ...d, status: 'imported' }
              : d,
          ),
          nextCursor: null,
        }),
      },
    });
    await user.click(within(review).getByRole('checkbox', { name: named('Select Entrance') }));
    await user.click(within(review).getByRole('checkbox', { name: named('Select Roof') }));
    await user.click(await button('Import 2 devices'));
    expect(await within(review).findByRole('alert')).toBeTruthy();
    const summary = await screen.findByTestId('import-summary');
    expect(plain(summary.textContent)).toBe(
      '1 of 2 devices imported.What is in stays. Import again to go on with the others.',
    );
    await user.click(await button('Import 1 device'));
    await waitFor(() => {
      expect(plain(screen.getByTestId('import-summary').textContent)).toBe('1 of 1 devices imported.');
    });
    expect(sent(h, 'POST', '/api/v1/connections/c2/discovered/import')[1]?.body).toMatchObject({
      nativeIds: ['cam-3'],
    });
  });
});

describe('connection details', () => {
  it('UIF-U-124 an open connection says that access ended', async () => {
    const h = await renderIntegrations({ initialEntries: [connectionPage] });
    await screen.findByTestId('connection-status');

    act(() => {
      h.live.emitError('connections', 'common.forbidden');
    });

    expect((await screen.findByTestId('config-access-ended')).textContent).toBe('Your access to this page has ended.');
    expect(screen.queryByTestId('connection-status')).toBeNull();
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-044 connection details live status updates', async () => {
    const h = await renderIntegrations({ initialEntries: [connectionPage] });
    expect((await screen.findByTestId('connection-state')).textContent).toBe('Connected');
    const status = screen.getByTestId('connection-status');
    expect(status.textContent).toContain('1,200');
    expect(plain(status.textContent)).toContain('42 ms');
    expectNoUntranslatedText(document.body);
    const item = {
      id: 'c1',
      state: 'reconnecting',
      reasonKey: 'irt.connection.reconnectTimeout',
      since: '2026-12-21T10:00:00.000Z',
      restartCount: 2,
      lastConnectedAt: '2026-12-21T09:59:00.000Z',
    };
    act(() => {
      h.live.emitSnapshot('connections', [item], 1);
    });
    expect(screen.getByTestId('connection-state').textContent).toBe('Reconnecting');
    expect(screen.getByTestId('connection-reason').textContent).toContain('No connection for too long');
    act(() => {
      h.live.emitDelta(
        'connections',
        { ...item, state: 'connected', reasonKey: null, since: '2026-12-21T11:00:00.000Z' },
        2,
      );
    });
    expect(screen.getByTestId('connection-state').textContent).toBe('Connected');

    // Another connection's change does not touch this one.
    act(() => {
      h.live.emitDelta('connections', { ...item, id: 'c9', state: 'faulted' }, 3);
    });
    expect(screen.getByTestId('connection-state').textContent).toBe('Connected');
    const at = new Date('2026-12-21T10:00:00.000Z');
    expect(decodeConnection(['c1', 'faulted', 'k', [at, 60], 2, null])).toEqual({
      id: 'c1',
      state: 'faulted',
      reasonKey: 'k',
      since: at.toISOString(),
      restartCount: 2,
      lastConnectedAt: null,
    });
  });

  /** Answers of a node that imports 20,058 devices (#872). */
  const inventories = {
    reading: { run: { since: '2026-12-29T18:49:47.397Z', progress: null }, failure: null, leftOut: null },
    devices: {
      run: {
        since: '2026-12-29T18:49:47.397Z',
        progress: { devices: 11998, devicesTotal: 20058, links: 0, linksTotal: 10 },
      },
      failure: null,
      leftOut: null,
    },
    failed: {
      run: null,
      failure: { at: '2026-12-29T18:50:37.953Z', reason: { key: 'errors.registry.write.busy', args: {} } },
      leftOut: null,
    },
    again: {
      run: { since: '2026-12-29T18:51:16.575Z', progress: null },
      failure: { at: '2026-12-29T18:50:37.953Z', reason: { key: 'errors.registry.write.busy', args: {} } },
      leftOut: null,
    },
    leftOut: {
      run: null,
      failure: null,
      leftOut: {
        refused: 21,
        dependent: 3,
        first: [
          ['door-0001', 'Door 0001'],
          ['door-0002', 'Door 0002'],
          ['door-0003', 'Door 0003'],
          ['area-001', 'Area 001'],
          ['zone-001-01', 'Zone 001-01'],
          ['zone-001-02', 'Zone 001-02'],
          ['zone-001-03', 'Zone 001-03'],
          ['area-002', 'Area 002'],
          ['zone-002-01', 'Zone 002-01'],
          ['zone-002-02', 'Zone 002-02'],
        ].map(([nativeId = '', name = '']) => ({
          nativeId,
          name,
          reason: {
            key: 'errors.registry.location.not_found',
            args: { id: '8c85b28f-7e93-459a-80c9-954fa4bb12e0' },
          },
        })),
      },
    },
  };
  const withInventory = (inventory: ConnectionRecord['status']['inventory']) => [
    connection({ status: { ...connection().status, inventory } }),
  ];

  it('UIF-U-223 how far an import is, then its devices', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const h = await renderIntegrations({ initialEntries: [connectionPage] });
      await screen.findByTestId('connection-status');
      expect(screen.queryByTestId('connection-inventory')).toBeNull();
      h.unmount();

      const page = await renderIntegrations({
        initialEntries: [connectionPage],
        connections: withInventory(inventories.reading),
      });
      const shown = await screen.findByTestId('connection-inventory');
      expect(shown.textContent).toContain('Reading the inventory');
      expect(within(shown).getByRole('progressbar').hasAttribute('value')).toBe(false);
      const servers = () => sent(page, 'GET', '/api/v1/servers').length;
      const before = servers();

      // Read again soon while it runs, not at the pace of the counters.
      page.setConnections(withInventory(inventories.devices));
      await act(() => vi.advanceTimersByTimeAsync(2_000));
      expect(plain(shown.textContent)).toContain('11,998 of 20,058 devices');
      const bar = within(shown).getByRole('progressbar');
      expect([bar.getAttribute('value'), bar.getAttribute('max')]).toEqual(['11998', '20068']);
      expect(servers()).toBe(before);
      expectNoUntranslatedText(document.body);

      page.setConnections(withInventory(null));
      await act(() => vi.advanceTimersByTimeAsync(2_000));
      expect(screen.queryByTestId('connection-inventory')).toBeNull();
      expect(servers()).toBe(before + 1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIF-U-224 why an import failed, also while it is tried again', async () => {
    for (const inventory of [inventories.failed, inventories.again]) {
      const h = await renderIntegrations({
        initialEntries: [connectionPage],
        connections: withInventory(inventory),
      });
      const alert = await within(await screen.findByTestId('connection-inventory')).findByRole('alert');
      expect(alert.textContent).toContain('Something else is being saved in the registry');
      expect(alert.textContent).toContain('What is in stays');
      expect(within(screen.getByTestId('connection-inventory')).queryAllByRole('progressbar')).toHaveLength(
        inventory.run === null ? 0 : 1,
      );
      expectNoUntranslatedText(document.body);
      h.unmount();
    }
  });

  it('UIF-U-225 what the registry refused, with the reasons', async () => {
    await renderIntegrations({
      initialEntries: [connectionPage],
      connections: withInventory(inventories.leftOut),
    });
    const shown = await screen.findByTestId('connection-inventory-left-out');
    const text = plain(shown.textContent);
    expect(text).toContain('The registry refused 21 items of the inventory. They are left out:');
    const items = within(shown).getAllByRole('listitem');
    expect(items).toHaveLength(10);
    expect(plain(items[3]?.textContent)).toBe(
      'Area 001 (area-001): Location 8c85b28f-7e93-459a-80c9-954fa4bb12e0 was not found.',
    );
    expect(text).toContain('11 more are named in the log of the node.');
    expect(text).toContain('3 items that belong to them are left out too.');
    expect(text).not.toContain('Which values are not valid');
    expect(screen.queryByRole('progressbar')).toBeNull();
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-226 where the wrong values of a refused device are named', async () => {
    const reason = { key: 'errors.common.validation.failed', args: {} };
    await renderIntegrations({
      initialEntries: [connectionPage],
      connections: withInventory({
        run: null,
        failure: null,
        leftOut: { refused: 1, dependent: 0, first: [{ nativeId: 's-1', name: 'Sensor 1', reason }] },
      }),
    });
    const text = plain((await screen.findByTestId('connection-inventory-left-out')).textContent);
    expect(text).toContain('Sensor 1 (s-1): Some values are not valid.');
    expect(text).toContain('Which values are not valid is in the log of the node.');
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-044 devices of the connection open the devices grid filtered by server', async () => {
    const h = await renderIntegrations({ initialEntries: [connectionPage] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('link', { name: named('Devices of NVR 1') }));
    await waitFor(() => {
      expect(sent(h, 'GET', '/api/v1/devices').at(-1)?.url.searchParams.get('server')).toBe('s1');
    });
    expect(screen.getByRole<HTMLSelectElement>('combobox', { name: 'Server' }).value).toBe('s1');
  });

  it('UIF-U-045 start/stop/restart gated by config.integrations.operate', async () => {
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      routes: { 'POST /api/v1/connections/{id}/{action}': () => connection() },
    });
    const user = userEvent.setup();
    expect((await button('Start')).hasAttribute('disabled')).toBe(true);
    await user.click(await button('Restart'));
    await waitFor(() => {
      expect(sent(h, 'POST', '/api/v1/connections/c1/restart')).toHaveLength(1);
    });
    h.setConnections([connection({ enabled: false, status: { ...connection().status, state: 'disabled' } })]);
    await waitFor(async () => {
      expect((await button('Stop')).hasAttribute('disabled')).toBe(false);
    });
    await user.click(await button('Stop'));
    await waitFor(async () => {
      expect((await button('Start')).hasAttribute('disabled')).toBe(false);
    });
    expect(sent(h, 'POST', '/api/v1/connections/c1/stop')).toHaveLength(1);
    h.unmount();

    const viewer = await renderIntegrations({
      initialEntries: [connectionPage],
      permissions: ['config.integrations.view', 'config.registry.view'],
    });
    await screen.findByTestId('connection-status');
    for (const name of ['Start', 'Stop', 'Restart', 'Record', 'Compare the devices now']) {
      expect(screen.queryByRole('button', { name })).toBeNull();
    }
    expect(sent(viewer, 'GET', '/api/v1/connections/c1/diagnostics')).toHaveLength(0);
    viewer.unmount();

    // Comparing the devices is an edit (IRT §10), not an operation.
    await renderIntegrations({
      initialEntries: [connectionPage],
      permissions: ['config.integrations.view', 'config.integrations.operate', 'config.registry.view'],
    });
    await button('Restart');
    expect(screen.queryByRole('button', { name: 'Compare the devices now' })).toBeNull();
  });

  it('UIF-U-046 diagnostics actions listed and executed with result', async () => {
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      routes: {
        'GET /api/v1/connections/{id}/diagnostics': () => ({
          items: [
            {
              id: 'streams',
              label: { key: 'diagnostics.streams', args: {} },
              value: { k: 'int', v: 12 },
              level: 'warning',
            },
          ],
          actions: [
            { id: 'ping', writesToDevice: false },
            {
              id: 'relay',
              writesToDevice: true,
              parameters: {
                type: 'object',
                required: ['relay'],
                properties: { relay: { type: 'integer', minimum: 1 } },
              },
            },
          ],
        }),
        'POST /api/v1/connections/{id}/diagnostics/{action}': ({ params }) =>
          params['action'] === 'relay'
            ? { message: { key: 'messages.wrote', args: { relay: '3' } } }
            : problem(409, 'irt.connection.not_running', { args: { connection: 'c1', state: 'faulted' } }),
      },
    });
    const user = userEvent.setup();
    const items = await screen.findByTestId('diagnostics');
    await within(items).findByText('Open streams');
    expect(items.textContent).toContain('12');
    expect(items.textContent).toContain('Warning');

    // An action that writes to the equipment: parameters are checked, then the user confirms, naming the connection.
    await user.click(await button('Switch a relay'));
    const dialog = await screen.findByTestId('diagnostic-dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Run' }));
    expect(within(dialog).getByText('This field is required.')).toBeTruthy();
    await user.type(within(dialog).getByLabelText(/^Relay/), '3');
    await user.click(within(dialog).getByRole('button', { name: 'Run' }));
    const confirm = await screen.findByRole('dialog', { name: 'This changes the equipment' });
    expect(plain(confirm.textContent)).toContain('Main recorder');
    expect(sent(h, 'POST', '/api/v1/connections/c1/diagnostics/relay')).toHaveLength(0);
    await user.click(within(confirm).getByRole('button', { name: 'Run' }));
    expect(plain((await screen.findByTestId('diagnostic-result')).textContent)).toBe('Relay 3 switched.');
    expect(sent(h, 'POST', '/api/v1/connections/c1/diagnostics/relay')[0]?.body).toEqual({
      args: { relay: 3 },
      confirm: true,
    });
    expectNoUntranslatedText(document.body);
    await user.click(within(dialog).getByText('Close'));

    // One that only reads runs without a question; its refusal shows in the dialog.
    await user.click(await button('Ping the recorder'));
    const second = await screen.findByTestId('diagnostic-dialog');
    await user.click(within(second).getByRole('button', { name: 'Run' }));
    expect(plain((await within(second).findByRole('alert')).textContent)).toContain('is not running');
    expect(sent(h, 'POST', '/api/v1/connections/c1/diagnostics/ping')[0]?.body).toEqual({ args: {} });
  });

  it('UIF-U-046 a connector without actions shows an empty state; a stopped connection lists them without running', async () => {
    const h = await renderIntegrations({ initialEntries: [connectionPage] });
    expect(await screen.findByText('This system offers no actions.')).toBeTruthy();
    expect(screen.queryByTestId('diagnostic-actions')).toBeNull();
    h.unmount();
    await renderIntegrations({
      initialEntries: [connectionPage],
      connections: [connection({ enabled: false, status: { ...connection().status, state: 'disabled' } })],
      routes: {
        'GET /api/v1/connections/{id}/diagnostics': () => ({
          items: [],
          actions: [{ id: 'ping', writesToDevice: false }],
        }),
      },
    });
    expect((await button('Ping the recorder')).hasAttribute('disabled')).toBe(true);
  });

  it('UIF-U-047 protocol trace duration and download', async () => {
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:trace');
    vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockReturnValue(undefined);
    const options = (): IntegrationOptions => ({
      initialEntries: [connectionPage],
      routes: {
        'GET /api/v1/connections/{id}/diagnostics': () => ({ items: [], actions: [] }),
        'GET /api/v1/connections/{id}/protocol-trace': () =>
          new Response('> GET', {
            status: 200,
            headers: { 'Content-Type': 'text/plain', 'Content-Disposition': 'attachment; filename="c1.txt"' },
          }),
        'POST /api/v1/connections/{id}/protocol-trace': () => connection(),
      },
    });
    const h = await renderIntegrations(options());
    const user = userEvent.setup();
    await user.selectOptions(await screen.findByRole('combobox', { name: 'Duration' }), '15');
    expect(screen.queryByRole('button', { name: 'Download the trace' })).toBeNull();
    h.setConnections([connection({ protocolTraceUntil: '2026-12-23T10:15:00.000Z' })]);
    await user.click(await button('Record'));
    expect(await screen.findByTestId('trace-until')).toBeTruthy();
    expect(sent(h, 'POST', '/api/v1/connections/c1/protocol-trace')[0]?.body).toEqual({ duration: 'PT15M' });
    await user.click(await button('Download the trace'));
    await waitFor(() => {
      expect(click).toHaveBeenCalledTimes(1);
    });
    expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('c1.txt');
    expect(await (createUrl.mock.calls[0]?.[0] as Blob).text()).toBe('> GET');
  });

  it('UIF-U-237 what the connector SDK says has a text in the application', async () => {
    const reason = { key: 'packages.vendor.x.connection.tls_name', args: { host: 'vendor.example' } };
    await renderIntegrations({
      initialEntries: [connectionPage],
      connections: [connection({ status: { ...connection().status, state: 'faulted', reason } })],
    });
    expect(plain((await screen.findByTestId('connection-reason')).textContent)).toContain(
      'does not carry the name vendor.example',
    );
  });

  it('UIF-U-048 state timeline rendering', async () => {
    const hour = 3_600_000;
    const now = Date.now();
    const ago = (hours: number) => new Date(now - hours * hour).toISOString();
    const events = [
      { at: ago(12), state: 'connected', reason: null },
      { at: ago(6), state: 'faulted', reason: { key: 'irt.connection.reconnectTimeout', args: {} } },
      { at: ago(3), state: 'connected', reason: null },
    ];
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      connections: [connection({ status: { ...connection().status, since: ago(3) } })],
      routes: { 'GET /api/v1/connections/{id}/events': () => ({ items: events }) },
    });
    const bar = await screen.findByTestId('state-timeline');
    const segments = within(bar).getAllByRole('listitem');
    expect(segments.map((s) => s.dataset['state'])).toEqual(['unknown', 'connected', 'faulted', 'connected']);
    const grow = segments.map((s) => Number(s.style.flexGrow) / hour);
    [12, 6, 3, 3].forEach((expected, index) => {
      expect(grow[index]).toBeCloseTo(expected, 1);
    });
    expect(segments[2]?.getAttribute('aria-label')).toContain('Faulted');
    // Colour is never alone: each state has its label, and the changes are a table too.
    const legend = within(screen.getByTestId('timeline-legend'));
    expect(legend.getAllByRole('listitem').map((l) => l.textContent)).toEqual(['Not known', 'Connected', 'Faulted']);
    expect(screen.getByRole('table').textContent).toContain('No connection for too long');
    expectNoUntranslatedText(document.body);
    await userEvent.setup().selectOptions(screen.getByRole('combobox', { name: 'Period' }), '168');
    await waitFor(() => {
      const query = sent(h, 'GET', '/api/v1/connections/c1/events').at(-1)?.url.searchParams;
      expect(Date.parse(query?.get('to') ?? '') - Date.parse(query?.get('from') ?? '')).toBe(168 * hour);
    });

    // Without a change in the window, the current state fills it.
    expect(timelineSegments([], { state: 'connected', since: ago(100) }, now - hour, now)).toEqual([
      { state: 'connected', from: now - hour, to: now },
    ]);
  });

  it('UIF-U-049 settings edit with secrets replacement', async () => {
    let version = 7;
    const patches: { body: unknown; ifMatch: string | null }[] = [];
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      routes: {
        'PATCH /api/v1/connections/{id}': ({ body, request }) => {
          patches.push({ body, ifMatch: request.headers.get('If-Match') });
          version += 1;
          const settings = (body as { settings?: Record<string, unknown> }).settings;
          h.setConnections([connection({ version, ...(settings === undefined ? {} : { settings }) })]);
          return connection({ version });
        },
      },
    });
    const user = userEvent.setup();
    const secrets = await screen.findByTestId('secrets-form');
    // The stored secret is shown as set, never as a value; the note is there before anything is saved.
    expect(secrets.textContent).toContain('•••• (set)');
    expect(secrets.querySelectorAll('input[type="password"]')).toHaveLength(0);
    expect(screen.getByTestId('secrets-note').textContent).toContain(
      'apply to the running connection as soon as you save',
    );
    await user.click(within(secrets).getByRole('button', { name: /^Password/ }));
    await user.type(within(secrets).getByLabelText(/^Password/), 'n3w');
    await user.click(await button('Save the secrets now'));
    await screen.findByText('Secrets saved.');
    expect(patches).toEqual([{ body: { secrets: { password: 'n3w' } }, ifMatch: '"7"' }]);
    expect(within(secrets).queryByLabelText<HTMLInputElement>(/^Password/)?.value ?? '').toBe('');

    // The settings follow the normal way of the editor, on the version the secrets made.
    const editor = screen.getByTestId('object-editor');
    const port = await within(editor).findByLabelText<HTMLInputElement>(/^Port/);
    await waitFor(() => {
      expect(sent(h, 'GET', '/api/v1/connections/c1').length).toBeGreaterThan(1);
    });
    fireEvent.change(port, { target: { value: '9001' } });
    expect(port.value).toBe('9001');
    await user.click(within(editor).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(patches).toHaveLength(2);
    });
    expect(patches[1]).toEqual({
      ifMatch: '"8"',
      body: {
        name: { default: 'Main recorder', translations: {} },
        settings: { host: 'nvr.local', port: 9001 },
        locationId: 'bldg',
        autoImport: false,
        describeInterval: 'PT1H',
        hostMode: 'inProcess',
      },
    });

    // Reverting restarts the form.
    fireEvent.change(port, { target: { value: '9002' } });
    await user.click(within(editor).getByRole('button', { name: 'Revert' }));
    expect(within(editor).getByLabelText<HTMLInputElement>(/^Port/).value).toBe('9001');
  });
});

describe('integrations translations', () => {
  it('UIF-U-050 wizard translations en/fr/ar complete (key coverage)', async () => {
    const leaves = (value: unknown, path = ''): Map<string, string> =>
      typeof value === 'string'
        ? new Map([[path, value]])
        : new Map(
            Object.entries(value as Record<string, unknown>).flatMap(([key, child]) => [
              ...leaves(child, path === '' ? key : `${path}.${key}`),
            ]),
          );
    // ICU arguments: `{name}` and `{count, plural, …}`; the texts of plural branches are not arguments.
    const names = (text: string) =>
      [...new Set([...text.matchAll(/\{([a-z]\w*)(?=\}|, plural)/g)].map((m) => m[1]))].sort();
    const en = leaves(appEn.config.integrations);
    for (const other of [leaves(appFr.config.integrations), leaves(appAr.config.integrations)]) {
      expect([...other.keys()].sort()).toEqual([...en.keys()].sort());
      for (const [key, text] of other) {
        expect(text.trim(), key).not.toBe('');
        expect(names(text), key).toEqual(names(en.get(key) ?? ''));
      }
    }
    for (const culture of ['fr', 'ar'] as const) {
      const h = await openWizard({ culture });
      await screen.findByText(culture === 'fr' ? 'Nouvelle connexion' : 'اتصال جديد', { selector: 'h1' });
      await within(await screen.findByTestId('connector-choices')).findByText('Acme NVR');
      expectNoUntranslatedText(document.body);
      h.unmount();
    }
  });

  it('UIF-U-050 the pages have no accessibility violations (axe)', async () => {
    const h = await renderIntegrations({ initialEntries: [connectionPage] });
    await screen.findByTestId('settings-form');
    const target = h.container;
    const results = await axe.run(target, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((v) => `${v.id}: ${v.nodes.map((node) => node.html).join(' | ')}`)).toEqual([]);
  });
});

describe('package upgrades', () => {
  const next = () => pkg(acme, '2.0.0');
  const updatable = (extra: Partial<ConnectionRecord> = {}) =>
    connection({ packageVersion: '1.10.0', updateAvailable: '2.0.0', ...extra });
  const rights = [...integrationPermissions, 'config.publish', 'config.approve'];
  const settingsRoutes = (approval = false) => ({
    'GET /api/v1/config/settings': () => ({
      publishCommentRequired: false,
      approvalRequiredFor: approval ? ['integrations.connection'] : [],
    }),
  });

  it('UIF-U-138 connections of one package are chosen by keyboard, checked by the server and upgraded together', async () => {
    const user = userEvent.setup();
    const h = await renderIntegrations({
      initialEntries: ['/config/integrations'],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable(), updatable({ id: 'c2', name: { default: 'Annex', translations: {} } })],
      routes: {
        ...settingsRoutes(),
        'GET /api/v1/connections/upgrades': () => ({ items: [] }),
        'POST /api/v1/connections/{id}/upgrade/check': ({ params }) => ({
          fromVersion: '1.10.0',
          toVersion: '2.0.0',
          settings: params['id'] === 'c1' ? {} : {},
        }),
        'POST /api/v1/connections/upgrades': () => ({ id: 'b1' }),
      },
    });
    const boxes = await screen.findAllByRole('checkbox');
    expect(boxes).toHaveLength(2);
    for (const box of boxes) {
      box.focus();
      await user.keyboard(' ');
      expect((box as HTMLInputElement).checked).toBe(true);
    }
    await user.click(await button('Upgrade chosen (2)'));
    const dialog = await screen.findByTestId('upgrade-dialog');
    const start = within(dialog).getByRole('button', { name: named('Upgrade') });
    await waitFor(() => {
      expect((start as HTMLButtonElement).disabled).toBe(false);
    });
    expectNoUntranslatedText(document.body);
    await user.click(start);
    await waitFor(() => {
      expect(sent(h, 'POST', '/api/v1/connections/upgrades')).toHaveLength(1);
    });
    expect(sent(h, 'POST', '/api/v1/connections/upgrades')[0]?.body).toMatchObject({
      toVersion: '2.0.0',
      connectionIds: expect.arrayContaining(['c1', 'c2']) as unknown,
    });
    // The button that opened the dialog is disabled now: the keyboard goes to the page's title, not to nowhere.
    await waitFor(() => {
      expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1 }));
    });
  });

  it('UIF-U-142 a bulk upgrade that needs a new secret says to upgrade the connection on its own', async () => {
    const user = userEvent.setup();
    await renderIntegrations({
      initialEntries: ['/config/integrations'],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable(), updatable({ id: 'c2', name: { default: 'Annex', translations: {} } })],
      routes: {
        ...settingsRoutes(),
        'GET /api/v1/connections/upgrades': () => ({ items: [] }),
        'POST /api/v1/connections/{id}/upgrade/check': () =>
          problem(400, 'common.validation.failed', {
            errors: [{ path: '/secrets/apiKey', code: 'common.value.required', args: {} }],
          }),
      },
    });
    expect(await screen.findByRole('link', { name: 'Upgrades' })).toBeTruthy();
    for (const box of await screen.findAllByRole('checkbox')) {
      await user.click(box);
    }
    await user.click(await button('Upgrade chosen (2)'));
    const dialog = await screen.findByTestId('upgrade-dialog');
    const refused = await within(dialog).findAllByTestId('upgrade-refused');
    expect(refused).toHaveLength(2);
    expect(refused[0]?.textContent).toContain('upgrade this connection on its own');
    expect(refused[0]?.textContent).not.toContain('/secrets/');
  });

  it('UIF-U-143 Tab stays in the upgrade dialog, and Escape gives the keyboard back with the choice kept', async () => {
    const user = userEvent.setup();
    await renderIntegrations({
      initialEntries: ['/config/integrations'],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable()],
      routes: {
        ...settingsRoutes(),
        'GET /api/v1/connections/upgrades': () => ({ items: [] }),
        'POST /api/v1/connections/{id}/upgrade/check': () => ({ settings: {} }),
      },
    });
    await user.click(await screen.findByRole('checkbox'));
    const open = await button('Upgrade chosen (1)');
    open.focus();
    await user.keyboard('{Enter}');
    const dialog = await screen.findByTestId('upgrade-dialog');
    for (let i = 0; i < 8; i++) {
      await user.tab();
      expect(dialog.contains(document.activeElement)).toBe(true);
    }
    for (let i = 0; i < 8; i++) {
      await user.tab({ shift: true });
      expect(dialog.contains(document.activeElement)).toBe(true);
    }
    await user.keyboard('{Escape}');
    await waitFor(() => {
      expect(document.activeElement).toBe(open);
    });
    expect(screen.getByRole<HTMLInputElement>('checkbox').checked).toBe(true);
  });

  const keySchema = {
    'GET /api/v1/packages/{id}/versions/{version}/connectors/{type}/settings-schema': () => ({
      serverType: 'acme.nvr',
      settings: {},
      secrets: [{ id: 'apiKey', kind: 'token', required: true }],
      uiHints: null,
    }),
  };

  it('UIF-U-144 who may approve but not view integrations finds the request and reads what it changes', async () => {
    const batch = {
      id: 'b1',
      toVersion: '2.0.0',
      status: 'awaitingApproval',
      items: [{ connectionId: 'c1', status: 'pending' }],
      requestedBy: 'u2',
      requestedByName: 'Alice',
      requestedAt: '2026-10-05T10:00:00Z',
      expiresAt: '2026-10-06T10:00:00Z',
      approvedBy: null,
      stoppedAt: null,
      reason: null,
      nextAt: null,
      finishedAt: null,
      changes: [
        {
          connectionId: 'c1',
          name: { default: 'Lobby recorder', translations: {} },
          packageId: acme,
          serverType: 'acme.nvr',
          current: { host: 'old.local' },
          next: { host: 'new.local' },
          problem: null,
          newSecrets: [],
          changedSinceRequest: false,
        },
      ],
    };
    const user = userEvent.setup();
    const h = await renderIntegrations({
      initialEntries: ['/config/drafts'],
      permissions: ['config.approve'],
      routes: {
        ...settingsRoutes(true),
        'GET /api/v1/config/drafts': () => ({ items: [] }),
        'GET /api/v1/connections': () => problem(403, 'common.forbidden'),
        'GET /api/v1/connections/upgrades': () => ({ items: [batch] }),
        'GET /api/v1/connections/upgrades/{id}': () => batch,
      },
    });
    const waiting = await screen.findByTestId('waiting-upgrades');
    await user.click(within(waiting).getByRole('link'));
    const change = await screen.findByTestId('upgrade-change');
    expect(change.textContent).toContain('Lobby recorder');
    expect(screen.getByTestId('batch-items').textContent).toContain('Lobby recorder');
    expect(screen.queryByTestId('config-forbidden')).toBeNull();
    // No link to pages this person may not open.
    expect(within(screen.getByTestId('batch-items')).queryByRole('link')).toBeNull();
    expect(screen.queryByRole('link', { name: 'Packages' })).toBeNull();
    expect(await button('Approve')).toBeTruthy();
    expect(sent(h, 'GET', '/api/v1/connections')).toHaveLength(0);
  });

  it('UIF-U-145 a new secret is checked when its field is left, and again after a correction', async () => {
    const user = userEvent.setup();
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable({ secrets: {} })],
      routes: {
        ...settingsRoutes(),
        ...keySchema,
        'GET /api/v1/connections/{id}/upgrade': () => new Response(null, { status: 204 }),
        'GET /api/v1/connections/upgrades': () => ({ items: [] }),
        'POST /api/v1/connections/{id}/upgrade/check': ({ body }) =>
          (body as { secrets: Record<string, string> }).secrets['apiKey'] === 'right'
            ? { settings: {} }
            : problem(400, 'common.validation.failed', {
                errors: [{ path: '/secrets/apiKey', code: 'common.value.invalid_format', args: {} }],
              }),
      },
    });
    const checks = () => sent(h, 'POST', '/api/v1/connections/c1/upgrade/check');
    await user.click(await button('Upgrade to 2.0.0'));
    const dialog = await screen.findByTestId('upgrade-dialog');
    const start = within(dialog).getByRole<HTMLButtonElement>('button', { name: named('Upgrade') });
    const key = await waitFor(() => {
      const input = dialog.querySelector<HTMLInputElement>('input[type="password"]');
      expect(input).not.toBeNull();
      return input as HTMLInputElement;
    });
    await user.type(key, 'wrong');
    expect(checks()).toHaveLength(0);
    await user.tab();
    await within(dialog).findByTestId('upgrade-refused');
    expect(checks()).toHaveLength(1);
    await user.clear(key);
    await user.type(key, 'right');
    expect(start.disabled).toBe(true);
    await user.tab();
    await waitFor(() => {
      expect(start.disabled).toBe(false);
    });
    expect(checks()).toHaveLength(2);
    expect(within(dialog).queryByTestId('upgrade-refused')).toBeNull();
  });

  it('UIF-U-146 nothing is offered until it is known whether approval is needed and what else runs', async () => {
    const user = userEvent.setup();
    await renderIntegrations({
      initialEntries: [connectionPage],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable()],
      routes: {
        'GET /api/v1/config/settings': () => problem(503, 'common.unavailable'),
        'GET /api/v1/connections/{id}/upgrade': () => new Response(null, { status: 204 }),
        'GET /api/v1/connections/upgrades': () => problem(503, 'common.unavailable'),
        'POST /api/v1/connections/{id}/upgrade/check': () => ({ settings: { host: 'new.local' } }),
      },
    });
    await user.click(await button('Upgrade to 2.0.0'));
    const dialog = await screen.findByTestId('upgrade-dialog');
    await within(dialog).findByTestId('settings-change');
    await waitFor(
      () => {
        expect(within(dialog).getAllByTestId('config-error')).toHaveLength(2);
      },
      { timeout: 10_000 },
    );
    expect(within(dialog).getByRole<HTMLButtonElement>('button', { name: named('Upgrade') }).disabled).toBe(true);
  });

  it('UIF-U-147 many connections are checked a few at a time', async () => {
    const user = userEvent.setup();
    let running = 0;
    let most = 0;
    const h = await renderIntegrations({
      initialEntries: ['/config/integrations'],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: Array.from({ length: 15 }, (_, i) =>
        updatable({ id: `c${String(i + 1)}`, name: { default: `Site ${String(i + 1)}`, translations: {} } }),
      ),
      routes: {
        ...settingsRoutes(),
        'GET /api/v1/connections/upgrades': () => ({ items: [] }),
        'POST /api/v1/connections/{id}/upgrade/check': async () => {
          running += 1;
          most = Math.max(most, running);
          await new Promise((resolve) => setTimeout(resolve, 5));
          running -= 1;
          return { settings: {} };
        },
      },
    });
    for (const box of await screen.findAllByRole('checkbox')) {
      await user.click(box);
    }
    await user.click(await button('Upgrade chosen (15)'));
    await waitFor(() => {
      expect(h.server.requests.filter((r) => r.url.pathname.endsWith('/upgrade/check'))).toHaveLength(15);
    });
    expect(most).toBe(6);
  });

  it('UIF-U-139 a single upgrade by hand warns while a batch of the package runs, and asks for approval where needed', async () => {
    const user = userEvent.setup();
    const h = await renderIntegrations({
      initialEntries: [connectionPage],
      permissions: rights,
      packages: [...packagesData, next()],
      connections: [updatable()],
      routes: {
        ...settingsRoutes(true),
        'GET /api/v1/connections/{id}/upgrade': () => new Response(null, { status: 204 }),
        'GET /api/v1/connections/upgrades': () => ({
          items: [{ id: 'b1', status: 'running', items: [{ connectionId: 'c1', status: 'pending' }] }],
        }),
        'POST /api/v1/connections/{id}/upgrade/check': () => ({ settings: { host: 'new.local' } }),
        'POST /api/v1/connections/{id}/upgrade': () => ({ id: 'b2' }),
      },
    });
    await user.click(await button('Upgrade to 2.0.0'));
    const dialog = await screen.findByTestId('upgrade-dialog');
    await within(dialog).findByTestId('settings-change');
    const start = within(dialog).getByRole('button', { name: named('Ask for approval') });
    expect((start as HTMLButtonElement).disabled).toBe(true);
    await user.click(within(within(dialog).getByTestId('batch-warning')).getByRole('checkbox'));
    await waitFor(() => {
      expect((start as HTMLButtonElement).disabled).toBe(false);
    });
    await user.click(start);
    await waitFor(() => {
      expect(sent(h, 'POST', '/api/v1/connections/c1/upgrade')).toHaveLength(1);
    });
  });

  it('UIF-U-140 a waiting request is listed with the drafts and shows the approver who asked and what changes', async () => {
    const user = userEvent.setup();
    const batch = {
      id: 'b1',
      toVersion: '2.0.0',
      status: 'awaitingApproval',
      items: [{ connectionId: 'c1', status: 'pending' }],
      requestedBy: 'someone-else',
      requestedByName: 'Nadia',
      requestedAt: '2026-12-25T10:00:00Z',
      approvedBy: null,
      expiresAt: '2026-12-26T10:00:00Z',
      stoppedAt: null,
      reason: null,
      nextAt: null,
      finishedAt: null,
      changes: [
        {
          connectionId: 'c1',
          current: { host: 'old.local' },
          next: { host: 'new.local' },
          problem: null,
          newSecrets: ['password'],
          changedSinceRequest: true,
        },
      ],
    };
    const h = await renderIntegrations({
      initialEntries: ['/config/drafts'],
      permissions: rights,
      connections: [updatable()],
      routes: {
        'GET /api/v1/drafts': () => ({ items: [], nextCursor: null }),
        'GET /api/v1/connections/upgrades': () => ({ items: [batch] }),
        'GET /api/v1/connections/upgrades/{id}': () => batch,
        'POST /api/v1/connections/upgrades/{id}/reject': () => new Response(null, { status: 204 }),
      },
    });
    const list = await screen.findByTestId('waiting-upgrades');
    await user.click(within(list).getByRole('link'));
    const change = await screen.findByTestId('upgrade-change');
    expect(plain(document.body.textContent)).toContain('Nadia');
    expect(change.textContent).toContain('new.local');
    expect(change.textContent).toContain('the settings were changed since');
    expectNoUntranslatedText(document.body);
    await user.click(await button('Reject'));
    const confirm = await screen.findByRole('alertdialog').catch(() => screen.findByRole('dialog'));
    await user.type(within(confirm).getByRole('textbox'), 'not now');
    await user.click(within(confirm).getByRole('button', { name: named('Reject') }));
    await waitFor(() => {
      expect(sent(h, 'POST', '/api/v1/connections/upgrades/b1/reject')[0]?.body).toEqual({ reason: 'not now' });
    });
  });

  it('UIF-U-141 the requester cannot approve their own request; reasons are translated in every language', async () => {
    const harness = await renderIntegrations({
      initialEntries: ['/config/integrations/upgrades/b1'],
      permissions: rights,
      connections: [updatable()],
      routes: {
        'GET /api/v1/connections/upgrades/{id}': () => ({
          id: 'b1',
          toVersion: '2.0.0',
          status: 'stopped',
          items: [{ connectionId: 'c1', status: 'failed' }],
          requestedBy: 'u1',
          requestedAt: '2026-12-25T10:00:00Z',
          approvedBy: null,
          expiresAt: null,
          stoppedAt: 'c1',
          reason: { key: 'irt.upgrade.connectionLost', args: {} },
          nextAt: null,
          finishedAt: '2026-12-25T11:00:00Z',
        }),
      },
    });
    await screen.findByTestId('batch-items');
    expect(plain(document.body.textContent)).toContain('A connection was lost');
    expect(screen.queryByRole('button', { name: named('Approve') })).toBeNull();
    expect(
      harness.server.requests.filter((r) => r.method === 'POST' && r.url.pathname.startsWith('/api/v1/connections')),
    ).toHaveLength(0);
    for (const bundle of [appEn, appFr, appAr]) {
      const texts = bundle.config.integrations.upgrades;
      expect(Object.keys(texts.reasons)).toEqual(Object.keys(appEn.config.integrations.upgrades.reasons));
    }
  });
});
