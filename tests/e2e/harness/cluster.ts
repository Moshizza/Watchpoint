import { execFile } from 'node:child_process';
import { X509Certificate } from 'node:crypto';
import { chmod, cp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { getCACertificates, setDefaultCACertificates } from 'node:tls';
import { promisify } from 'node:util';
import { ApiDriver } from './api.ts';
import { adminLogin, adminPassword } from './index.ts';
import { compose, createDatabase, dropDatabase, infra } from './infra.ts';
import { NodeProcess, type RunningNode } from './node.ts';
import { ctlDll, natsDir, nodesDir, repoRoot, seedsDir, stageDir, stageDll, uiRootDir } from './paths.ts';
import { step, writeScenario } from './steps.ts';

const run = promisify(execFile);

export interface StartClusterOptions {
  /** Seed file name in fixtures/seeds; the first node applies it. */
  seed: string;
  /** How many nodes. */
  nodes: number;
  /**
   * The event log and the leases stay on the first node alone, as in the first seconds after the third one came: a scenario about a node
   * that stops too early. Otherwise a cluster of three has three copies of them.
   */
  oneCopy?: boolean;
}

export interface RunningCluster {
  /** The nodes in the order in which they joined. Dispose the cluster, not one of them. */
  readonly nodes: readonly RunningNode[];
  /** The CA of the site, which signed the certificate of every node. */
  readonly ca: { pem: string; fingerprintSha256: string };
  /** Stops every node and removes the database (data folders and logs are kept for the report). */
  stop(): Promise<void>;
}

let instance = 0;

/**
 * Starts a cluster as a customer gets one (CLU §4.1): the first node has the database password as a secret, HTTPS and its own
 * event log server; every other one is installed, joins with `wpctl` and a token, and starts. It is ready when every node works
 * and the event log has all its copies, so that a scenario may stop one of three. Needs Linux: the nodes reach the
 * database by the address of its container, because a database on `localhost` is not one for a second machine.
 */
export async function startCluster(options: StartClusterOptions): Promise<RunningCluster> {
  instance += 1;
  const name = `e2e_${process.pid}_c${instance}`;
  const [host] = await Promise.all([
    step('address of the database', databaseAddress),
    step('new database', () => createDatabase(name)),
    step('event log server', fetchNatsServer),
  ]);
  const copies = options.oneCopy
    ? { Cluster: { Enabled: true, Replicas: 1 }, Log: { MaxBytes: '1GB', Replicas: 1 } }
    : {};
  const nodes: NodeProcess[] = [];
  const authorities = getCACertificates('default');
  const stop = async () => {
    setDefaultCACertificates(authorities);
    await Promise.all(nodes.map((node) => node.kill()));
    await Promise.all(nodes.map((node) => node.dispose()));
    await dropDatabase(name).catch(() => undefined);
  };
  try {
    const first = await install(name, 0, {
      Database: {
        // The database of the scenarios has no TLS.
        AllowInsecureRemote: true,
        Databases: {
          default: { Host: host, Port: '5432', Name: name, Username: infra.postgres.user, Tls: 'Disable' },
        },
      },
      Cluster: { Enabled: true },
      Dev: { SeedFile: join(seedsDir, options.seed) },
      ...copies,
    });
    nodes.push(first);
    await withInput([stageDll, 'secret', first.dataDir, 'database.default'], infra.postgres.password);
    await first.start();

    const pem = await readFile(join(first.dataDir, 'certs', 'site-ca.crt'), 'utf8');
    setDefaultCACertificates([...authorities, pem]);
    const admin = await ApiDriver.signIn(adminLogin, adminPassword, first.url);
    for (let index = 1; index < options.nodes; index++) {
      const node = await install(name, index, copies);
      nodes.push(node);
      await step(`node ${index + 1} joins`, async () => joinCluster(node, first.url, await joinToken(admin)));
      await node.start();
    }
    await step('every node works and has its copies', () =>
      complete(admin, options.nodes, options.nodes >= 3 && !options.oneCopy),
    );
    return { nodes, ca: { pem, fingerprintSha256: new X509Certificate(pem).fingerprint256 }, stop };
  } catch (error) {
    await stop();
    throw error;
  }
}

/** A node as its installer leaves it: the program, its settings and its event log server, never started. */
async function install(database: string, index: number, settings: Record<string, unknown>): Promise<NodeProcess> {
  const dataDir = join(nodesDir, `${database}_${index + 1}`);
  await rm(dataDir, { recursive: true, force: true });
  await mkdir(join(dataDir, 'integrations'), { recursive: true });
  await writeScenario(dataDir);
  await cp(join(stageDir, 'dev-keys'), join(dataDir, 'integrations', 'dev-keys'), { recursive: true });
  await mkdir(join(dataDir, 'bin'));
  await cp(join(natsDir, 'nats-server'), join(dataDir, 'bin', 'nats-server'));
  // Fixed ports below 32768, as for a single node (compose/e2e.yml); not the ones of the compose stack.
  const url = `https://localhost:${5080 + index}`;
  const managementUrl = `http://127.0.0.1:${9464 + index}`;
  const configFile = join(dataDir, 'watchpoint.json');
  await writeFile(
    configFile,
    JSON.stringify(
      {
        Node: { Name: `e2e-${index + 1}`, Environment: 'Development' },
        Paths: { Data: dataDir, Logs: join(dataDir, 'logs'), Binaries: join(dataDir, 'bin') },
        Http: { Urls: [url], DesktopSignIn: { Port: 8444 + index } },
        Management: { Urls: [managementUrl] },
        Nats: { Mode: 'Bundled', Port: 14300 + index, ClusterPort: 16300 + index },
        Log: { MaxBytes: '1GB' },
        Identity: { Mfa: { RequireFor: 'none' } },
        Integrations: { BuiltinPath: join(stageDir, 'builtin') },
        Api: { UiRoot: uiRootDir },
        ...settings,
      },
      null,
      2,
    ),
  );
  // Its one address has HTTPS already, so browsers use it too; port 5443 is the single node's alone.
  return new NodeProcess({ database, dataDir, configFile, url, webUrl: url, managementUrl });
}

/** A token to join, as the administrator creates it on the page of the servers (CLU §4.1). */
async function joinToken(admin: ApiDriver): Promise<string> {
  const { stepUpToken } = await admin.post<{ stepUpToken: string }>('/api/v1/auth/step-up', {
    password: adminPassword,
  });
  return (await admin.post<{ token: string }>('/api/v1/cluster/join-tokens', { stepUpToken })).token;
}

async function joinCluster(node: NodeProcess, address: string, token: string): Promise<void> {
  const tokenFile = join(node.dataDir, 'token');
  await writeFile(tokenFile, token, { mode: 0o600 });
  try {
    await run('dotnet', [
      ctlDll,
      ...['cluster', 'join', address, '--without-witness'],
      ...['--config', join(node.dataDir, 'watchpoint.json'), '--token-file', tokenFile],
    ]);
  } catch (error) {
    const { stdout = '', stderr = '' } = error as { stdout?: string; stderr?: string };
    throw new Error(`wpctl cluster join failed:\n${stdout}\n${stderr}`, { cause: error });
  } finally {
    await rm(tokenFile, { force: true });
  }
}

/**
 * Every node works, and the event log has its copies on them. The nodes say both themselves: until health calls `cluster.copies` good, the
 * first node is the only one with everything, and the others cannot go on without it (CLU §4.4).
 */
async function complete(admin: ApiDriver, count: number, withCopies: boolean): Promise<void> {
  const deadline = Date.now() + 60_000;
  let found = '';
  while (Date.now() < deadline) {
    const { members } = await admin.get<{ members: { state: string }[] }>('/api/v1/cluster');
    const { items } = await admin.get<{ items: { id: string; status: string }[] }>('/api/v1/health');
    const active = members.filter((m) => m.state === 'active').length;
    const copies = items.find((item) => item.id === 'cluster.copies')?.status;
    if (active === count && (!withCopies || copies === 'ok')) {
      return;
    }
    found = `${active} active members, cluster.copies ${copies}`;
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`the cluster of ${count} is not complete within 60 s: ${found}`);
}

/** The address of the database that is the same from every machine: the one of its container. */
async function databaseAddress(): Promise<string> {
  const container = (await compose('ps', '-q', 'postgres')).trim();
  const format = '{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}';
  const address = (await run('docker', ['inspect', '-f', format, container])).stdout.trim().split(' ')[0];
  if (!address) {
    throw new Error('the database container has no address');
  }
  return address;
}

/** Downloads the pinned server once; its checksum is verified every time (tools/ci/fetch-nats-server.sh). */
async function fetchNatsServer(): Promise<void> {
  const architecture = { x64: 'amd64', arm64: 'arm64' }[process.arch as string];
  if (process.platform !== 'linux' || architecture === undefined) {
    throw new Error('startCluster needs Linux on x64 or arm64');
  }
  const asset = `linux-${architecture}.tar.gz`;
  const script = join(repoRoot, 'tools', 'ci', 'fetch-nats-server.sh');
  const { stdout } = await run('bash', [script, asset, natsDir]);
  const archive = /nats-server-v\S+\.tar\.gz/.exec(stdout)?.[0];
  if (archive === undefined) {
    throw new Error(`no archive of nats-server: ${stdout}`);
  }
  await run('tar', [
    '-xzf',
    join(natsDir, archive),
    '-C',
    natsDir,
    '--strip-components=1',
    '--wildcards',
    '*/nats-server',
  ]);
  await chmod(join(natsDir, 'nats-server'), 0o755);
}

/** Runs a .NET program with a value on its standard input: it is on no command line and in no file. */
async function withInput(args: string[], input: string): Promise<void> {
  const running = run('dotnet', args);
  running.child.stdin?.end(input);
  await running;
}
