import { fileURLToPath } from 'node:url';
import type { Plugin } from 'vite';

/**
 * `@watchpoint/i18n` brings the texts of the whole product. The portal is public and has its own, so its files take the place of the
 * product's; the build fails when one of those gets in all the same.
 */
export const portalTexts: Plugin = {
  name: 'portal:texts',
  enforce: 'pre',
  resolveId(source, importer) {
    const file = /locales\/((?:en|fr|ar)\/(?:app|errors)\.json)$/.exec(source)?.[1];
    return file !== undefined && importer?.replaceAll('\\', '/').includes('/src/ui/packages/i18n/')
      ? fileURLToPath(new URL(`./locales/${file}`, import.meta.url))
      : null;
  },
  generateBundle(_options, bundle) {
    const product = Object.values(bundle)
      .flatMap((file) => (file.type === 'chunk' ? file.moduleIds : []))
      .filter((id) => /\/i18n\/locales\/.*\/(app|errors)\.json/.test(id.replaceAll('\\', '/')));
    if (product.length > 0) {
      this.error(`texts of the product are in the portal's pages: ${product.join(', ')}`);
    }
  },
};
