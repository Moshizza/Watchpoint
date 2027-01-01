import { expect, test, type Page } from '@playwright/test';
import axe from 'axe-core';
import { skinNames } from '../../../packages/ui/src/tokens.ts';

const popups = ['popover', 'menu', 'dialog', 'confirm'];
const focused = (page: Page) => page.locator('*:focus');

/** The words of another language change nothing in the colours: once in each theme is enough. */
const looks = [
  ...skinNames.flatMap((skin) => ['dark', 'light'].map((theme) => ({ skin, theme, culture: 'en' }))),
  ...['dark', 'light', 'high-contrast'].map((theme) => ({ skin: 'dawn', theme, culture: 'ar' })),
];
for (const { skin, theme, culture } of looks) {
  test(`UIC-U-093 names, roles and contrast: ${skin}, ${theme}, ${culture}`, async ({ page }) => {
    for (const part of ['all', ...popups]) {
      await page.goto(`/?skin=${skin}&theme=${theme}&culture=${culture}&part=${part}`);
      await page.evaluate(axe.source);
      const violations = await page.evaluate(async () => {
        const found = await (window as unknown as { axe: typeof axe }).axe.run(document, {
          runOnly: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'],
        });
        return found.violations.flatMap((v) => v.nodes.map((n) => `${v.id}: ${n.html} ${n.failureSummary ?? ''}`));
      });
      expect(violations, part).toEqual([]);
    }
  });
}

test('UIC-U-093 the keyboard reaches every control, and each shows it', async ({ page }) => {
  await page.goto('/');
  const count = await page.evaluate(() => {
    const controls = [...document.querySelectorAll<HTMLElement>('button, input, select, textarea, [tabindex="0"]')];
    // Of radios that belong together and of tabs, Tab reaches one; the arrows do the rest.
    const reached = controls.filter(
      (control) =>
        !control.matches(':disabled, [hidden], [tabindex="-1"], [role="tablist"]') &&
        !(control.matches('[type="radio"]') && !(control as HTMLInputElement).checked),
    );
    reached.forEach((control, index) => (control.dataset['at'] = String(index)));
    return reached.length;
  });
  expect(count).toBeGreaterThan(30);
  const seen = new Set<string>();
  // More steps than controls: a date field has a stop for each of its parts.
  for (let step = 0; step < count + 12; step++) {
    await page.keyboard.press('Tab');
    const found = await page.evaluate(() => {
      const at = document.activeElement as HTMLElement | null;
      const own = at === null ? undefined : at.dataset['at'];
      if (at === null || own === undefined) {
        return undefined;
      }
      // The ring is on the control or on the box that is drawn around it.
      const ringed = [at, at.parentElement].some((element) => {
        const style = element === null ? undefined : getComputedStyle(element);
        return style !== undefined && style.outlineStyle === 'solid' && parseFloat(style.outlineWidth) >= 2;
      });
      return { own, ringed, html: at.outerHTML.slice(0, 120) };
    });
    if (found !== undefined) {
      expect(found.ringed, found.html).toBe(true);
      seen.add(found.own);
    }
  }
  const missed = await page.evaluate(
    (reached) =>
      [...document.querySelectorAll<HTMLElement>('[data-at]')]
        .filter((control) => !reached.includes(control.dataset['at'] ?? ''))
        .map((control) => control.outerHTML.slice(0, 120)),
    [...seen],
  );
  expect(missed).toEqual([]);
});

test('UIC-U-093 menu, tabs, segments and list work with the keyboard', async ({ page }) => {
  await page.goto('/?part=popups');
  await page.getByRole('button', { name: 'More' }).focus();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('menuitem', { name: 'Edit' })).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.getByRole('menuitem', { name: 'Remove' })).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('button', { name: 'More' })).toBeFocused();

  await page.goto('/');
  await page.getByRole('tab', { name: 'General' }).focus();
  await page.keyboard.press('ArrowRight');
  await expect(page.getByRole('tab', { name: 'Places' })).toHaveAttribute('aria-selected', 'true');
  await page.getByRole('radio', { name: 'List' }).focus();
  await page.keyboard.press('ArrowRight');
  await expect(page.getByRole('radio', { name: 'Plan' })).toBeChecked();

  await page.getByTestId('picker-trigger').click();
  await page.keyboard.type('a');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('picker-trigger')).toHaveText('Loading bay');
  await expect(page.getByTestId('picker-trigger')).toBeFocused();

  const select = page.getByRole('combobox', { name: 'Kind of door' });
  await select.focus();
  await page.keyboard.press('Space');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(select).toHaveValue('Fire door');
});

