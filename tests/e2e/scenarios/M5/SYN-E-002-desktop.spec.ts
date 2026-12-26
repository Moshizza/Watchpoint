/**
 * SYN-E-002 — web page widgets in the desktop shell (spec SYN §4, DSK §6): a listed page is shown and can reach nothing
 * of the shell; it cannot leave its frame, open a window or another program; a redirect to an address that is not listed
 * and a certificate the machine does not trust show nothing.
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
        canvas: { width: 900, height: 300 },
        layers: [{ id: layer, name: { en: 'Pages' } }],
        elements: [widget(`${listed}/ok`, 20), widget(`${listed}/redirect`, 320), widget(`${untrusted}/unknown`, 620)],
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
  expect(await app.evaluate(() => (globalThis as { asks?: string[] }).asks)).toEqual([]);
});
