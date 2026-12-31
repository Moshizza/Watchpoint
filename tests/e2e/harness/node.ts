import { spawn, type ChildProcess } from 'node:child_process';
import { createWriteStream, type WriteStream } from 'node:fs';
import { cp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { basename, join } from 'node:path';
import { createDatabase, dropDatabase, infra, resetNats } from './infra.ts';
import { hostDll, nodesDir, seedsDir, stageDir, uiRootDir } from './paths.ts';
import { step, writeScenario } from './steps.ts';

/** HST §4 Development values used by every scenario (E-001: the desktop adds `http://localhost:5080`). */
export const nodeUrl = 'http://localhost:5080';
/** The same node over HTTPS with the certificate it makes itself, for browsers: some take the session cookie only over HTTPS. */
export const webUrl = 'https://localhost:5443';
export const managementUrl = 'http://127.0.0.1:9464';

/**
 * Error/Critical lines every scenario tolerates (e2e-scenarios §1: a scenario fails on any other): the bootstrap
 * administrator warning of a first start in Development (no `WATCHPOINT_BOOTSTRAP_ADMIN_PASSWORD`; the seed creates
 * the administrator right after).
 */
export const commonAllowedErrors: readonly RegExp[] = [/No administrator account exists/];

/**
 * Tolerated only while the node starts (between the harness's own markers, until it saw `/health/ready` answer 200):
 * the harness polls readiness, and health checks fail (or throw, before their schema is migrated) until then.
 */
const startingMarker = '[e2e] harness: node starting';
const readyMarker = '[e2e] harness: node ready';
const startupAllowedErrors: readonly RegExp[] = [
  /Health check \S+ (with status Unhealthy|threw an unhandled exception)/,
];

export interface StartNodeOptions {
  /** Seed file name in fixtures/seeds (HST §9 format). */
  seed: string;
  /** Extra settings merged over the scenario defaults (HST §4 keys as nested objects). */
  settings?: Record<string, unknown>;
}

export interface RunningNode {
  readonly url: string;
  /** For browsers: HTTPS, with a certificate nobody knows (`ignoreHTTPSErrors`). */
  readonly webUrl: string;
  readonly database: string;
  readonly dataDir: string;
  readonly logFile: string;
  /** Graceful stop (SIGTERM); resolves with the exit code. */
  stop(): Promise<number | null>;
  /** Crash (SIGKILL). */
  kill(): Promise<void>;
  /** Merges settings into the node's configuration file; they hold from the next start. */
  configure(settings: Record<string, unknown>): Promise<void>;
  /** Starts the node again on the same database, data folder and NATS store (restart scenarios). */
  start(): Promise<void>;
  /** Error/Critical log entries not matched by the common allow-list nor by `allowed`. */
  unexpectedErrors(allowed?: readonly RegExp[]): Promise<string[]>;
  /** Stops the node if running and removes its database (data folder and log are kept for the report). */
  dispose(): Promise<void>;
}

let instance = 0;

/**
 * Starts a node built from source (global set-up) on a fresh database and a fresh NATS store, with the seed,
 * and waits for `/health/ready` (E-001 step 1: within 60 s).
 */
export async function startNode(options: StartNodeOptions): Promise<RunningNode> {
  instance += 1;
  const name = `e2e_${process.pid}_${instance}`;
  const dataDir = join(nodesDir, name);
  await rm(dataDir, { recursive: true, force: true });
  await mkdir(join(dataDir, 'integrations'), { recursive: true });
  await cp(join(stageDir, 'dev-keys'), join(dataDir, 'integrations', 'dev-keys'), { recursive: true });
  await writeScenario(dataDir);
  await step('new database and new event log', () => Promise.all([createDatabase(name), resetNats()]));

  const settings = merge(
    {
      Node: { Name: 'e2e', Environment: 'Development' },
      Paths: { Data: dataDir, Logs: join(dataDir, 'logs') },
      Http: { Urls: [nodeUrl, webUrl] },
      Management: { Urls: [managementUrl] },
      Nats: { Mode: 'External', Url: infra.nats.url, Token: infra.nats.token },
      Database: {
        Databases: {
          default: {
            Host: infra.postgres.host,
            Port: String(infra.postgres.port),
            Name: name,
            Username: infra.postgres.user,
            PasswordDev: infra.postgres.password,
            Tls: 'Disable',
          },
        },
      },
      Dev: { SeedFile: join(seedsDir, options.seed) },
      // MFA is required for administrators by default (IDN §10); the scenarios sign in with a password only.
      Identity: { Mfa: { RequireFor: 'none' } },
      Integrations: { BuiltinPath: join(stageDir, 'builtin') },
      Api: { UiRoot: uiRootDir },
    },
    options.settings ?? {},
  );
  const configFile = join(dataDir, 'watchpoint.json');
  await writeFile(configFile, JSON.stringify(settings, null, 2));

  const node = new NodeProcess({ database: name, dataDir, configFile, url: nodeUrl, webUrl, managementUrl });
  try {
    await node.start();
  } catch (error) {
    await node.dispose();
    throw error;
  }
  return node;
}

export class NodeProcess implements RunningNode {
  readonly url: string;
  readonly webUrl: string;
  readonly logFile: string;
  private child: ChildProcess | undefined;
  private exited: Promise<number | null> = Promise.resolve(null);
  private log: WriteStream;

  readonly database: string;
  readonly dataDir: string;
  private readonly configFile: string;
  private readonly managementUrl: string;

  constructor(node: {
    database: string;
    dataDir: string;
    configFile: string;
    url: string;
    webUrl: string;
    managementUrl: string;
  }) {
    this.database = node.database;
    this.dataDir = node.dataDir;
    this.configFile = node.configFile;
    this.url = node.url;
    this.webUrl = node.webUrl;
    this.managementUrl = node.managementUrl;
    this.logFile = join(node.dataDir, 'node.log');
    this.log = createWriteStream(this.logFile, { flags: 'a' });
  }

  async start(): Promise<void> {
    if (this.child) {
      throw new Error('node already running');
    }
    const args = [hostDll, '--config', this.configFile];
    // Containers and CI images may run as root; the host refuses elevation unless told (HST §12).
    if (process.getuid?.() === 0) {
      args.push('--allow-elevated');
    }
    // The node is a plain child process, not a service: a CI runner that is itself a systemd unit passes
    // INVOCATION_ID (and maybe NOTIFY_SOCKET) down, and the host refuses Development under a service (HST §12).
    const { INVOCATION_ID: _invocation, NOTIFY_SOCKET: _notify, ...env } = process.env;
    const child = spawn('dotnet', args, {
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...env, DOTNET_NOLOGO: '1' },
    });
    this.child = child;
    this.log.write(`${startingMarker}\n`);
    child.stdout?.pipe(this.log, { end: false });
    child.stderr?.pipe(this.log, { end: false });
    this.exited = new Promise((resolve) => {
      child.once('exit', (code) => {
        this.child = undefined;
        resolve(code);
      });
    });
    await step(`start of the node ${basename(this.dataDir)}`, () => this.waitReady(60_000));
  }

  private async waitReady(timeoutMs: number): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
      if (!this.child) {
        const code = await this.exited;
        throw new Error(`node exited during start-up (exit ${code}); log: ${this.logFile}\n${await this.logTail(40)}`);
      }
      try {
        const response = await fetch(`${this.managementUrl}/health/ready`);
        if (response.status === 200) {
          this.log.write(`${readyMarker}\n`);
          return;
        }
      } catch {
        // not listening yet
      }
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    throw new Error(`node not ready within ${timeoutMs / 1000} s; log: ${this.logFile}\n${await this.logTail(40)}`);
  }

  /** The last lines of the node log, for start-up errors (CI shows them without downloading the report). */
  private async logTail(lines: number): Promise<string> {
    const text = await readFile(this.logFile, 'utf8').catch(() => '');
    return text.split('\n').slice(-lines).join('\n');
  }

  async configure(settings: Record<string, unknown>): Promise<void> {
    const known = JSON.parse(await readFile(this.configFile, 'utf8')) as Record<string, unknown>;
    await writeFile(this.configFile, JSON.stringify(merge(known, settings), null, 2));
  }

  async stop(): Promise<number | null> {
    const child = this.child;
    if (!child) {
      return null;
    }
    child.kill('SIGTERM');
    const timeout = setTimeout(() => child.kill('SIGKILL'), 45_000);
    const code = await this.exited;
    clearTimeout(timeout);
    return code;
  }

  async kill(): Promise<void> {
    const child = this.child;
    if (child) {
      child.kill('SIGKILL');
      await this.exited;
    }
  }

  async unexpectedErrors(allowed: readonly RegExp[] = []): Promise<string[]> {
    const text = await readFile(this.logFile, 'utf8');
    const patterns = [...commonAllowedErrors, ...allowed];
    const unexpected: string[] = [];
    let starting = false;
    for (const line of text.split('\n')) {
      if (line === startingMarker) {
        starting = true;
      } else if (line === readyMarker) {
        starting = false;
      }
      if (
        /^\[\d{2}:\d{2}:\d{2} (ERR|FTL)\]/.test(line) &&
        !patterns.some((pattern) => pattern.test(line)) &&
        !(starting && startupAllowedErrors.some((pattern) => pattern.test(line)))
      ) {
        unexpected.push(line);
      }
    }
    return unexpected;
  }

  async dispose(): Promise<void> {
    await this.kill();
    this.log.end();
    await dropDatabase(this.database).catch(() => undefined);
  }
}

function merge(target: Record<string, unknown>, source: Record<string, unknown>): Record<string, unknown> {
  for (const [key, value] of Object.entries(source)) {
    const current = target[key];
    target[key] = isObject(current) && isObject(value) ? merge({ ...current }, value) : value;
  }
  return target;
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
