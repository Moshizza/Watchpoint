import { defineConfig, type ReporterDescription } from '@playwright/test';

/** CI checks with this report that its shards together ran every test (tools/ci/shards.py). */
const resultFile = process.env['PLAYWRIGHT_RESULT_FILE'];
const jsonReport: ReporterDescription[] = resultFile ? [['json', { outputFile: resultFile }]] : [];

/**
 * UI ↔ API contract tests (Architecture/tests/integration-matrix.md §2.12 and X-DSK-API-C-002). The node, the
 * compose stack, the simulator package and wpsim come from the e2e harness (tests/e2e/harness): one node on fixed
 * ports, so the tests run one at a time. The packages under test run in Node; X-UIO-ALM-C-001 opens the desktop UI
 * bundle the node serves in Chromium.
 */
export default defineConfig({
  testDir: '.',
  testMatch: /\.contract\.ts$/,
  globalSetup: './global-setup.ts',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 5 * 60_000,
  expect: { timeout: 15_000 },
  outputDir: './reports/test-results',
  reporter: [['list'], ['../../e2e/harness/failure-reporter.ts'], ...jsonReport],
});
