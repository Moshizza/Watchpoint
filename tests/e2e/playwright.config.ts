import { defineConfig, type ReporterDescription } from '@playwright/test';

/** CI checks with this report that its shards together ran every test (tools/ci/shards.py). */
const resultFile = process.env['PLAYWRIGHT_RESULT_FILE'];
const jsonReport: ReporterDescription[] = resultFile ? [['json', { outputFile: resultFile }]] : [];

/**
 * End-to-end scenarios (Architecture/tests/e2e-scenarios.md §1). One node, fixed ports: scenarios run one at a
 * time. Projects: "desktop" (Electron shell, on Xvfb in CI), "web" (Chromium), "api" (API-level only).
 */
export default defineConfig({
  testDir: './scenarios',
  globalSetup: './harness/global-setup.ts',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 5 * 60_000,
  expect: { timeout: 15_000 },
  outputDir: './reports/test-results',
  reporter: [
    ['list'],
    ['html', { outputFolder: './reports/html', open: 'never' }],
    ['./harness/failure-reporter.ts'],
    ...jsonReport,
  ],
  use: { trace: 'retain-on-failure', screenshot: 'only-on-failure' },
  projects: [
    { name: 'desktop', testMatch: /-desktop\.spec\.ts$/ },
    { name: 'web', testMatch: /-web\.spec\.ts$/ },
    { name: 'api', testMatch: /-api\.spec\.ts$/ },
  ],
});
