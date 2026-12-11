import { spawn, type ChildProcess } from 'node:child_process';
import { createWriteStream } from 'node:fs';
import { mkdir } from 'node:fs/promises';
import { join } from 'node:path';
import { workDir, wpsimDll } from './paths.ts';

/** Port of the remote simulator, as in the C-SIM default `url` (`ws://localhost:5090/sim`). */
export const wpsimPort = 5090;
export const wpsimUrl = `ws://localhost:${wpsimPort}/sim`;
const control = `http://127.0.0.1:${wpsimPort}/control`;

/**
 * The remote simulator `wpsim` (C-SIM §7) as a process of the harness: it binds loopback only, so it cannot be a
 * compose service reachable from the node. Control REST: drop, pause, resume, inject, stats.
 */
export class Wpsim {
  private readonly child: ChildProcess;

  private constructor(child: ChildProcess) {
    this.child = child;
  }

  static async start(name: string): Promise<Wpsim> {
    await mkdir(join(workDir, 'wpsim'), { recursive: true });
    const log = createWriteStream(join(workDir, 'wpsim', `${name}.log`));
    const child = spawn('dotnet', [wpsimDll, String(wpsimPort)], { stdio: ['ignore', 'pipe', 'pipe'] });
    child.stdout?.pipe(log);
    child.stderr?.pipe(log);
    const sim = new Wpsim(child);
    const deadline = Date.now() + 30_000;
    while (Date.now() < deadline) {
      if (child.exitCode !== null) {
        throw new Error(`wpsim exited (${child.exitCode})`);
      }
      try {
        if ((await fetch(`${control}/stats`)).ok) {
          return sim;
        }
      } catch {
        // not listening yet
      }
      await new Promise((resolve) => setTimeout(resolve, 200));
    }
    child.kill('SIGKILL');
    throw new Error('wpsim not listening within 30 s');
  }

  private async post(path: string, body?: unknown): Promise<unknown> {
    const response = await fetch(`${control}/${path}`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body ?? {}),
    });
    if (!response.ok) {
      throw new Error(`wpsim ${path}: ${response.status}`);
    }
    return response.json();
  }

  drop = () => this.post('drop');
  pause = () => this.post('pause');
  resume = () => this.post('resume');
  /** Injects an event (`event` + string payload) or a property change (`props`). */
  inject = (body: {
    device: string;
    event?: string;
    payload?: Record<string, string>;
    props?: Record<string, string>;
  }) => this.post('inject', body);

  async stop(): Promise<void> {
    if (this.child.exitCode === null) {
      const exited = new Promise((resolve) => this.child.once('exit', resolve));
      this.child.kill('SIGTERM');
      await exited;
    }
  }
}
