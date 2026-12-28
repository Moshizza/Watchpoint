import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';
import { operationOnly } from './operationOnly.ts';

// The web client, served by the node at /app/web/ (spec WEB §3). In development Vite serves it and proxies /api, /hub and /video
// to the node, so the page, the API and the hub share one origin.
const node = process.env['WATCHPOINT_NODE_URL'] ?? 'http://localhost:5080';

export default defineConfig({
  base: '/app/web/',
  plugins: [react(), tailwindcss(), operationOnly],
  server: {
    // Listen on this machine only: never set `host` to another address and never pass `--host`.
    host: 'localhost',
    port: 5174,
    strictPort: true,
    proxy: {
      '/api': { target: node, changeOrigin: false },
      '/hub': { target: node, changeOrigin: false, ws: true },
      '/video': { target: node, changeOrigin: false, ws: true },
    },
  },
  // One chunk (about 590 kB compressed, kept by the browser until the next version).
  build: { outDir: 'dist', emptyOutDir: true, sourcemap: false, chunkSizeWarningLimit: 2500 },
});
