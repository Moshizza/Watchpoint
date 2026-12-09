import { defineProject } from 'vitest/config';

// Main-process modules run in Node with Electron APIs injected as fakes; local pages use happy-dom per file.
export default defineProject({
  test: {
    environment: 'node',
    include: ['src/**/*.test.ts', 'src/**/*.test.tsx'],
  },
});
