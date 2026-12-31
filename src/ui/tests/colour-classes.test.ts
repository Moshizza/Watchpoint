import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import preset from '../tailwind/preset.ts';
import { skinNames, themeNames, themeOf } from '../packages/ui/src/tokens.ts';
import { workspaceRoot } from './workspace-paths.ts';

/** `text-wp-accent`, `ring-wp-state-alarm`…, with an optional opacity (`/15`) which is not part of the name. */
const colourClass =
  /(?<![\w-])(?:text|bg|border(?:-[trblxyse])?|ring|outline|fill|stroke|accent|caret|decoration|divide|from|via|to|shadow|placeholder)-wp-([a-z0-9-]+)/g;
const cssVariable = /var\(\s*(--wp-[a-z0-9-]+)|'(--wp-[a-z0-9-]+)'/g;

function sources(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) {
      return ['node_modules', 'dist', 'out', 'fixtures'].includes(entry.name) ? [] : sources(path);
    }
    return /\.(ts|tsx|css)$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name) ? [path] : [];
  });
}

function colourNames(colours: object, prefix = ''): string[] {
  return Object.entries(colours).flatMap(([name, value]) => {
    const full = name === 'DEFAULT' ? prefix.slice(0, -1) : `${prefix}${name}`;
    return typeof value === 'string' ? [full] : colourNames(value as object, `${full}-`);
  });
}

describe('colour classes', () => {
  const files = ['packages', 'apps'].flatMap((folder) => sources(join(workspaceRoot, folder)));
  const contents = files.map((file) => readFileSync(file, 'utf8')).join('\n');

  it('UIC-U-072 every wp colour class in the workspace is a colour of the preset', () => {
    const known = new Set(colourNames(preset.theme.extend.colors.wp));
    const used = [...contents.matchAll(colourClass)].map((match) => String(match[1]));

    expect(used.length).toBeGreaterThan(0);
    expect([...new Set(used.filter((name) => !known.has(name)))]).toEqual([]);
  });

  it('UIC-U-072 every wp variable that is read or mapped is defined by each theme of each skin', () => {
    const mapped = JSON.stringify(preset.theme.extend.colors.wp);
    const used = [...`${contents}\n${mapped}`.matchAll(cssVariable)].map((match) => String(match[1] ?? match[2]));

    for (const theme of skinNames.flatMap((skin) => themeNames.map((name) => themeOf(name, skin)))) {
      expect([...new Set(used.filter((name) => !(name in theme)))]).toEqual([]);
    }
  });
});
