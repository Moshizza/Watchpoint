import type { Page } from '@playwright/test';

/**
 * Pseudo-check for untranslated texts (E-001 step 5): visible text nodes that are a translation key
 * (`section.key`, dotted lower-camel segments) rather than a text — what i18next renders for a missing key.
 */
export async function untranslatedKeys(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const keyPattern = /^[a-z][A-Za-z0-9]*(\.[A-Za-z0-9_-]+)+$/;
    const found: string[] = [];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const text = node.textContent?.trim() ?? '';
      const element = node.parentElement;
      if (text && keyPattern.test(text) && element && element.checkVisibility()) {
        found.push(text);
      }
    }
    return found;
  });
}
