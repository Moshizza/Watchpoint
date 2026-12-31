import { defineConfig } from '@playwright/test';

/**
 * The shared parts in a real browser: pictures of every skin and theme, and once for all pages what a page then need not test again
 * (keyboard, focus ring, names, right to left, 200 % zoom). New pictures: `pnpm --filter @watchpoint/showcase pictures --update-snapshots`,
 * on Linux; look at each before you commit it.
 */
export default defineConfig({
  testDir: 'tests',
  testMatch: /\.pictures\.ts$/,
  snapshotPathTemplate: '{testDir}/pictures/{arg}{ext}',
  outputDir: './out',
  fullyParallel: true,
  forbidOnly: true,
  retries: 0,
  reporter: [['list']],
  expect: { toHaveScreenshot: { maxDiffPixelRatio: 0.001 } },
  use: {
    baseURL: 'http://localhost:5176',
    viewport: { width: 1280, height: 720 },
    locale: 'en-GB',
    timezoneId: 'UTC',
    launchOptions: {
      // The same letters and colours on every machine, whatever its own settings for fonts and screens are.
      args: ['--font-render-hinting=none', '--disable-lcd-text', '--force-color-profile=srgb'],
      // The environment may have a browser of its own.
      ...(process.env['UI_CONTRACT_CHROMIUM'] ? { executablePath: process.env['UI_CONTRACT_CHROMIUM'] } : {}),
    },
  },
  webServer: {
    command: 'pnpm exec vite build --logLevel warn && pnpm exec vite preview',
    url: 'http://localhost:5176',
    reuseExistingServer: false,
  },
});
