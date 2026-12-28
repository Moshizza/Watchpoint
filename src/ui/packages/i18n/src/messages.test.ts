import { readdirSync, readFileSync } from 'node:fs';
import { basename, dirname, join, relative } from 'node:path';
import { IntlMessageFormat } from 'intl-messageformat';
import { describe, expect, it } from 'vitest';

const root = join(import.meta.dirname, '../../../../..');

/** The language files of the apps, the device types, the integrations and the licensing portal. */
function languageFiles(): string[] {
  const jsonIn = (folder: string) =>
    readdirSync(join(root, folder), { recursive: true, encoding: 'utf8' })
      .filter((file) => /(^|[\\/])(en|fr|ar)([\\/][^\\/]+)?\.json$/.test(file))
      .map((file) => join(root, folder, file));
  const integrations = readdirSync(join(root, 'src/integrations'), { withFileTypes: true })
    .filter((entry) => entry.isDirectory())
    .map((entry) => `src/integrations/${entry.name}`)
    .filter((folder) => readdirSync(join(root, folder)).includes('i18n'))
    .map((folder) => `${folder}/i18n`);
  return ['src/ui/packages/i18n/locales', 'src/portal/ui/locales', 'types/i18n', ...integrations].flatMap(jsonIn);
}

function* textsOf(value: unknown, path = ''): Generator<[string, string]> {
  if (typeof value === 'string') {
    yield [path, value];
  } else if (typeof value === 'object' && value !== null) {
    for (const [key, member] of Object.entries(value)) {
      yield* textsOf(member, path === '' ? key : `${path}.${key}`);
    }
  }
}

describe('language files', () => {
  it('UIC-U-086 every text of every language file is a message that can be shown', () => {
    const files = languageFiles();
    // At least the three of the apps in three languages, and those of the types.
    expect(files.length).toBeGreaterThanOrEqual(12);
    const broken = files.flatMap((file) => {
      const name = basename(file, '.json');
      const culture = /^(en|fr|ar)$/.test(name) ? name : basename(dirname(file));
      return [...textsOf(JSON.parse(readFileSync(file, 'utf8')))].flatMap(([key, text]) => {
        try {
          new IntlMessageFormat(text, culture);
          return [];
        } catch (error) {
          return [`${relative(root, file)} ${key}: ${String(error)}`];
        }
      });
    });
    expect(broken).toEqual([]);
  });
});
