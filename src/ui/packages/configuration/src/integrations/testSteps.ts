import type { TestResult } from './integrationsApi.ts';

/** `notChecked`: the server said nothing about it; never shown as passed (UIF §7.2). */
export type StepOutcome = 'passed' | 'failed' | 'notChecked';

export interface TestSteps {
  reachability: StepOutcome;
  authentication: StepOutcome;
  version: StepOutcome;
}

const reachability = new Set(['unreachable', 'timeout', 'tlsError', 'connectionDown', 'deviceOffline']);
const version = new Set(['incompatibleVersion', 'vendorLicenceMissing']);

/**
 * The steps of a connection test from its one answer: the server reports success or a category of failure, so a step is
 * passed only when the answer implies it. `hasSecrets`: a connector without secrets has nothing to authenticate with.
 */
export function testSteps(result: TestResult, hasSecrets: boolean): TestSteps {
  const nothing: TestSteps = { reachability: 'notChecked', authentication: 'notChecked', version: 'notChecked' };
  if (result.success) {
    return {
      reachability: 'passed',
      authentication: hasSecrets ? 'passed' : 'notChecked',
      version: result.identity?.version == null ? 'notChecked' : 'passed',
    };
  }
  const failure = result.failure ?? '';
  if (reachability.has(failure)) {
    return { ...nothing, reachability: 'failed' };
  }
  if (failure === 'authenticationFailed') {
    return { ...nothing, reachability: 'passed', authentication: 'failed' };
  }
  if (version.has(failure)) {
    return { ...nothing, reachability: 'passed', version: 'failed' };
  }
  return nothing;
}
