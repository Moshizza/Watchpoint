import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { composeFile } from './paths.ts';

const run = promisify(execFile);

/** Connection settings of the compose stack (compose/e2e.yml). Development defaults, loopback only. */
export const infra = {
  postgres: { host: '127.0.0.1', port: 15432, user: 'watchpoint', password: 'watchpoint' },
  nats: { url: 'nats://127.0.0.1:14222', token: 'devtoken' },
  mailpit: { host: '127.0.0.1', smtpPort: 11025, api: 'http://127.0.0.1:18025/api/v1' },
} as const;

export async function compose(...args: string[]): Promise<string> {
  const { stdout } = await run('docker', ['compose', '-f', composeFile, ...args], { maxBuffer: 16 * 1024 * 1024 });
  return stdout;
}

/** Removes the containers and volumes of a profile of the stack: of these services only, the rest goes on. */
export async function composeDown(
  profile: string,
  services: readonly string[],
  volumes: readonly string[],
): Promise<void> {
  await compose('--profile', profile, 'rm', '-sfv', ...services);
  await run('docker', ['volume', 'rm', '-f', ...volumes.map((volume) => `watchpoint-e2e_${volume}`)]);
}

export async function startStack(): Promise<void> {
  await compose('up', '-d', '--wait');
}

/** Fresh JetStream store for a scenario: the NATS service has no volume, so recreating it drops every stream. */
export async function resetNats(): Promise<void> {
  await compose('up', '-d', '--wait', '--force-recreate', 'nats');
}

async function psql(statement: string, database = 'postgres'): Promise<string> {
  return compose(
    'exec',
    '-T',
    'postgres',
    'psql',
    '-v',
    'ON_ERROR_STOP=1',
    '-U',
    infra.postgres.user,
    '-d',
    database,
    '-Atqc',
    statement,
  );
}

/**
 * Runs a statement on a scenario's database while its node is down. Only for what no API can do then
 * (E-003: keep the restarted node's connection stopped so its recovered state can be read).
 */
export async function sql(database: string, statement: string): Promise<string> {
  return psql(statement, database);
}

/** Creates an empty database for one scenario (the node migrates it at start). */
export async function createDatabase(name: string): Promise<void> {
  if (!/^[a-z0-9_]{1,63}$/.test(name)) {
    throw new Error(`invalid database name ${name}`);
  }
  await psql(`drop database if exists ${name} with (force)`);
  await psql(`create database ${name}`);
}

export async function dropDatabase(name: string): Promise<void> {
  await psql(`drop database if exists ${name} with (force)`);
}
