import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';

/** Listens on this machine only. */
const address = { host: 'localhost', port: 5176, strictPort: true };

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: address,
  preview: address,
  build: { outDir: 'dist', emptyOutDir: true, chunkSizeWarningLimit: 2500 },
});
