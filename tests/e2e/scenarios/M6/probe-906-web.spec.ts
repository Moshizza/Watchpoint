import { test, type Page } from '@playwright/test';
import { launchWebBrowser, operatorLogin, operatorPassword, grantOperator, ApiDriver, adminLogin, adminPassword, signInOnWeb, startNode } from '../../harness/index.ts';

void [grantOperator, ApiDriver, adminLogin, adminPassword];

test('probe', async () => {
  test.setTimeout(22 * 60_000);
  const nodes = Number(process.env['NODES'] ?? 1);
  let bad = 0;
  let n = 0;
  let late = 0;
  for (let k = 0; k < nodes && bad < 6; k++) {
  const node = await startNode({ seed: 'm2-site.json' });
  const browser = await launchWebBrowser();
  const rounds = Number(process.env['ROUNDS'] ?? 40);
  for (let round = 0; round < rounds; round++) {
    const context = await browser.newContext({ locale: 'en-US', ignoreHTTPSErrors: true });
    const t0 = Date.now();
    const lines: string[] = [];
    const log = (who: string, text: string) => lines.push(`${String(Date.now() - t0).padStart(6)} ${who} ${text}`);
    await context.addInitScript(() => {
      const csrf = () => (/__Host-wp_csrf=(.{5})/.exec(document.cookie) ?? [])[1] ?? '-';
      const say = (text: string) => console.log(`#P ${Date.now()} ${text}`);
      say(`start csrf=${csrf()} locks=${'locks' in navigator}`);
      const was = window.fetch;
      window.fetch = async (input: RequestInfo | URL, init?: RequestInit) => {
        const r = input instanceof Request ? input : new Request(input, init);
        if (!r.url.includes('/api/')) return was(input, init);
        const path = new URL(r.url).pathname;
        say(`-> ${path} csrf=${(r.headers.get('X-Watchpoint-Csrf') ?? '').slice(0, 5)}`);
        try {
          const a = await was(input, init);
          const code = a.ok ? '' : await a.clone().text();
          say(`<- ${path} ${a.status} ${code} cookie=${csrf()}`);
          return a;
        } catch (e) {
          say(`xx ${path} ${String(e)} cookie=${csrf()}`);
          throw e;
        }
      };
      if (navigator.locks) {
        const ask = navigator.locks.request.bind(navigator.locks) as (...a: unknown[]) => Promise<unknown>;
        (navigator.locks as unknown as { request: unknown }).request = (name: string, o: unknown, run: (l: unknown) => Promise<unknown>) => {
          say(`lock? ${name}`);
          return ask(name, o, async (l: unknown) => {
            say(`lock+ ${name} csrf=${csrf()}`);
            try {
              return await run(l);
            } finally {
              say(`lock- ${name} csrf=${csrf()}`);
            }
          });
        };
      }
    });
    const names = new Map<Page, string>();
    const watch = (p: Page, name: string) => {
      names.set(p, name);
      p.on('console', (m) => m.text().includes('#P') && log(name, `${m.type()} ${m.text().slice(0, 200).replace(/^#P (\d+)/, (_, x: string) => `@${Number(x) - t0}`)}`));
      p.on('pageerror', (e) => log(name, `pageerror ${String(e)}`));
      p.on('requestfailed', (r) => log(name, `failed ${r.url()} ${r.failure()?.errorText}`));
      p.on('framenavigated', (f) => log(name, `nav ${f.url()}`));
      p.on('crash', () => log(name, 'CRASH'));
      p.on('response', async (r) => {
        if (r.url().includes('/auth/refresh')) {
          if (r.status() === 403) late++;
          const set = (await r.headersArray().catch(() => [])).filter((h) => h.name.toLowerCase() === 'set-cookie').map((h) => (/wp_csrf=(.{0,5})/.exec(h.value) ?? [])[1] ?? '').join('');
          log(name, `net ${r.status()} set=${set}`);
        }
      });
    };
    const page = await context.newPage();
    watch(page, 'P');
    await page.goto(node.webUrl);
    await signInOnWeb(page, operatorLogin, operatorPassword);
    await page.locator('[data-status="connected"]').waitFor();
    for (let again = 0; again < 15 && bad < 6; again++) {
    lines.length = 0;
    const from = Date.now();
    const tabs = await Promise.all([1, 2, 3].map(() => context.newPage()));
    tabs.forEach((t, i) => watch(t, `T${i}`));
    log('=', 'all load');
    await Promise.all([page.reload(), ...tabs.map((t) => t.goto(`${node.webUrl}/app/web/alarms`))]);
    let failed = false;
    for (const t of [page, ...tabs]) {
      try {
        await t.getByRole('button', { name: 'User menu' }).waitFor({ timeout: 15_000 });
        log(names.get(t)!, 'MENU');
      } catch {
        failed = true;
        log(names.get(t)!, `NO MENU at ${t.url()} body=${JSON.stringify((await t.evaluate(() => document.body.innerText).catch((e) => String(e))).slice(0, 400))} root=${await t.evaluate(() => document.getElementById('root')?.childElementCount ?? -1).catch(() => -2)}`);
      }
    }
    const took = Date.now() - from;
    n++;
    console.log(`ROUND ${n} ${failed ? 'BAD' : 'ok'} ${took}`);
    if (failed || n === 1) {
      console.log(lines.map((l) => `  R${n} ${l}`).join('\n'));
    }
    if (failed) bad++;
    await Promise.all(tabs.map((t) => t.close()));
    if (failed) break;
    }
    await context.close();
  }
  console.log(`BAD ${bad} of ${n}, renewals with an old value ${late}`);
  console.log((await node.unexpectedErrors()).join('\n'));
  await browser.close();
  await node.dispose();
  }
});
