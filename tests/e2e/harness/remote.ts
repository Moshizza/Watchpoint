import { compose, composeDown } from './infra.ts';

const proxyApi = 'http://127.0.0.1:18474';
const linkPort = 17444;
const apiPort = 17443;
/** The machine of the harness, as the containers of the other network see it. */
const node = 'host.docker.internal';
const services = ['remote-link', 'remote-host', 'remote-device'] as const;
const profile = ['--profile', 'remote'] as const;

/** Settings of a node that remote hosts reach only through the link of {@link RemoteSite}. */
export const remoteSettings = {
  Hosts: { Remote: { Urls: ['https://127.0.0.1:7444'], PublicAddresses: [`https://${node}:${linkPort}`] } },
} as const;

/** The network device of the remote site as a connection needs it: only the machine next to it knows the name. */
export const remoteDevice = { address: 'remote-device', trapPort: 1162 } as const;

/**
 * A second site (E-034): a machine that runs the integration host, and a network device that only this machine reaches. The
 * way from there to the node goes through Toxiproxy, which can cut it. All of it in containers (compose/e2e.yml, profile `remote`).
 */
export class RemoteSite {
  /** Starts the link and the device; the host runs once it is paired. */
  static async start(): Promise<RemoteSite> {
    const site = new RemoteSite();
    await site.remove();
    await compose(...profile, 'up', '-d', '--wait', 'remote-link', 'remote-device');
    await site.proxy('POST', 'proxies', { name: 'link', listen: `0.0.0.0:${linkPort}`, upstream: '127.0.0.1:7444' });
    await site.proxy('POST', 'proxies', { name: 'api', listen: `0.0.0.0:${apiPort}`, upstream: '127.0.0.1:5443' });
    return site;
  }

  private async proxy(method: string, path: string, body: unknown): Promise<void> {
    const response = await fetch(`${proxyApi}/${path}`, { method, body: JSON.stringify(body) });
    if (!response.ok) {
      throw new Error(`toxiproxy ${method} ${path}: ${response.status} ${await response.text()}`);
    }
  }

  /** What an administrator does on the other machine: `pair <code> <address>` with the fingerprint, then the service runs. */
  async pair(code: string, caFingerprint: string): Promise<void> {
    const address = `https://${node}:${apiPort}`;
    const command = ['pair', code, address, '--ca-fingerprint', caFingerprint, '--data', '/data'];
    await compose(...profile, 'run', '--rm', '-T', 'remote-host', ...command);
    await compose(...profile, 'up', '-d', 'remote-host');
  }

  cut = () => this.proxy('POST', 'proxies/link', { enabled: false });
  restore = () => this.proxy('POST', 'proxies/link', { enabled: true });

  /** Runs a command in the network device. */
  device = (command: string) => compose(...profile, 'exec', '-T', 'remote-device', 'sh', '-ec', command);

  /** The device says that one of its ports went down or came up (IF-MIB, SNMP v2c). */
  async trap(port: number, kind: 'linkDown' | 'linkUp'): Promise<void> {
    const notification = `1.3.6.1.6.3.1.1.5.${kind === 'linkDown' ? 3 : 4}`;
    const target = `remote-host:${remoteDevice.trapPort}`;
    await this.device(`snmptrap -v2c -c public ${target} '' ${notification} 1.3.6.1.2.1.2.2.1.1.${port} i ${port}`);
  }

  log = () => compose(...profile, 'logs', '--no-color', '--tail', '80', 'remote-host', 'remote-device');

  remove = () => composeDown('remote', services, ['remote-host']);
}