test('UIC-U-093 in Arabic the arrow to the left goes on', async ({ page }) => {
  await page.goto('/?culture=ar');
  await page.getByRole('tab').first().focus();
  await page.keyboard.press('ArrowLeft');
  await expect(page.getByRole('tab').nth(1)).toHaveAttribute('aria-selected', 'true');
});

test('UIC-U-093 a dialog keeps the focus, stays when one clicks beside it, and gives the focus back', async ({
  page,
}) => {
  await page.goto('/?part=popups');
  await page.getByRole('button', { name: 'New place' }).click();
  const dialog = page.getByRole('dialog', { name: 'New place' });
  await expect(dialog.getByLabel('Name')).toBeFocused();
  for (let step = 0; step < 6; step++) {
    await page.keyboard.press('Tab');
    await expect(dialog.locator('*:focus')).toHaveCount(1);
  }
  await page.mouse.click(5, 5);
  await expect(dialog).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(focused(page)).toHaveText('New place');
});

test('UIC-U-120 in Arabic the page stays drawn under a dialog when a code editor has been open', async ({ page }) => {
  await page.goto('/?culture=ar&part=dialog');
  await expect(page.getByRole('dialog')).toBeVisible();
  const shown = await page.screenshot();
  // What the editor (Monaco) leaves in the page for screen readers, with its own style.
  await page.evaluate(() => {
    document.head.append(
      Object.assign(document.createElement('style'), {
        textContent: '.monaco-aria-container { position: absolute; left: -999em; width: 1px; height: 1px; }',
      }),
    );
    document.body.append(Object.assign(document.createElement('div'), { className: 'monaco-aria-container' }));
  });
  expect(await page.evaluate(() => document.body.scrollWidth - document.body.clientWidth)).toBe(0);
  expect(shown.equals(await page.screenshot())).toBe(true);
});

test('UIC-U-118 the words of a button come with the mouse and the keyboard, not when a closed dialog gives the focus back', async ({
  page,
}) => {
  await page.goto('/');
  const button = page.getByRole('button', { name: 'Edit', exact: true }).first();
  const words = page.getByRole('tooltip');
  await button.hover();
  await expect(words).toHaveText('Edit');
  // As after a dialog that the mouse opened and closed.
  await button.click();
  await page.mouse.click(5, 5);
  await expect(words).toHaveCount(0);
  await button.evaluate((element) => {
    element.blur();
    element.focus();
  });
  await expect(button).toBeFocused();
  await expect(words).toHaveCount(0);
  await page.keyboard.press('Shift+Tab');
  await page.keyboard.press('Tab');
  await expect(button).toBeFocused();
  await expect(words).toHaveText('Edit');
});

test('UIC-U-093 at 200 % zoom nothing is cut and the page scrolls down only', async ({ page }) => {
  // What a window of 1280 px shows at 200 %.
  await page.setViewportSize({ width: 640, height: 360 });
  for (const culture of ['en', 'ar']) {
    for (const part of ['all', ...popups]) {
      await page.goto(`/?skin=ocean&culture=${culture}&part=${part}`);
      const wide = await page.evaluate(() =>
        [...document.querySelectorAll<HTMLElement>('body, body *')]
          .filter((element) => {
            const box = element.getBoundingClientRect();
            const hidden = getComputedStyle(element).position === 'absolute' && box.width <= 1;
            return !hidden && box.width > 0 && (box.left < -1 || box.right > innerWidth + 1);
          })
          .map((element) => element.outerHTML.slice(0, 120)),
      );
      expect(wide, `${culture} ${part}`).toEqual([]);
    }
  }
});

test('UIC-U-093 the user who wants no see-through areas gets none', async ({ page }) => {
  const client = await page.context().newCDPSession(page);
  await client.send('Emulation.setEmulatedMedia', {
    features: [{ name: 'prefers-reduced-transparency', value: 'reduce' }],
  });
  await page.goto('/?skin=dawn&part=menu');
  const look = await page.getByRole('menu').evaluate((menu) => {
    const style = getComputedStyle(menu);
    return { background: style.backgroundColor, blur: style.backdropFilter };
  });
  expect(look).toEqual({ background: 'rgb(29, 38, 51)', blur: 'none' });
});
