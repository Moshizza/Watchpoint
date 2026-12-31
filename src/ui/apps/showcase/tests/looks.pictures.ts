import { expect, test } from '@playwright/test';
import { skinNames } from '../../../packages/ui/src/tokens.ts';

/** High contrast has the same colours in every skin: one is enough. */
const looks = [
  ...skinNames.flatMap((skin) => ['dark', 'light'].map((theme) => ({ skin, theme }))),
  { skin: 'dawn', theme: 'high-contrast' },
];

for (const { skin, theme } of looks) {
  for (const culture of ['en', 'ar']) {
    test(`UIC-U-092 all parts look as agreed: ${skin}, ${theme}, ${culture}`, async ({ page }) => {
      await page.goto(`/?skin=${skin}&theme=${theme}&culture=${culture}`);
      await page.evaluate(() => document.fonts.ready);
      await expect(page).toHaveScreenshot(`${skin}-${theme}-${culture}.png`, { fullPage: true });
    });
  }
  for (const part of ['popover', 'menu', 'dialog', 'confirm']) {
    test(`UIC-U-092 ${part} looks as agreed: ${skin}, ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width: 560, height: 380 });
      await page.goto(`/?skin=${skin}&theme=${theme}&part=${part}`);
      await page.evaluate(() => document.fonts.ready);
      await expect(page).toHaveScreenshot(`${skin}-${theme}-${part}.png`);
    });
  }
}
