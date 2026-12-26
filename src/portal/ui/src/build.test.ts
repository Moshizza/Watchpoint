// @vitest-environment node
import { mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { build, type Plugin } from 'vite';
import { afterAll, describe, expect, it } from 'vitest';

const root = `${import.meta.dirname}/../`;
const out = mkdtempSync(join(tmpdir(), 'portal-ui-'));
afterAll(() => rmSync(out, { recursive: true }));

// As `vite build` does; Vitest sets it to `test`.
process.env['NODE_ENV'] = 'production';
const run = (...plugins: Plugin[]) =>
  build({ root, configFile: join(root, 'vite.config.ts'), logLevel: 'silent', plugins, build: { outDir: out } });

/** Puts an import into a file, as a person would by mistake. */
const add = (file: string, line: string): Plugin => ({
  name: 'test:add',
  enforce: 'pre',
  transform: (code, id) => (id.endsWith(file) ? `${line}\n${code}` : null),
});

describe('the build', () => {
  it('LPT-U-115 has two pages of files only: no program or style inside a page', async () => {
    await run();
    for (const page of ['index.html', 'staff.html']) {
      const html = readFileSync(join(out, page), 'utf8');
      expect(html).toMatch(/<script type="module" crossorigin src="\/assets\/[\w.-]+\.js"><\/script>/);
      expect(html).not.toMatch(/<style|\sstyle=|\son\w+=|<script(?![^>]*\ssrc=)|data:|https?:/);
    }
    const programs = readdirSync(join(out, 'assets')).filter((file) => file.endsWith('.js'));
    expect(programs.length).toBeGreaterThanOrEqual(3);
  }, 60_000);

  it('LPT-U-115 fails when a customer would load the code of the staff, or a page the texts of the product', async () => {
    await expect(run(add('src/customers/CustomerPages.tsx', "import '../staff/main.tsx';"))).rejects.toThrow(
      /the page index loads .*staff\/main/,
    );
    await expect(
      run(
        add(
          'src/shared/NotFound.tsx',
          "import product from '../../../../ui/packages/i18n/locales/en/app.json'; console.log(product);",
        ),
      ),
    ).rejects.toThrow(/texts of the product/);
  }, 60_000);
});
