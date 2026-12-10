export { ApiDriver, type ConnectionSummary, type DeviceState, type DeviceSummary } from './api.ts';
export { launchDesktop, type Desktop } from './desktop.ts';
export { untranslatedKeys } from './i18n.ts';
export { readEventLog, type LogRecord } from './log.ts';
export { commonAllowedErrors, nodeUrl, startNode, type RunningNode, type StartNodeOptions } from './node.ts';
export { Wpsim, wpsimUrl } from './wpsim.ts';

/** Password of the seed administrator (fixtures/seeds/*.json). Development seed value, not a secret. */
export const adminPassword = 'E2e-Watchpoint-1!';
export const adminLogin = 'admin';
