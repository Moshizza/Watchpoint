import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { test } from '@playwright/test';

/** What the title of every step of the harness starts with. */
export const harnessStep = 'harness: ';

/** In the data folder of a node: the scenario file that started it. */
export const scenarioFile = 'scenario';

/** The name of an attachment that says what a page showed when the scenario failed. */
export const openPage = 'open page';

/** A named step: a scenario that runs out of time says which one it was in (failure-reporter.ts). Works outside a test too. */
export async function step<T>(name: string, body: () => Promise<T>): Promise<T> {
  return inTest() ? test.step(harnessStep + name, body) : body();
}

export async function writeScenario(dataDir: string): Promise<void> {
  if (inTest()) {
    await writeFile(join(dataDir, scenarioFile), test.info().file);
  }
}

/** The benchmarks use the harness without the test runner. */
export function inTest(): boolean {
  try {
    return test.info() !== undefined;
  } catch {
    return false;
  }
}
