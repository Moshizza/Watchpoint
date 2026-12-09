/**
 * DSK-U-020 (part of E-001, Architecture/tests/e2e-scenarios.md): the desktop shell end to end with
 * Playwright-Electron — add a profile, trust prompt, sign in, explorer visible.
 *
 * Written with T1.24; wired and run by the T1.25 harness (playwright.config.ts project "desktop", which
 * builds the shell with `pnpm --filter @watchpoint/desktop build`, downloads the Electron binary once
 * with `node node_modules/electron/install.js`, and starts the seeded node). Until then this file is not
 * part of any workspace project, so it is neither type-checked nor run.
 *
 * Harness contract assumed here (T1.25 may rename): `startNode({ seed })` returns `{ url, stop }`;
 * `adminPassword` is the seed's admin password.
 */
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  _electron as electron,
  expect,
  test,
  type ElectronApplication,
  type Page,
} from "@playwright/test";
import {
  adminPassword,
  startNode,
  type RunningNode,
} from "../../harness/index.ts";

const desktop = join(import.meta.dirname, "../../../../src/ui/apps/desktop");

let node: RunningNode;
let userData: string;
let app: ElectronApplication;

test.beforeEach(async () => {
  node = await startNode({ seed: "m1-basic.json" });
  // Empty profile store, vault and logs for every run (E-001 step 2).
  userData = await mkdtemp(join(tmpdir(), "wp-desktop-"));
  app = await electron.launch({
    args: [desktop, `--user-data-dir=${userData}`, "--new-instance"],
    // Unpackaged: development build, so http://localhost is allowed (DSK §8); English texts for selectors.
    env: { ...process.env, LANG: "en_US.UTF-8", WATCHPOINT_DEV_URL: "" },
  });
});

test.afterEach(async () => {
  await app.close();
  await rm(userData, { recursive: true, force: true });
  await node.stop();
});

async function signIn(page: Page) {
  await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await expect(page.getByTestId("site-name")).toHaveText(/E2E Site/);
  await page.getByLabel("Login").fill("admin");
  await page.getByLabel("Password", { exact: true }).fill(adminPassword);
  await page.getByRole("button", { name: "Sign in" }).click();
}

test("DSK-U-020 add a site, sign in, explorer visible (Development, no TLS)", async () => {
  const page = await app.firstWindow();
  await expect(page).toHaveURL("app://local/profiles.html");
  await expect(page.getByText("No site yet.")).toBeVisible();

  await page.getByLabel("Node address").fill(node.url);
  await page.getByRole("button", { name: "Add" }).click();

  // The node UI is loaded from the node itself; the window title carries the development flag.
  await expect(page).toHaveURL(
    new RegExp(`^${node.url}/app/desktop/\\?profile=`),
  );
  await expect
    .poll(() =>
      app.evaluate(({ BrowserWindow }) =>
        BrowserWindow.getAllWindows()[0]?.getTitle(),
      ),
    )
    .toContain("DEVELOPMENT");
  await signIn(page);
  await expect(page.getByRole("tree")).toBeVisible();
  await expect(page.getByRole("treeitem", { name: /HQ/ })).toBeVisible();

  // The page got the node bridge only; the shell API stays on app://local pages.
  expect(
    await page.evaluate(
      () => typeof (window as { watchpointShell?: unknown }).watchpointShell,
    ),
  ).toBe("undefined");
  expect(
    await page.evaluate(
      () =>
        typeof (window as { watchpointDesktop?: unknown }).watchpointDesktop,
    ),
  ).toBe("object");
});

test("DSK-U-020 trust prompt for a site CA, then sign in", async () => {
  // Needs a node on HTTPS with its own site CA and `GET /api/v1/system/ca` (SEC §7), not implemented yet:
  // enable once the harness can start such a node (tracked in DSK §4.1).
  test.fixme(true, "node /system/ca (SEC §7) not implemented yet");
  const page = await app.firstWindow();
  await page.getByLabel("Node address").fill(node.url);
  await page.getByRole("button", { name: "Add" }).click();
  await expect(page).toHaveURL("app://local/trust.html");
  await expect(page.getByTestId("fingerprint")).toHaveText(
    /^([0-9A-F]{4} ){15}[0-9A-F]{4}$/,
  );
  await page
    .getByRole("button", { name: "The fingerprints match: trust" })
    .click();
  await signIn(page);
  await expect(page.getByRole("tree")).toBeVisible();
});
