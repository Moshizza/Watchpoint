import type { Plugin } from 'vite';

/**
 * What the web client must not contain (spec WEB §2): the configuration side, its script editor and reader of PDFs, the desktop shell. The
 * lint rule for apps/web names the same packages; this looks at what really got in, whoever imported it.
 */
const forbidden = /\/packages\/configuration\/|\/apps\/desktop(?:-ui)?\/|\/(?:monaco-editor|pdfjs-dist)\//;

export function forbiddenModules(moduleIds: readonly string[]): string[] {
  return moduleIds.filter((id) => forbidden.test(id.replaceAll('\\', '/')));
}

/** Fails the build when a module that is not for the web client is in the bundle. */
export const operationOnly: Plugin = {
  name: 'watchpoint:operation-only',
  generateBundle(_options, bundle) {
    const found = forbiddenModules(
      Object.values(bundle).flatMap((file) => (file.type === 'chunk' ? file.moduleIds : [])),
    );
    if (found.length > 0) {
      this.error(`not for the web client: ${found.slice(0, 5).join(', ')}`);
    }
  },
};
