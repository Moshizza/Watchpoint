/**
 * E-030 — Network checks with the ping connector (Architecture/tests/e2e-scenarios.md §5).
 * An administrator adds twenty targets from a CSV file in the wizard. One does not answer, the certificate of one ends soon; then
 * a switch fails with the two cameras behind it and comes back.
 */
import { execFileSync } from 'node:child_process';
import { createHash, X509Certificate } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { mkdtemp, rm } from 'node:fs/promises';
import { createServer as createHttpsServer } from 'node:https';
import { createServer, type Server } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  openConfiguration,
  openSection,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

/** Fixed, below the ports of outgoing connections (compose/e2e.yml): a target that is stopped comes back on the same one. */
const firstPort = 12_400;
const unreachable = 'std.net.unreachable';
const certificateExpiring = 'std.net.certificateExpiring';

let node: RunningNode;
let desktop: Desktop | undefined;
let folder: string;
const servers = new Map<string, Server>();

test.beforeEach(async () => {
  desktop = undefined;
  folder = await mkdtemp(join(tmpdir(), 'wp-e030-'));
  node = await startNode({ seed: 'm2-site.json' });
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  await Promise.all([...servers.keys()].map(stop));
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await rm(folder, { recursive: true, force: true });
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

async function listen(name: string, server: Server, port: number): Promise<void> {
  await new Promise<void>((ready, failed) => server.once('error', failed).listen(port, '127.0.0.1', ready));
  servers.set(name, server);
}

/** Nothing listens there any more; the checks close their connections themselves. */
async function stop(name: string): Promise<void> {
  const server = servers.get(name);
  servers.delete(name);
  await new Promise<void>((closed) => (server === undefined ? closed() : server.close(() => closed())));
}

/** A certificate of this run only that ends in ten days, and the pin of its key. */
function certificate() {
  const [key, cert] = [join(folder, 'portal.key'), join(folder, 'portal.pem')];
  const names = ['-subj', '/CN=localhost', '-addext', 'subjectAltName=IP:127.0.0.1'];
  const files = ['-keyout', key, '-out', cert];
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '10', ...names, ...files], {
    stdio: 'ignore',
  });
  const publicKey = new X509Certificate(readFileSync(cert)).publicKey.export({ type: 'spki', format: 'der' });
  return {
    tls: { key: readFileSync(key), cert: readFileSync(cert) },
    pin: createHash('sha256').update(publicKey).digest('hex'),
  };
}

