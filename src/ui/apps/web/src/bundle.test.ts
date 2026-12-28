import { build } from 'vite';
import { describe, expect, it } from 'vitest';
import { join } from 'node:path';
import { forbiddenModules, operationOnly } from '../operationOnly.ts';

const root = join(import.meta.dirname, '..');

describe('the bundle of the web client', () => {
  it('WEB-U-001 contains the operation side and nothing of the configuration', { timeout: 120_000 }, async () => {
    const result = await build({ root, logLevel: 'silent', build: { write: false } });
    const files = [result].flat().flatMap((r) => ('output' in r ? r.output : []));
    const modules = files.flatMap((file) => (file.type === 'chunk' ? file.moduleIds : []));

    expect(modules.some((id) => id.includes('/packages/operation/src/alarms/'))).toBe(true);
    expect(modules.some((id) => id.includes('/packages/operation/src/synoptics/'))).toBe(true);
    expect(modules.some((id) => id.includes('/packages/operation/src/video/'))).toBe(true);
    expect(forbiddenModules(modules)).toEqual([]);
    expect(files.map((file) => file.fileName)).toContain('index.html');
  });

  it('WEB-U-001 a module of the configuration stops the build', async () => {
    const page = '/work/src/ui/packages/configuration/src/index.ts';
    const bad = build({
      root,
      configFile: false,
      logLevel: 'silent',
      plugins: [
        {
          name: 'test',
          resolveId: (id) => (id === 'entry' || id === page ? id : null),
          load: (id) => (id === 'entry' ? `import '${page}';` : id === page ? 'globalThis.x = 1;' : null),
        },
        operationOnly,
      ],
      build: { write: false, rolldownOptions: { input: 'entry' } },
    });
    await expect(bad).rejects.toThrow('not for the web client');
  });
});
