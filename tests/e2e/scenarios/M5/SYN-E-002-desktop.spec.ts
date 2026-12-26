/**
 * SYN-E-002 — web page widgets in the desktop shell (spec SYN §4, DSK §6): a listed page is shown and can reach nothing
 * of the shell; it cannot leave its frame, open a window or another program; a redirect to an address that is not listed
 * and a certificate the machine does not trust show nothing. A web link opens outside only after the question, one that
 * is not listed opens nothing, and the copied link of a device leads back to it.
 */
import { execFileSync } from 'node:child_process';
import { createHash, X509Certificate } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { createServer, type Server } from 'node:https';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const listed = 'https://localhost:5443/page';
const untrusted = 'https://localhost:5444/page';

/** What the listed page tries, and tells its own server about. */
const page = `<!doctype html><title>listed</title><p id="shown">The listed page</p><script>
  const tried = [];
  const attempt = (name, what) => { try { tried.push(name + ':' + what()); } catch { tried.push(name + ':refused'); } };
  attempt('bridge', () => typeof window.watchpointDesktop + ',' + typeof window.watchpointShell);
  attempt('window', () => String(window.open('https://127.0.0.1:5443/popup')));
  attempt('top', () => { window.top.location = 'https://127.0.0.1:5443/top'; return 'asked'; });
  navigator.geolocation.getCurrentPosition(
    () => fetch('report?place=granted'),
    () => fetch('report?place=refused'),
  );
  // Said first: the navigation below ends what the document still has to do.
  fetch('report?tried=' + encodeURIComponent(tried.join(';'))).catch(() => {});
  setTimeout(() => { location.href = 'mailto:someone@example.org'; }, 500);
</script>`;

let node: RunningNode;
let desktop: Desktop;
let folder: string;
const servers: Server[] = [];
const asked: string[] = [];

/** A certificate of this run only, for localhost and 127.0.0.1. */
function certificate(name: string) {
  const key = join(folder, `${name}.key`);
  const cert = join(folder, `${name}.pem`);
  execFileSync(
    'openssl',
    ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=localhost'].concat([
      '-addext',
      'subjectAltName=DNS:localhost,IP:127.0.0.1',
      '-keyout',
      key,
      '-out',
      cert,
    ]),
    { stdio: 'ignore' },
  );
  return { key: readFileSync(key), cert: readFileSync(cert) };
}

async function serve(port: number, tls: { key: Buffer; cert: Buffer }) {
  const server = createServer(tls, (request, response) => {
    asked.push(`${String(port)} ${request.headers.host ?? ''}${request.url ?? ''}`);
    if (request.url === '/page/redirect') {
      response.writeHead(302, { Location: 'https://127.0.0.1:5443/elsewhere' }).end();
      return;
    }
    response.writeHead(200, { 'Content-Type': 'text/html' }).end(request.url === '/page/ok' ? page : '<p>other</p>');
  });
  await new Promise<void>((ready) => server.listen(port, ready));
  servers.push(server);
}

