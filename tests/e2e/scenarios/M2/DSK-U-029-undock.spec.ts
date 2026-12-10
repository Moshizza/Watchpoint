/**
 * DSK-U-029 (spec DSK §9, UIO §7): undock the alarm console into a second shell window with
 * Playwright-Electron — the panel window opens on the same node and profile, shows the console without
 * the shell's chrome, shares the session, and closing it leaves the main window alone.
 *
 * Written with T2.17 next to DSK-U-020 (scenarios/M1/E-001-desktop.spec.ts) and on the same terms: wired
 * and run by the T1.25 harness (project "desktop": shell built with `pnpm --filter @watchpoint/desktop build`,
 * Electron binary installed, seeded node started). Until then this file is part of no workspace project.
 *
 * Harness contract assumed here (as in E-001): `startNode({ seed })` returns `{ url, stop }`;
 * `adminPassword` is the seed's admin password.
 */
import { mkdtemp, readFile, rm } from "node:fs/promises";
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
  userData = await mkdtemp(join(tmpdir(), "wp-desktop-"));
  app = await electron.launch({
    args: [desktop, `--user-data-dir=${userData}`, "--new-instance"],
    env: { ...process.env, LANG: "en_US.UTF-8", WATCHPOINT_DEV_URL: "" },
  });
});

test.afterEach(async () => {
  await app.close();
  await rm(userData, { recursive: true, force: true });
  await node.stop();
});

async function connectAndSignIn(page: Page) {
  await page.getByLabel("Node address").fill(node.url);
  await page.getByRole("button", { name: "Add" }).click();
  await expect(page.getByRole("heading", { name: "Sign in" })).toBeVisible();
  await page.getByLabel("Login").fill("admin");
  await page.getByLabel("Password", { exact: true }).fill(adminPassword);
  await page.getByRole("button", { name: "Sign in" }).click();
  await expect(page.getByRole("tree")).toBeVisible();
}

const windowCount = () =>
  app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().length);

test("DSK-U-029 undock the alarm console into a second window", async () => {
  const main = await app.firstWindow();
  await connectAndSignIn(main);
  await expect(main.getByTestId("alarm-console")).toBeVisible();

  const opened = app.waitForEvent("window");
  await main.getByTestId("alarm-undock").click();
  const panel = await opened;

  // Same node and profile, panel kind, console route in the fragment (DSK §9).
  await expect(panel).toHaveURL(
    new RegExp(
      `^${node.url}/app/desktop/\\?profile=[0-9a-f-]+&window=panel#/alarms$`,
    ),
  );
  // The session is shared through the vault: no sign-in page; the console alone, no shell chrome.
  await expect(panel.getByTestId("panel-frame")).toBeVisible();
  await expect(panel.getByTestId("alarm-console")).toBeVisible();
  await expect(panel.getByRole("tree")).toHaveCount(0);
  await expect(panel.getByTestId("alarm-undock")).toHaveCount(0);
  expect(await windowCount()).toBe(2);

  // The layout is saved per profile and user, so the panel comes back at the next start.
  await expect
    .poll(async () =>
      JSON.parse(await readFile(join(userData, "windows.json"), "utf8")),
    )
    .toMatchObject({
      version: 1,
      layouts: expect.any(Object) as unknown,
    });

  // Closing the panel leaves the main window open and signed in.
  await panel.close();
  await expect.poll(windowCount).toBe(1);
  await expect(main.getByRole("tree")).toBeVisible();
});
