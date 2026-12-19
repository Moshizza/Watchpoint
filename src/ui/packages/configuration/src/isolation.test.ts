import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

/** The repository root: the folder holding `pnpm-workspace.yaml`, above the test's working directory. */
function findRepo(): string {
  let dir = process.cwd();
  while (!existsSync(join(dir, 'pnpm-workspace.yaml'))) {
    const parent = dirname(dir);
    if (parent === dir) {
      throw new Error('pnpm-workspace.yaml not found');
    }
    dir = parent;
  }
  return dir;
}

const repo = findRepo();
const packageId = '@watchpoint/configuration';

interface Manifest {
  dependencies?: Record<string, string>;
  devDependencies?: Record<string, string>;
  peerDependencies?: Record<string, string>;
  optionalDependencies?: Record<string, string>;
}

/** Every workspace member (pnpm-workspace.yaml) except this package. */
function members(): string[] {
  const roots = ['src/ui/packages', 'src/ui/apps', 'src/mobile', 'tests'];
  const found = [join(repo, 'src/ui')];
  for (const root of roots) {
    let entries: string[] = [];
    try {
      entries = readdirSync(join(repo, root));
    } catch {
      continue;
    }
    for (const entry of entries) {
      const dir = join(repo, root, entry);
      try {
        statSync(join(dir, 'package.json'));
        found.push(dir);
      } catch {
        // not a package
      }
    }
  }
  return found.filter((dir) => !dir.endsWith('/packages/configuration'));
}

function sources(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      return entry.name === 'node_modules' || entry.name === 'dist' || entry.name === 'out' ? [] : sources(path);
    }
    return /\.(?:[cm]?[jt]sx?)$/.test(entry.name) ? [path] : [];
  });
}

describe('configuration package isolation', () => {
  it('UIF-U-004 only the desktop UI bundle depends on or imports @watchpoint/configuration', () => {
    const dependents: string[] = [];
    const importers: string[] = [];
    for (const dir of members()) {
      const manifest = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8')) as Manifest;
      const all = {
        ...manifest.dependencies,
        ...manifest.devDependencies,
        ...manifest.peerDependencies,
        ...manifest.optionalDependencies,
      };
      if (packageId in all) {
        dependents.push(relative(repo, dir));
      }
      const src = join(dir, 'src');
      let files: string[] = [];
      try {
        files = sources(src);
      } catch {
        continue;
      }
      for (const file of files) {
        if (readFileSync(file, 'utf8').includes(`'${packageId}`)) {
          importers.push(relative(repo, dir));
          break;
        }
      }
    }
    expect(dependents).toEqual(['src/ui/apps/desktop-ui']);
    expect(importers).toEqual(['src/ui/apps/desktop-ui']);
  });
});