test.beforeEach(async () => {
  folder = mkdtempSync(join(tmpdir(), 'wp-web-'));
  const trusted = certificate('trusted');
  await serve(5443, trusted);
  await serve(5444, certificate('unknown'));
  const key = new X509Certificate(trusted.cert).publicKey.export({ type: 'spki', format: 'der' });
  node = await startNode({ seed: 'm1-basic.json', settings: { Synoptics: { AllowedUrls: [listed, untrusted] } } });
  desktop = await launchDesktop({
    args: [`--ignore-certificate-errors-spki-list=${createHash('sha256').update(key).digest('base64')}`],
  });
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  servers.splice(0).forEach((server) => server.close());
  asked.length = 0;
  rmSync(folder, { recursive: true, force: true });
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('SYN-E-002 web page widgets in the shell', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const layer = crypto.randomUUID();
  const id = crypto.randomUUID();
  const widget = (url: string, x: number) => ({
    id: crypto.randomUUID(),
    type: 'widget',
    widget: 'webPage',
    layer,
    url,
    x,
    y: 40,
    w: 240,
    h: 160,
  });
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');
  const link = (name: string, url: string, x: number) => ({
    id: crypto.randomUUID(),
    type: 'link',
    layer,
    target: { url },
    label: { en: name },
    x,
    y: 240,
  });
  const created = await admin.raw('POST', '/api/v1/drafts', { body: { name: 'Web plan' } });
  const draft = ((await created.json()) as { id: string }).id;
  const written = await admin.raw('PUT', `/api/v1/drafts/${draft}/entries`, {
    headers: { 'if-match': created.headers.get('etag') ?? '' },
    body: {
      ref: { type: 'synoptics.document', id },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id,
        kind: 'plan',
        name: { en: 'Web plan' },
        canvas: { width: 900, height: 320 },
        layers: [{ id: layer, name: { en: 'Pages' } }],
        elements: [
          widget(`${listed}/ok`, 20),
          widget(`${listed}/redirect`, 320),
          widget(`${untrusted}/unknown`, 620),
          link('Manual', `${listed}/manual`, 20),
          link('Old manual', `${listed}/old`, 320),
          { id: crypto.randomUUID(), type: 'device', layer, device: door.id, x: 620, y: 240 },
        ],
      },
    },
  });
  await admin.raw('POST', `/api/v1/drafts/${draft}/publish`, {
    headers: { 'if-match': written.headers.get('etag') ?? '' },
    body: { comment: 'SYN-E-002' },
  });

  const { page: shell, app } = desktop;
  // Whatever would ask the person to open a browser or another program is counted instead of shown.
  await app.evaluate(({ dialog, shell: electronShell }) => {
    const seen = ((globalThis as { asks?: string[] }).asks = [] as string[]);
    dialog.showMessageBox = (() => {
      seen.push('dialog');
      return Promise.resolve({ response: 1, checkboxChecked: false });
    }) as typeof dialog.showMessageBox;
    electronShell.openExternal = (url: string) => {
      seen.push(url);
      return Promise.resolve();
    };
  });
  // As after a change of the list: the second link was listed when the plan was published and is not any more.
  await app
    .context()
    .route('**/api/v1/synoptics/web-addresses', (route) =>
      route.fulfill({ json: { items: [listed, untrusted], links: [`${listed}/manual`] } }),
    );
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await shell.getByRole('button', { name: 'Synoptics' }).click();
  await shell.getByRole('link', { name: 'Web plan' }).click();
  const address = shell.url();

  // (1) The listed page is shown, in a frame.
  await expect(shell.frameLocator('iframe').first().locator('#shown')).toHaveText('The listed page');
  // (2) and (3) It has no bridge, opens nothing, goes nowhere and gets no permission.
  const reported = () => decodeURIComponent(asked.find((a) => a.includes('report?tried=')) ?? '');
  await expect.poll(reported).toContain('bridge:undefined,undefined');
  expect(reported()).toContain('window:null');
  await expect.poll(() => asked.some((a) => a.endsWith('report?place=refused'))).toBe(true);
  expect(asked.some((a) => a.endsWith('report?place=granted'))).toBe(false);
  expect(await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().length)).toBe(1);
  // (4) The page whose certificate is not trusted was never asked for anything.
  // (5) The redirect was followed by nothing: its target is not listed.
  await expect.poll(() => asked.some((a) => a.endsWith('/page/redirect'))).toBe(true);
  await shell.waitForTimeout(1_500);
  expect(asked.filter((a) => a.startsWith('5444'))).toEqual([]);
  expect(asked.filter((a) => a.includes('127.0.0.1'))).toEqual([]);
  expect(shell.url()).toBe(address);
  const asks = () => app.evaluate(() => (globalThis as { asks?: string[] }).asks ?? []);
  expect(await asks()).toEqual([]);

  // A link that is not listed says so and opens nothing.
  const list = shell.getByRole('navigation', { name: 'On this plan' });
  await list.getByRole('button', { name: 'Old manual' }).click();
  await expect(shell.getByText('This address is not allowed here.')).toBeVisible();
  expect(await asks()).toEqual([]);
  // A listed one: the shell asks first, and only a yes opens the browser.
  await list.getByRole('button', { name: 'Manual', exact: true }).click();
  await expect.poll(asks).toEqual(['dialog']);
  await app.evaluate(({ dialog }) => {
    dialog.showMessageBox = (() => {
      (globalThis as { asks?: string[] }).asks?.push('dialog');
      return Promise.resolve({ response: 0, checkboxChecked: false });
    }) as typeof dialog.showMessageBox;
  });
  await list.getByRole('button', { name: 'Manual', exact: true }).click();
  await expect.poll(asks).toEqual(['dialog', 'dialog', `${listed}/manual`]);
  expect(await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().length)).toBe(1);

  // The copied link of the door leads back to the plan, on the door.
  await list.getByRole('button', { name: 'Door 0001' }).click({ button: 'right' });
  await shell.getByRole('menuitem', { name: 'Copy link' }).click();
  const copied = () => app.evaluate(({ clipboard }) => clipboard.readText());
  await expect.poll(copied).toContain(`/synoptics/${id}?focus=${door.id}`);
  const pasted = await copied();
  expect(pasted).not.toContain('profile=');
  await shell.getByRole('button', { name: 'Synoptics' }).click();
  await expect(shell.getByRole('link', { name: 'Web plan' })).toBeVisible();
  // Opened the way a window of this machine opens an address: with its own profile.
  const opened = new URL(pasted);
  opened.search = new URL(shell.url()).search;
  await shell.goto(opened.toString());
  await shell.reload();
  await expect(shell.getByRole('heading', { name: 'Web plan' })).toBeVisible();
});
