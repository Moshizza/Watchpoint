import { expect, type Locator, type Page } from '@playwright/test';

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

/**
 * Brings a device of the explorer list into view and returns its name cell. The list renders only the rows near the
 * visible part (DataGrid), so it is scrolled from the top with the mouse wheel, as an operator does.
 */
export async function showDevice(page: Page, name: string): Promise<Locator> {
  const grid = page.getByRole('region', { name: 'Devices' }).getByTestId('data-grid');
  const cell = grid.getByRole('cell', { name, exact: true }).first();
  await expect(grid.getByRole('cell').nth(1)).toBeVisible();
  await scrollTo(page, grid, cell, `device ${name} in the list`);
  await cell.scrollIntoViewIfNeeded();
  await expect(cell).toBeInViewport();
  return cell;
}

/** Scrolls a grid from its top with the mouse wheel until `target` is there: only the rows near the visible part are. */
export async function scrollTo(page: Page, grid: Locator, target: Locator, what: string): Promise<void> {
  await grid.evaluate((element) => element.scrollTo({ top: 0 }));
  await grid.hover();
  await expect(async () => {
    if (!(await target.isVisible())) {
      await page.mouse.wheel(0, 200);
    }
    await expect(target).toBeVisible({ timeout: 250 });
  }, what).toPass({ timeout: 30_000, intervals: [50] });
}

/** Opens a device page from the explorer list (double click on the row, DeviceList). */
export async function openDevice(page: Page, name: string): Promise<void> {
  await (await showDevice(page, name)).dblclick();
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
