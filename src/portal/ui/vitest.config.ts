import { defineConfig } from 'vitest/config';
import { portalTexts } from './portalTexts.ts';

export default defineConfig({
  plugins: [portalTexts],
  test: { name: 'portal-ui', environment: 'happy-dom', include: ['src/**/*.test.{ts,tsx}'] },
});
