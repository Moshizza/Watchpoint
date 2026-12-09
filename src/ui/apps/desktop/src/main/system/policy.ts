import { join } from 'node:path';
import { z } from 'zod';
import type { JsonFiles } from './files.ts';

/** The machine-wide policy file (spec DSK §4.1), writable by administrators only. */
export function machinePolicyFile(platform: NodeJS.Platform, programData = 'C:\\ProgramData'): string {
  switch (platform) {
    case 'win32':
      return join(programData, 'Watchpoint', 'desktop-profiles.json');
    case 'darwin':
      return '/Library/Application Support/Watchpoint/desktop-profiles.json';
    default:
      return '/etc/watchpoint/desktop-profiles.json';
  }
}

/** Policy files in priority order: `--profile-file=<path>` first, then the machine-wide file. */
export function policyFiles(argv: readonly string[], machineFile: string): string[] {
  const flag = argv.find((arg) => arg.startsWith('--profile-file='));
  const fromFlag = flag?.slice('--profile-file='.length);
  return fromFlag ? [fromFlag, machineFile] : [machineFile];
}

const devToolsPolicy = z.object({ allowDevTools: z.boolean().optional() });

/**
 * Whether `--devtools` may open DevTools in a packaged build (spec DSK §6). Read from the machine-wide
 * file only: a `--profile-file` is chosen by whoever starts the shell, so it cannot grant this.
 */
export function policyAllowsDevTools(files: JsonFiles, machineFile: string): boolean {
  const parsed = devToolsPolicy.safeParse(files.read(machineFile));
  return parsed.success && parsed.data.allowDevTools === true;
}

/**
 * `--user-data-dir=<path>`: a separate profile store, vault and logs (end-to-end tests start from an empty
 * store, kiosk setups run one instance per screen). Only the user's own data moves; policy files do not.
 */
export function userDataOverride(argv: readonly string[]): string | undefined {
  const flag = argv.find((arg) => arg.startsWith('--user-data-dir='));
  const path = flag?.slice('--user-data-dir='.length);
  return path ? path : undefined;
}