test('E-030 network checks with the ping connector', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const services = ['switch', 'camera-1', 'camera-2', ...Array.from({ length: 14 }, (_, n) => `service-${n + 1}`)];
  const portOf = new Map(services.map((name, n) => [name, firstPort + n]));
  const start = (name: string) =>
    listen(
      name,
      createServer((link) => link.end()),
      portOf.get(name)!,
    );
  await Promise.all(services.map(start));
  const portal = certificate();
  const portalPort = firstPort + services.length;
  await listen(
    'portal',
    createHttpsServer(portal.tls, (_, response) => response.end('ok')),
    portalPort,
  );

  // Step 1: twenty targets from a file. The test asks the first five; one of them does not answer.
  const service = (name: string) =>
    `${name},tcp,127.0.0.1,${portOf.get(name)},${name.startsWith('camera') ? 'switch' : ''},PT5S,PT1S`;
  const csv = [
    'id,kind,address,port,parent,interval,timeout',
    `portal,http,https://127.0.0.1:${portalPort}/,,,PT5S,PT2S`,
    `gone,tcp,127.0.0.1,${portalPort + 1},,PT5S,PT1S`,
    ...services.map(service),
    'host,icmp,127.0.0.1,,,PT5S,PT1S',
  ];
  desktop = await openConfiguration(node, adminLogin);
  const { page } = desktop;
  const next = () => page.getByRole('button', { name: 'Next', exact: true }).click();
  await openSection(page, 'Integrations');
  await page.getByRole('link', { name: 'New connection' }).click();
  await page
    .getByTestId('connector-choices')
    .getByRole('button', { name: /Network checks/ })
    .click();
  await next();
  const targets = page.getByTestId('settings-table-targets');
  await targets
    .getByLabel('CSV file')
    .setInputFiles({ name: 'targets.csv', mimeType: 'text/csv', buffer: Buffer.from(csv.join('\r\n')) });
  await targets.getByRole('button', { name: 'More', exact: true }).first().click();
  await targets
    .getByLabel('Other values of row 1 (JSON)')
    .fill(JSON.stringify({ http: { tls: { mode: 'pin', pinSha256: portal.pin } } }));
  await next();
  await page.getByRole('button', { name: 'Test the connection' }).click();
  await expect(page.getByTestId('test-result')).toHaveAttribute('data-outcome', 'warning');
  await expect(page.getByTestId('test-result')).toContainText(
    /\W*4\W* of \W*5\W* tested targets reachable \(\W*20\W* configured\)/,
  );
  await next();
  const placement = page.getByTestId('wizard-placement');
  await placement.getByRole('textbox').first().fill('Network checks');
  await placement.getByRole('combobox', { name: 'Default location' }).selectOption({ label: 'HQ › Building A' });
  await page.getByRole('button', { name: 'Create and start' }).click();
  const review = page.getByTestId('discovery-review');
  const started = new Date();
  await review.getByRole('button', { name: 'Select all' }).click({ timeout: 30_000 });
  await review.getByRole('button', { name: /^Import \W*20\W* devices$/ }).click();
  await expect(review.getByTestId('import-summary')).toContainText(/\W*20\W* of \W*20\W* devices imported\./);
  const names = ['portal', 'gone', ...services, 'host'];
  const ids = new Map<string, string>();
  for (const name of names) {
    ids.set(name, (await admin.device(name)).id);
  }

  // Step 2: every target is decided. The rules came with the package: one alarm for what is down, one for the certificate.
  const connectivity = async () => {
    const states = await admin.states([...ids.values()]);
    return Object.fromEntries(names.map((name, n) => [name, states[n]!.health.connectivity]));
  };
  const all = (others: string, except: Record<string, string>) => ({
    ...Object.fromEntries(names.map((name) => [name, others])),
    ...except,
  });
  const alarms = async () =>
    (await admin.alarms())
      .filter((alarm) => alarm.ruleKey.startsWith('std.net.'))
      .map(
        (alarm) => `${names.find((name) => ids.get(name) === alarm.device)} ${alarm.ruleKey} ${alarm.conditionActive}`,
      )
      .sort();
  await expect.poll(connectivity, { timeout: 40_000 }).toEqual(all('online', { gone: 'offline' }));
  const endsSoon = `portal ${certificateExpiring} false`;
  await expect.poll(alarms, { timeout: 10_000 }).toEqual([`gone ${unreachable} true`, endsSoon]);
  expect(Number(await admin.property(ids.get('portal')!, 'net.httpCheck.certificateExpiresInDays'))).toBe(9);
  // That something is heard (for the first time, or again) is no news here.
  const kinds = async (name: string) =>
    (await admin.events(ids.get(name)!, started, new Date(Date.now() + 1_000)))
      .map((event) => event.kind)
      .filter((kind) => kind !== 'health.cameOnline')
      .sort();
  expect(await kinds('portal')).toEqual(['net.httpCheck.certificateExpiring']);

  // Step 3: the switch fails with what is behind it. One alarm, and nobody is told that the cameras are down.
  const behind = ['camera-1', 'camera-2'];
  await Promise.all(['switch', ...behind].map(stop));
  await expect
    .poll(connectivity, { timeout: 40_000 })
    .toEqual(all('online', { gone: 'offline', switch: 'offline', 'camera-1': 'unknown', 'camera-2': 'unknown' }));
  await expect
    .poll(alarms, { timeout: 10_000 })
    .toEqual([`gone ${unreachable} true`, endsSoon, `switch ${unreachable} true`]);

  // Step 4: all back. The alarm of the switch ends; the cameras were never down.
  await Promise.all(['switch', ...behind].map(start));
  await expect.poll(connectivity, { timeout: 40_000 }).toEqual(all('online', { gone: 'offline' }));
  await expect
    .poll(alarms, { timeout: 10_000 })
    .toEqual([`gone ${unreachable} true`, endsSoon, `switch ${unreachable} false`]);
  expect(await kinds('switch')).toEqual(['health.wentOffline', 'net.tcpCheck.cameUp', 'net.tcpCheck.wentDown']);
  for (const camera of behind) {
    expect(await kinds(camera)).toEqual([]);
  }
});
