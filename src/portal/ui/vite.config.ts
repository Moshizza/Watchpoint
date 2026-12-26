import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vite';
import { portalTexts } from './portalTexts.ts';
import { separatePages } from './separatePages.ts';

const page = (name: string) => fileURLToPath(new URL(name, import.meta.url));

// Two pages, each with its own code (spec LPT §9.1). `build.sh` puts the result into the portal's image.
export default defineConfig({
  plugins: [portalTexts, react(), tailwindcss(), separatePages],
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    sourcemap: false,
    // Nothing inside the page or as data: the content policy allows files of the portal only.
    assetsInlineLimit: 0,
    rolldownOptions: { input: { index: page('index.html'), staff: page('staff.html') } },
  },
});
