import { expect, type Page } from '@playwright/test';

/** Expands location tree items by name, in order, with their expand button (NavTree), then selects the last. */
export async function openLocation(page: Page, path: readonly string[]): Promise<void> {
  const tree = page.getByRole('tree').first();
  for (const [index, name] of path.entries()) {
    const item = tree.getByRole('treeitem', { name: named(name) }).first();
    await expect(item).toBeVisible();
    if (index === path.length - 1) {
      await item.click();
    } else if ((await item.getAttribute('aria-expanded')) === 'false') {
      await item.getByRole('button').first().click();
      await expect(item).toHaveAttribute('aria-expanded', 'true');
    }
  }
}

/** Opens a device page from the explorer list (double click on the row, DeviceList). */
export async function openDevice(page: Page, name: string): Promise<void> {
  await page.getByRole('cell', { name, exact: true }).first().dblclick();
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
}

/** The tree item of a location and its aggregate badge (Navigator CountBadge). */
export function locationAggregate(page: Page, name: string) {
  return page
    .getByRole('tree')
    .first()
    .getByRole('treeitem', { name: named(name) })
    .first()
    .getByTestId('aggregate');
}

/** Tree item names include the expand button label ("Expand HQ") and the badge: match the name as words. */
function named(name: string): RegExp {
  return new RegExp(`(^|\\s)${name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(\\s|$)`);
}
