import { readdir, readFile } from 'node:fs/promises';
import { join } from 'node:path';
import type { FullConfig, Reporter, Suite, TestCase, TestResult, TestStep } from '@playwright/test/reporter';
import { maskSecrets, maskTyped } from './mask.ts';
import { nodesDir } from './paths.ts';
import { harnessStep, openPage, scenarioFile } from './steps.ts';

/** How many lines of each node's log a failed scenario prints. */
const tail = 150;

/** How many lines of each open page a failed scenario prints. */
const pageLines = 600;

/**
 * Says in the output of the run, below a scenario that failed, how far the harness came, what its pages showed and what its nodes wrote
 * last. So the reason is in the log of a CI job, without a download of the report.
 */
export default class FailureReporter implements Reporter {
  private printing: Promise<void> = Promise.resolve();

  onBegin(_config: FullConfig, _suite: Suite): void {}

  onTestEnd(test: TestCase, result: TestResult): void {
    if (result.status === test.expectedStatus || result.status === 'skipped') {
      return;
    }
    const title = test.titlePath().slice(-2).join(' › ');
    const steps = harnessSteps(result.steps).map(
      (step) =>
        `  ${step.title.slice(harnessStep.length)}: ${step.error || step.duration < 0 ? 'NOT FINISHED' : `${(step.duration / 1000).toFixed(1)} s`}`,
    );
    console.log(`--- ${title}: steps of the harness ---\n${steps.join('\n') || '  none: it never asked for a node'}`);
    this.printing = this.printing
      .then(() => printPages(title, result.attachments))
      .then(() => printNodes(title, test.location.file));
  }

  /** The runner waits for this before it ends. */
  async onEnd(): Promise<void> {
    await this.printing;
  }

  printsToStdio(): boolean {
    return false; // The list of the scenarios comes from the reporter "list".
  }
}

function harnessSteps(steps: readonly TestStep[]): TestStep[] {
  return steps.flatMap((step) => [...(step.title.startsWith(harnessStep) ? [step] : []), ...harnessSteps(step.steps)]);
}

/**
 * What the pages showed, as text: those of a browser that the harness closed (web.ts), and the one that Playwright puts into
 * `error-context.md` when a window of the desktop closes. The rest of that file is in the log already.
 */
async function printPages(title: string, attachments: TestResult['attachments']): Promise<void> {
  const pages: string[] = attachments.filter((a) => a.name === openPage).map((a) => a.body?.toString('utf8') ?? '');
  for (const { path } of attachments.filter((a) => a.name === 'error-context' && a.path !== undefined)) {
    const text = await readFile(path!, 'utf8').catch(() => '');
    pages.push(...[...text.matchAll(/^```yaml\n([\s\S]*?)^```$/gm)].map((block) => block[1]!));
  }
  for (const page of pages) {
    const lines = page.trimEnd().split('\n');
    const cut = lines.length > pageLines ? `\n… ${lines.length - pageLines} more lines` : '';
    console.log(
      `--- ${title}: an open page ---\n${maskSecrets(maskTyped(lines.slice(0, pageLines).join('\n')))}${cut}`,
    );
  }
}

/** The nodes that this scenario file started: some files share one node between their tests. */
async function printNodes(title: string, file: string): Promise<void> {
  for (const name of (await readdir(nodesDir).catch(() => [])).sort()) {
    const folder = join(nodesDir, name);
    if ((await readFile(join(folder, scenarioFile), 'utf8').catch(() => '')) !== file) {
      continue;
    }
    const lines = (await readFile(join(folder, 'node.log'), 'utf8').catch(() => '')).trimEnd().split('\n');
    console.log(
      `--- ${title}: node ${name}, last ${Math.min(tail, lines.length)} of ${lines.length} lines ---\n${maskSecrets(lines.slice(-tail).join('\n'))}`,
    );
  }
}
