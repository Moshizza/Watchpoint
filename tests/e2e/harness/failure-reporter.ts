import { readdir, readFile } from 'node:fs/promises';
import { join } from 'node:path';
import type { FullConfig, Reporter, Suite, TestCase, TestResult, TestStep } from '@playwright/test/reporter';
import { maskSecrets } from './mask.ts';
import { nodesDir } from './paths.ts';
import { harnessStep, scenarioFile } from './steps.ts';

/** How many lines of each node's log a failed scenario prints. */
const tail = 150;

/**
 * Says in the output of the run, below a scenario that failed, how far the harness came and what its nodes wrote last. So the
 * reason is in the log of a CI job, without a download of the report.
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
    this.printing = this.printing.then(() => printNodes(title, test.location.file));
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
