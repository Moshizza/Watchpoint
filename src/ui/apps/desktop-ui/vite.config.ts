import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';

// The desktop UI bundle, served by the node at /app/desktop/ (spec DSK §5). In development Vite serves
// it and proxies /api and /hub to the node, so the page, the API and the hub share one origin (DSK §8):
// point the shell at the Vite server with WATCHPOINT_DEV_URL=http://localhost:5173.
const node = process.env['WATCHPOINT_NODE_URL'] ?? 'http://localhost:5080';

export default defineConfig({
  base: '/app/desktop/',
  plugins: [react(), tailwindcss()],
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': { target: node, changeOrigin: false },
      '/hub': { target: node, changeOrigin: false, ws: true },
    },
  },
  // One chunk for now (~250 kB gzip, loaded from the local node); route code-splitting comes with the screens.
  build: { outDir: 'dist', emptyOutDir: true, sourcemap: false, chunkSizeWarningLimit: 1200 },
});
