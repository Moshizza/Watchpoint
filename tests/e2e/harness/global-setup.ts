import { execFile } from 'node:child_process';
import { existsSync } from 'node:fs';
import { mkdir, rm, symlink } from 'node:fs/promises';
import { join } from 'node:path';
import { promisify } from 'node:util';
import type { FullConfig } from '@playwright/test';
import { startStack } from './infra.ts';
import { desktopShell, desktopUiDist, repoRoot, stageDir, stageDll, uiRootDir, webDist, workDir } from './paths.ts';

const run = promisify(execFile);

async function step(name: string, file: string, args: string[], cwd = repoRoot): Promise<void> {
  const started = Date.now();
  try {
    await run(file, args, { cwd, maxBuffer: 64 * 1024 * 1024, env: { ...process.env, DOTNET_NOLOGO: '1' } });
  } catch (error) {
    const { stdout = '', stderr = '' } = error as { stdout?: string; stderr?: string };
    throw new Error(`${name} failed:\n${stdout.slice(-8000)}\n${stderr.slice(-8000)}`, { cause: error });
  }
  console.log(`[e2e] ${name} (${Math.round((Date.now() - started) / 1000)} s)`);
}

/** pnpm of the running `pnpm run e2e` (npm_execpath), else `pnpm` from PATH. */
function pnpm(args: string[]): [string, string[]] {
  const execPath = process.env['npm_execpath'];
  return execPath && /pnpm/.test(execPath) ? [process.execPath, [execPath, ...args]] : ['pnpm', args];
}

/**
 * Once per run (e2e-scenarios §1): compose stack up; node, staging tool and wpsim built from source (Release);
 * the connectors of the scenarios staged as builtin packages signed with a fresh development key; desktop UI bundle and shell
 * built. `E2E_SKIP_BUILD=1` reuses existing build outputs (local iterations; CI always builds).
 */
export default async function globalSetup(config: FullConfig): Promise<void> {
  const desktop = config.projects.some((project) => project.name === 'desktop');
  // The UI contract tests (tests/ui/contract) open the desktop UI bundle in a browser: the bundle, not the shell.
  const desktopUi = desktop || config.projects.some((project) => project.name === 'contract');
  const web = config.projects.some((project) => project.name === 'web');
  await mkdir(workDir, { recursive: true });
  const stack = startStack();

  if (process.env['E2E_SKIP_BUILD'] !== '1') {
    for (const project of [
      'src/service/Watchpoint.Host',
      'src/service/Watchpoint.Ctl',
      'tests/e2e/stage',
      'tools/wpsim',
    ]) {
      await step(`dotnet build ${project}`, 'dotnet', ['build', project, '-c', 'Release', '-v', 'q', '-nologo']);
    }
    if (desktopUi) {
      await step('build desktop UI', ...pnpm(['--filter', '@watchpoint/desktop-ui', 'run', 'build']));
    }
    if (web) {
      await step('build web client', ...pnpm(['--filter', '@watchpoint/web', 'run', 'build']));
    }
    if (desktop) {
      await step('build desktop shell', ...pnpm(['--filter', '@watchpoint/desktop', 'run', 'build']));
    }
  }
  if (desktop && !existsSync(join(desktopShell, 'node_modules', 'electron', 'dist'))) {
    // The workspace allows no install scripts (pnpm-workspace.yaml), so the Electron binary is fetched here.
    await step('install Electron binary', process.execPath, ['node_modules/electron/install.js'], desktopShell);
  }

  await step('stage connector packages', 'dotnet', [stageDll, stageDir, join(repoRoot, 'src/integrations')]);
  await rm(uiRootDir, { recursive: true, force: true });
  await mkdir(uiRootDir, { recursive: true });
  await symlink(desktopUiDist, join(uiRootDir, 'desktop'), 'dir');
  await symlink(webDist, join(uiRootDir, 'web'), 'dir');
  await stack;
}
