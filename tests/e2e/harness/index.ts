export {
  ApiDriver,
  type Alarm,
  type AlarmTimelineEntry,
  type Command,
  type ConnectionSummary,
  type DeviceState,
  type DeviceSummary,
  type Grant,
  type LocationSummary,
} from './api.ts';
export {
  operatorPermissions,
  deadline,
  grantOperator,
  issues,
  knownIssue,
  operatorLogin,
  operatorPassword,
  recordCommandStates,
  recordTones,
  sendCommandFromPage,
  setLanguage,
  simulatorText,
  toneFrequencies,
  tonesSince,
  reportFailure,
  type Tone,
} from './m2.ts';
export { m3Password, newDraft, openConfiguration, openSection, prepareM3, publishDraft } from './m3.ts';
export { startCluster, type RunningCluster, type StartClusterOptions } from './cluster.ts';
export { launchChromium, launchWebBrowser, signInOnWeb } from './web.ts';
export { launchDesktop, type Desktop } from './desktop.ts';
export { locationAggregate, openDevice, openLocation, scrollTo, showDevice } from './explorer.ts';
export { untranslatedKeys } from './i18n.ts';
export { lastPropertyValues, readEventLog, type LogRecord } from './log.ts';
export { cuttingProxy, type CuttingProxy } from './cutting.ts';
export { directory, directoryServer, leaveDirectoryGroup } from './ldap.ts';
export { clearMail, mailServer, mailTo, testMailChannel, type Mail } from './mail.ts';
export { mediaPrograms, videoSettings } from './media.ts';
export { ModbusGateway } from './modbus.ts';
export { Authenticator } from './mfa.ts';
export { commonAllowedErrors, nodeUrl, startNode, type RunningNode, type StartNodeOptions } from './node.ts';
export { remoteDevice, RemoteSite, remoteSettings } from './remote.ts';
export { SmsProvider, type Sms } from './sms.ts';
export { Wpsim, wpsimUrl } from './wpsim.ts';

/** Password of the seed administrator (fixtures/seeds/*.json). Development seed value, not a secret. */
export const adminPassword = 'E2e-Watchpoint-1!';
export const adminLogin = 'admin';
export { sql } from './infra.ts';
