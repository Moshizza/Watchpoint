import { type BrowserContext, expect, type Page, test } from '@playwright/test';
import axe from 'axe-core';
import { createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';

const value = (name: string) => {
  const found = process.env[name];
  if (found === undefined) {
    throw new Error(`${name} is missing.`);
  }
  return found;
};

/** What a page did that it must not: broken rules of the content policy, errors, and files of the other page. */
async function watch(context: BrowserContext): Promise<string[]> {
  const wrong: string[] = [];
  await context.exposeFunction('portalWrong', (what: string) => wrong.push(what));
  await context.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (event) => {
      void (window as unknown as { portalWrong: (what: string) => void }).portalWrong(
        `policy: ${event.effectiveDirective} ${event.blockedURI}`,
      );
    });
  });
  // The checker of accessible(); from here it does not pass through the content policy, which would stop it.
  await context.addInitScript({ content: axe.source });
  context.on('weberror', (error) => wrong.push(`error: ${error.error().message}`));
  context.on('console', (message) => {
    // A refusal of the portal is written there by the browser itself.
    if (message.type() === 'error' && !message.text().startsWith('Failed to load resource')) {
      wrong.push(`console: ${message.text()}`);
    }
  });
  return wrong;
}

/** The rules of WCAG 2.2 A and AA that a program can check. */
async function accessible(page: Page, name: string) {
  const violations = await page.evaluate(async () => {
    const { axe: checker } = window as unknown as { axe: typeof axe };
    const found = await checker.run(document, { runOnly: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'] });
    return found.violations.map((v) => `${v.id}: ${v.nodes.map((node) => node.target.join(' ')).join(', ')}`);
  });
  expect(violations, name).toEqual([]);
}

/** The code of an authenticator app (RFC 6238). */
function codeOf(secret: string, at = Date.now()): string {
  const bits = [...secret]
    .map((c) => 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0'))
    .join('');
  const key = Buffer.from((bits.match(/.{8}/g) ?? []).map((byte) => Number.parseInt(byte, 2)));
  const step = Buffer.alloc(8);
  step.writeBigUInt64BE(BigInt(Math.floor(at / 30_000)));
  const hash = createHmac('sha1', key).update(step).digest();
  const start = (hash.at(-1) ?? 0) & 15;
  return ((hash.readUInt32BE(start) & 0x7fffffff) % 1_000_000).toString().padStart(6, '0');
}

async function linkIn(mailTo: string): Promise<string> {
  const mails = `http://127.0.0.1:${value('MAIL_PORT')}/api/v1`;
  for (let i = 0; i < 100; i++) {
    const found = (await (await fetch(`${mails}/search?query=to:${mailTo}`)).json()) as { messages: { ID: string }[] };
    const first = found.messages[0];
    if (first !== undefined) {
      const mail = (await (await fetch(`${mails}/message/${first.ID}`)).json()) as { Text: string };
      const link = /https:\S+/.exec(mail.Text)?.[0];
      expect(link).toBeDefined();
      return link ?? '';
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  throw new Error('No e-mail came.');
}

test('LPT-I-011 a customer signs in, sees its sites, sends a request and invites a colleague', async ({
  browser,
  context,
  page,
}) => {
  const wrong = await watch(context);
  const files: string[] = [];
  context.on('request', (request) => files.push(new URL(request.url()).pathname));

  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await accessible(page, 'sign-in');
  await page.getByLabel('E-mail address').fill(value('PORTAL_EMAIL'));
  await page.getByLabel('Password').fill('something else entirely');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toContainText('The sign-in was refused');
  await accessible(page, 'sign-in refused');
  await page.getByLabel('Password').fill(value('PORTAL_PASSWORD'));
  await page.getByRole('button', { name: 'Sign in' }).click();

  await page.getByRole('button', { name: 'Set up the second factor' }).click();
  const secret = (await page.locator('p.font-mono').innerText()).replaceAll(' ', '');
  await accessible(page, 'second factor');
  await page.getByLabel('Code').fill(codeOf(secret));
  await page.getByRole('button', { name: 'Turn on' }).click();
  await expect(page.locator('ul li')).toHaveCount(10);
  await accessible(page, 'recovery codes');
  const recovery = await page.locator('ul li').first().innerText();
  await page.getByRole('button', { name: 'I have kept these codes' }).click();
  await expect(page.getByRole('heading', { name: 'Sites' })).toBeFocused();

  await accessible(page, 'sites');
  await page.getByRole('table').getByRole('link').click();
  await expect(page.getByText('Licence issued')).toBeVisible();
  await accessible(page, 'site');
  const download = page.waitForEvent('download');
  await page.getByRole('link', { name: 'Download version 1' }).click();
  await (await download).saveAs(`${value('PORTAL_FILES')}/licence.wplic`);

  await page.getByRole('navigation').getByRole('link', { name: 'Licence requests' }).click();
  await page.getByRole('link', { name: 'Send a request file' }).click();
  await page.getByLabel('Request file (.wprq)').setInputFiles(`${value('PORTAL_FILES')}/request.wprq`);
  await accessible(page, 'upload');
  await page.getByRole('button', { name: 'Send' }).click();
  await expect(page.getByText('The request has arrived.')).toBeVisible();
  await page.getByLabel('New comment').fill('The site has no connection.');
  await page.getByRole('button', { name: 'Send' }).click();
  await expect(page.getByRole('region', { name: 'Comments' }).getByRole('listitem')).toContainText('no connection');
  await accessible(page, 'request');

  await page.getByRole('navigation').getByRole('link', { name: 'People' }).click();
  await accessible(page, 'people');
  await page.getByRole('link', { name: 'Add a person' }).click();
  const colleague = `colleague-${Date.now()}@example.com`;
  await page.getByLabel('Name').fill('Karim');
  await page.getByLabel('E-mail address').fill(colleague);
  await page.getByLabel('Language of the e-mails').selectOption('fr');
  await page.getByLabel('User', { exact: true }).check();
  await accessible(page, 'new person');
  await page.getByRole('button', { name: 'Add and send the invitation' }).click();
  await expect(page.getByText('the invitation is on its way')).toBeVisible();
  await accessible(page, 'person');

  // An address opened directly, and the page of the staff, which is not for a customer.
  await page.goto('/account');
  await expect(page.getByRole('heading', { name: 'My account' })).toBeVisible();
  await page.getByLabel(/^Before a licence/).uncheck();
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Saved.')).toBeVisible();
  await accessible(page, 'account');
  await page.reload();
  await expect(page.getByLabel(/^Before a licence/)).not.toBeChecked();
  expect(files.filter((file) => file.includes('staff'))).toEqual([]);
  await page.goto('/staff/people');
  await expect(page.getByRole('heading', { name: 'Sites' })).toBeVisible();
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByLabel('Password')).toBeVisible();

  // A recovery code opens the account when the phone is away.
  await page.getByLabel('E-mail address').fill(value('PORTAL_EMAIL'));
  await page.getByLabel('Password').fill(value('PORTAL_PASSWORD'));
  await page.getByRole('button', { name: 'Sign in' }).click();
  await page.getByLabel('Code').fill(recovery);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Sites' })).toBeVisible();
  expect(wrong).toEqual([]);

  const other = await browser.newContext({ locale: 'fr-FR' });
  const wrongToo = await watch(other);
  const invited = await other.newPage();
  await invited.goto(await linkIn(colleague));
  await invited.getByLabel('Nouveau mot de passe').fill('quatre mots pour entrer');
  expect(invited.url()).not.toContain('token');
  await invited.getByLabel('Répéter le mot de passe').fill('quatre mots pour entrer');
  await accessible(invited, 'new password');
  await invited.getByRole('button', { name: 'Enregistrer le mot de passe' }).click();
  await expect(invited.getByRole('status')).toContainText('enregistré');
  expect(wrongToo).toEqual([]);
  await other.close();
});

/** The company's sign-in is not here, so the session of a member of the staff comes from the test. */
async function signedIn(context: BrowserContext, who: string) {
  await context.addCookies(
    value(who)
      .split('; ')
      .map((cookie) => ({
        name: cookie.slice(0, cookie.indexOf('=')),
        value: cookie.slice(cookie.indexOf('=') + 1),
        url: value('PORTAL_ADDRESS'),
        secure: true,
      })),
  );
}

test('LPT-I-011 a reviewer takes a request and approves it', async ({ context, page }) => {
  await signedIn(context, 'PORTAL_REVIEWER');
  const wrong = await watch(context);
  await page.goto('/staff');
  await expect(page.getByRole('heading', { name: 'Review' })).toBeVisible();
  const waits = page.getByRole('row').filter({ hasText: 'Waits for the browser' });
  await expect(page.getByRole('row').nth(1)).toBeVisible();
  // The oldest come first, a hundred at once, and other tests may have sent many before.
  const more = page.getByRole('button', { name: 'Show more' });
  while (!(await waits.isVisible())) {
    const shown = await page.getByRole('row').count();
    await more.click();
    await expect.poll(() => page.getByRole('row').count()).toBeGreaterThan(shown);
  }
  await accessible(page, 'queue');
  await waits.getByRole('link').click();
  await page.getByRole('button', { name: 'Take this request' }).click();
  await expect(page.getByRole('region', { name: 'Use and licence' })).toBeVisible();
  await accessible(page, 'review');
  await page.getByRole('button', { name: 'Approve' }).click();
  await expect(page.getByText('Licence issued', { exact: true })).toBeVisible();

  for (const name of ['Sites', 'Licences', 'Notices', 'Reports']) {
    await page.getByRole('navigation').getByRole('link', { name }).click();
    await expect(page.getByRole('heading', { name, exact: true })).toBeVisible();
    await expect(page.getByText('Loading')).toHaveCount(0);
    await accessible(page, name);
  }
  await page.getByRole('navigation').getByRole('link', { name: 'Licences' }).click();
  await page.getByRole('row').filter({ hasText: 'Waits for the browser' }).getByRole('link').click();
  await page.getByRole('link', { name: 'Take the licence back' }).click();
  await accessible(page, 'take back');

  // Its renewal needs nothing from the site.
  await page.goBack();
  await page.getByRole('button', { name: 'Start a renewal' }).click();
  await expect(page.getByText('Started by our team for a renewal')).toBeVisible();
  await expect(page.getByRole('region', { name: 'Use and licence' })).toBeVisible();
  await accessible(page, 'renewal');
  expect(wrong).toEqual([]);
});

test('LPT-I-011 sales adds a customer and a product, and imports an order', async ({ context, page }) => {
  await signedIn(context, 'PORTAL_SELLER');
  const wrong = await watch(context);
  const menu = page.getByRole('navigation');
  await page.goto('/staff');
  await menu.getByRole('link', { name: 'Customers and partners' }).click();
  await page.getByRole('link', { name: 'Add a customer or partner' }).click();
  await page.getByLabel('Our reference').fill('B-77');
  await page.getByRole('textbox', { name: 'Name' }).fill('Bank of the browser');
  await accessible(page, 'new customer');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('heading', { name: 'Bank of the browser' })).toBeVisible();
  await expect(page.getByText('Loading')).toHaveCount(0);
  await accessible(page, 'customer');

  await menu.getByRole('link', { name: 'Products' }).click();
  await page.getByRole('link', { name: 'Add a product' }).click();
  await page.getByLabel('Product code').fill('B/PRO 7');
  await page.getByRole('textbox', { name: 'Name' }).fill('Professional');
  await page.getByLabel('Edition').selectOption('Professional');
  await accessible(page, 'new product');
  await page.getByRole('button', { name: 'Save' }).click();
  await page.getByRole('link', { name: 'B/PRO 7' }).click();
  // The address of a product with such a code works for a new visit too.
  await page.reload();
  await expect(page.getByLabel('Edition')).toHaveValue('professional');

  await menu.getByRole('link', { name: 'Orders' }).click();
  await page.getByRole('link', { name: 'Enter an order' }).click();
  await accessible(page, 'new order');
  await menu.getByRole('link', { name: 'Orders' }).click();
  await page.getByRole('link', { name: 'Import orders' }).click();
  const file = (product: string) => ({
    name: 'orders.csv',
    mimeType: 'text/csv',
    buffer: Buffer.from(
      `order,customer,partner,model,until,site,product,quantity\nB-1,B-77,,perpetual,${new Date().getUTCFullYear() + 1}-06-30,1,${product},1\n`,
    ),
  });
  await page.getByLabel('CSV file').setInputFiles(file('NONE'));
  await page.getByRole('button', { name: 'Import' }).click();
  await expect(page.getByRole('alert')).toContainText('There is no such product');
  await accessible(page, 'refused import');
  await page.getByLabel('CSV file').setInputFiles(file('B/PRO 7'));
  await page.getByRole('button', { name: 'Import' }).click();
  await expect(page.getByRole('status')).toContainText('shown only now');
  await accessible(page, 'codes');
  const [download] = await Promise.all([
    page.waitForEvent('download'),
    page.getByRole('button', { name: 'Save as a file' }).click(),
  ]);
  expect(readFileSync(await download.path(), 'utf8')).toMatch(/^order,site,code\r\nB-1,1,(?:[0-9A-Z]{5}-?){4}\r\n$/);

  await page.getByRole('link', { name: 'B-1' }).click();
  await page.getByRole('button', { name: 'Make a new code' }).click();
  await accessible(page, 'question');
  await page.getByRole('button', { name: 'Make it now' }).click();
  await expect(page.getByRole('status')).toContainText('The old one is over');
  await accessible(page, 'order');

  for (const name of ['Orders', 'Customers and partners', 'Products', 'Staff', 'Programs', 'Record']) {
    await menu.getByRole('link', { name }).click();
    await expect(page.getByRole('heading', { name, exact: true })).toBeVisible();
    await expect(page.getByText('Loading')).toHaveCount(0);
    await accessible(page, name);
  }
  await expect(page.getByRole('row').filter({ hasText: 'Order entered' }).first()).toContainText('Bank of the browser');
  expect(wrong).toEqual([]);
});

for (const [language, colorScheme, title] of [
  ['ar', 'light', 'تسجيل الدخول'],
  ['fr', 'dark', 'Connexion'],
] as const) {
  test(`LPT-I-011 LPT-U-070 the pages in ${language}, ${colorScheme}, on a phone`, async ({ browser }) => {
    const context = await browser.newContext({ locale: language, colorScheme, viewport: { width: 360, height: 740 } });
    const wrong = await watch(context);
    const page = await context.newPage();
    for (const address of ['/', '/forgotten', '/staff', '/staff/sign-in?refused=1']) {
      await page.goto(address);
      await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
      await accessible(page, `${language} ${address}`);
      const { width, dir } = await page.evaluate(() => ({
        width: document.documentElement.scrollWidth,
        dir: document.documentElement.dir,
      }));
      expect(width, `${address} is not wider than the phone`).toBeLessThanOrEqual(360);
      expect(dir).toBe(language === 'ar' ? 'rtl' : 'ltr');
    }
    await page.goto('/');
    await expect(page.getByRole('heading', { name: title })).toBeVisible();
    expect(wrong).toEqual([]);
    await context.close();
  });
}

test('LPT-I-011 the content policy stops a program or a style that somebody puts into a page', async ({
  context,
  page,
}) => {
  const wrong = await watch(context);
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  const ran = await page.evaluate(async () => {
    const image = document.createElement('div');
    image.innerHTML =
      '<img src="/nothing" onerror="document.title = \'ran\'"><style>h1 { color: rgb(1, 2, 3) }</style>';
    document.body.append(image);
    await new Promise((resolve) => setTimeout(resolve, 500));
    const heading = document.querySelector('h1');
    return [document.title, heading === null ? '' : getComputedStyle(heading).color];
  });
  expect(ran[0]).not.toBe('ran');
  expect(ran[1]).not.toBe('rgb(1, 2, 3)');
  expect(wrong.filter((what) => what.startsWith('policy: '))).toHaveLength(2);
});
