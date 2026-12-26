import { defineConfig } from '@playwright/test';

const port = process.env['PORTAL_BROWSER_PORT'];
/** A Chromium that is there already; else the one of `playwright install`. */
const browser = process.env['PORTAL_BROWSER'];
const address = process.env['PORTAL_ADDRESS'] ?? 'https://licensing.example.com';

/** LPT-I-011: started by tests/portal/…/Stack/StackTests.cs, which runs the containers and gives the addresses. */
export default defineConfig({
  testDir: '.',
  testMatch: '*.browser.ts',
  outputDir: '../dist/browser',
  workers: 1,
  retries: 0,
  forbidOnly: true,
  timeout: 60_000,
  reporter: 'list',
  use: {
    baseURL: address,
    ignoreHTTPSErrors: true, // the test's own certificate
    trace: 'off',
    launchOptions: {
      ...(browser === undefined ? {} : { executablePath: browser }),
      args: ['--no-proxy-server', `--host-resolver-rules=MAP ${new URL(address).host}:443 127.0.0.1:${port ?? '443'}`],
    },
  },
});
