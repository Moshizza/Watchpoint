import { resolve } from 'node:path';
import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { defineConfig, loadEnv } from 'electron-vite';

const here = import.meta.dirname;

// Build of the shell (spec DSK §3, §8): main (ESM), preload (CommonJS: sandboxed preloads cannot load
// ES modules), and the local pages served from app://local. Dependencies of main stay external and are
// packaged by electron-builder; the preload and pages are fully bundled.
export default defineConfig(({ mode }) => {
  if (mode === 'development') {
    // WATCHPOINT_DEV_URL from .env / .env.development (development builds only, spec DSK §8).
    Object.assign(process.env, loadEnv(mode, here, 'WATCHPOINT_'));
  }
  return {
    main: {
      build: {
        externalizeDeps: true,
        rollupOptions: { input: { main: resolve(here, 'src/main/main.ts') } },
      },
    },
    preload: {
      build: {
        externalizeDeps: false,
        rollupOptions: {
          input: { preload: resolve(here, 'src/preload/preload.ts') },
          output: { format: 'cjs', entryFileNames: '[name].cjs' },
        },
      },
    },
    renderer: {
      // The development server listens on this machine only: never set `host` to another address.
      server: { host: 'localhost' },
      root: resolve(here, 'src/local'),
      base: './',
      plugins: [react(), tailwindcss()],
      build: {
        minify: true,
        rollupOptions: {
          input: Object.fromEntries(
            ['profiles', 'trust', 'offline', 'about', 'kiosk-exit'].map((page) => [
              page,
              resolve(here, `src/local/${page}.html`),
            ]),
          ),
        },
      },
    },
  };
});
