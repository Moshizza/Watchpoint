import type { FullConfig } from '@playwright/test';
import e2eSetup from '../../e2e/harness/global-setup.ts';

/**
 * The e2e harness's set-up without the desktop shell: compose stack up, node, staging tool, wpsim and the desktop UI
 * bundle built from source (skipped with `E2E_SKIP_BUILD=1`), the simulator staged as a builtin package.
 */
export default async function globalSetup(config: FullConfig): Promise<void> {
  await e2eSetup({ ...config, projects: config.projects.map((project) => ({ ...project, name: 'contract' })) });
}
