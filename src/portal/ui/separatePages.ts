import type { Plugin, Rolldown } from 'vite';

/** Fails the build when a file that the page of customers and partners loads has code of the staff's page, and the other way round. */
export const separatePages: Plugin = {
  name: 'portal:separate-pages',
  generateBundle(_options, bundle) {
    for (const [page, other] of [
      ['index', '/src/staff/'],
      ['staff', '/src/customers/'],
    ] as const) {
      const entry = Object.values(bundle).find((file) => file.type === 'chunk' && file.isEntry && file.name === page);
      if (entry === undefined) {
        this.error(`the page ${page} is missing`);
      }
      const strangers = [...reachable(bundle, entry.fileName)]
        .flatMap((name) => (bundle[name]?.type === 'chunk' ? bundle[name].moduleIds : []))
        .filter((id) => id.replaceAll('\\', '/').includes(other));
      if (strangers.length > 0) {
        this.error(`the page ${page} loads ${strangers.join(', ')}`);
      }
    }
  },
};

function reachable(bundle: Rolldown.OutputBundle, file: string, seen = new Set<string>()): Set<string> {
  const chunk = bundle[file];
  if (!seen.has(file) && chunk?.type === 'chunk') {
    seen.add(file);
    for (const next of [...chunk.imports, ...chunk.dynamicImports]) {
      reachable(bundle, next, seen);
    }
  }
  return seen;
}
