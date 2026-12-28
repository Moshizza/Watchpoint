import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { readdirSync, readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { defineConfig, type Plugin } from 'vite';

// The desktop UI bundle, served by the node at /app/desktop/ (spec DSK §5). In development Vite serves
// it and proxies /api, /hub and /video to the node, so the page, the API and the hub share one origin (DSK §8):
// point the shell at the Vite server with WATCHPOINT_DEV_URL=http://localhost:5173.
const node = process.env['WATCHPOINT_NODE_URL'] ?? 'http://localhost:5080';

// monaco-editor ships its own copy of DOMPurify, which a version forced in pnpm-workspace.yaml does not reach
// and `pnpm audit` cannot see. This plugin puts the npm package in its place, in the build and in the
// development server's pre-bundle, and fails the build when the copy gets in all the same (monaco moved or
// renamed it). Remove it when monaco's copy is 3.5.0 or later.
const monacoDompurify: Plugin = {
  name: 'watchpoint:monaco-dompurify',
  enforce: 'pre',
  resolveId(source, importer) {
    return source === './dompurify/dompurify.js' && importer?.includes('monaco-editor')
      ? this.resolve('dompurify', importer, { skipSelf: true })
      : null;
  },
  generateBundle(_options, bundle) {
    const copies = Object.values(bundle)
      .flatMap((file) => (file.type === 'chunk' ? file.moduleIds : []))
      .filter((id) => /monaco-editor\/esm\/.*dompurify/.test(id.replaceAll('\\', '/')));
    if (copies.length > 0) {
      this.error(`monaco-editor's own DOMPurify is in the bundle: ${copies.join(', ')}`);
    }
  },
};

// What the reader of PDFs (pdfjs-dist) fetches by name when a file needs it: fonts, Asian encodings and the image decoders
// in JavaScript. Not its WebAssembly, which our content policy refuses, not its engine for scripts in a PDF,
// and not the Liberation fonts, which are under the GPL: the reader takes Arial of the system.
const pdf = createRequire(join(import.meta.dirname, '../../packages/configuration/package.json'));
const pdfRoot = dirname(pdf.resolve('pdfjs-dist/package.json'));
const pdfFolder = `assets/pdfjs-${(pdf('pdfjs-dist/package.json') as { version: string }).version}`;
const pdfFiles = ['cmaps', 'standard_fonts', 'wasm'].flatMap((folder) =>
  readdirSync(join(pdfRoot, folder))
    .filter((name) => (folder === 'wasm' ? name.endsWith('_nowasm_fallback.js') : !/liberation/i.test(name)))
    .map((name) => `${folder}/${name}`),
);
const pdfData: Plugin = {
  name: 'watchpoint:pdf-data',
  configureServer(server) {
    server.middlewares.use((request, response, next) => {
      const name = pdfFiles.find((file) => request.url === `/app/desktop/${pdfFolder}/${file}`);
      if (name === undefined) {
        next();
        return;
      }
      response.setHeader('content-type', name.endsWith('.js') ? 'text/javascript' : 'application/octet-stream');
      response.end(readFileSync(join(pdfRoot, name)));
    });
  },
  generateBundle() {
    for (const name of pdfFiles) {
      this.emitFile({ type: 'asset', fileName: `${pdfFolder}/${name}`, source: readFileSync(join(pdfRoot, name)) });
    }
  },
};

export default defineConfig({
  base: '/app/desktop/',
  plugins: [react(), tailwindcss(), monacoDompurify, pdfData],
  optimizeDeps: { rolldownOptions: { plugins: [monacoDompurify] } },
  server: {
    // Listen on this machine only. Never set `host` to another address and never pass `--host`: the
    // development server serves the sources and is not made to face a network.
    host: 'localhost',
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': { target: node, changeOrigin: false },
      '/hub': { target: node, changeOrigin: false, ws: true },
      '/video': { target: node, changeOrigin: false, ws: true },
    },
  },
  // One chunk for now (~250 kB gzip, loaded from the local node); route code-splitting comes with the screens.
  build: { outDir: 'dist', emptyOutDir: true, sourcemap: false, chunkSizeWarningLimit: 1200 },
});
