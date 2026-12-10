import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { composeFile } from './paths.ts';

const run = promisify(execFile);

/** Connection settings of the compose stack (compose/e2e.yml). Development defaults, loopback only. */
export const infra = {
  postgres: { host: '127.0.0.1', port: 55432, user: 'watchpoint', password: 'watchpoint' },
  nats: { url: 'nats://127.0.0.1:54222', token: 'devtoken' },
} as const;

export async function compose(...args: string[]): Promise<string> {
  const { stdout } = await run('docker', ['compose', '-f', composeFile, ...args], { maxBuffer: 16 * 1024 * 1024 });
  return stdout;
}

export async function startStack(): Promise<void> {
  await compose('up', '-d', '--wait');
}

/** Fresh JetStream store for a scenario: the NATS service has no volume, so recreating it drops every stream. */
export async function resetNats(): Promise<void> {
  await compose('up', '-d', '--wait', '--force-recreate', 'nats');
}

async function psql(sql: string): Promise<void> {
  await compose(
    'exec',
    '-T',
    'postgres',
    'psql',
    '-v',
    'ON_ERROR_STOP=1',
    '-U',
    infra.postgres.user,
    '-d',
    'postgres',
    '-qc',
    sql,
  );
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
