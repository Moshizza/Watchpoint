/** A navigator entry of the configuration side (UIF §4). */
export interface ConfigSection {
  /** Translation key suffix: `config.sections.<id>` (namespace `app`). */
  id: string;
  /** Navigator group: `config.groups.<group>`. */
  group: string;
  /** Path under the configuration side. */
  path: string;
  /** Whether a caller holding `codes` sees the entry (UI gating only: the server re-checks). */
  visible(has: (code: string) => boolean, codes: readonly string[]): boolean;
}

/** Root of the configuration side's routes. */
export const configRoot = '/config';

/** Permission codes the configuration shell gates on (UIF §4). */
export const configPermissions = {
  integrationsView: 'config.integrations.view',
  registryView: 'config.registry.view',
  alarmsView: 'config.alarms.view',
  automationsView: 'config.automations.view',
  notificationsView: 'config.notifications.view',
  notificationsEdit: 'config.notifications.edit',
  calendarsEdit: 'config.calendars.edit',
  reportsView: 'config.reports.view',
  usersView: 'config.users.view',
  rightsView: 'config.rights.view',
  maintenance: 'config.maintenance',
  sessionsView: 'admin.sessions.view',
  sessionsManage: 'admin.sessions.manage',
  workstationsView: 'admin.workstations.view',
  workstationsManage: 'admin.workstations.manage',
  auditView: 'admin.audit.view',
  healthView: 'admin.health.view',
  synopticsView: 'config.synoptics.view',
  licence: 'config.licence',
  biManage: 'admin.bi.manage',
} as const;

/** True for any `config.*` permission: the side switch shows (UIF §4). */
export const isConfigPermission = (code: string): boolean => code.startsWith('config.');

/** True for any `config.*.edit` permission: drafts and history show (UIF §4). */
export const isConfigEditPermission = (code: string): boolean => isConfigPermission(code) && code.endsWith('.edit');

const holds =
  (code: string): ConfigSection['visible'] =>
  (has) =>
    has(code);
const editsAnything: ConfigSection['visible'] = (_has, codes) => codes.some(isConfigEditPermission);

/** The navigator's sections in display order (UIF §4 table; maintenance is a dialog, not a section). */
export const configSections: readonly ConfigSection[] = [
  {
    id: 'integrations',
    group: 'integrations',
    path: '/config/integrations',
    visible: holds(configPermissions.integrationsView),
  },
  { id: 'devices', group: 'devices', path: '/config/devices', visible: holds(configPermissions.registryView) },
  {
    id: 'customFields',
    group: 'devices',
    path: '/config/custom-fields',
    visible: holds(configPermissions.registryView),
  },
  {
    id: 'locations',
    group: 'locationsTags',
    path: '/config/locations',
    visible: holds(configPermissions.registryView),
  },
  { id: 'tags', group: 'locationsTags', path: '/config/tags', visible: holds(configPermissions.registryView) },
  { id: 'synoptics', group: 'synoptics', path: '/config/synoptics', visible: holds(configPermissions.synopticsView) },
  { id: 'alarmRules', group: 'alarms', path: '/config/alarm-rules', visible: holds(configPermissions.alarmsView) },
  { id: 'procedures', group: 'alarms', path: '/config/procedures', visible: holds(configPermissions.alarmsView) },
  {
    id: 'automations',
    group: 'automations',
    path: '/config/automations',
    visible: holds(configPermissions.automationsView),
  },
  {
    id: 'notifications',
    group: 'alarms',
    path: '/config/notifications',
    visible: holds(configPermissions.notificationsView),
  },
  { id: 'calendars', group: 'calendars', path: '/config/calendars', visible: holds(configPermissions.calendarsEdit) },
  {
    id: 'reportTemplates',
    group: 'reports',
    path: '/config/report-templates',
    visible: holds(configPermissions.reportsView),
  },
  { id: 'users', group: 'usersRights', path: '/config/users', visible: holds(configPermissions.usersView) },
  { id: 'groups', group: 'usersRights', path: '/config/groups', visible: holds(configPermissions.usersView) },
  {
    id: 'directories',
    group: 'usersRights',
    path: '/config/directories',
    visible: holds(configPermissions.usersView),
  },
  { id: 'rightsCopy', group: 'usersRights', path: '/config/rights-copy', visible: holds(configPermissions.rightsView) },
  { id: 'sessions', group: 'sessions', path: '/config/sessions', visible: holds(configPermissions.sessionsView) },
  {
    id: 'workstations',
    group: 'workstations',
    path: '/config/workstations',
    visible: holds(configPermissions.workstationsView),
  },
  { id: 'audit', group: 'audit', path: '/config/audit', visible: holds(configPermissions.auditView) },
  { id: 'health', group: 'system', path: '/config/health', visible: holds(configPermissions.healthView) },
  { id: 'appearance', group: 'system', path: '/config/appearance', visible: holds(configPermissions.registryView) },
  { id: 'licence', group: 'system', path: '/config/licence', visible: holds(configPermissions.licence) },
  { id: 'biAccess', group: 'system', path: '/config/bi-access', visible: holds(configPermissions.biManage) },
  {
    id: 'drafts',
    group: 'history',
    path: '/config/drafts',
    // Approvers find what waits for them there, whether or not they edit anything.
    visible: (has, codes) => editsAnything(has, codes) || has('config.approve'),
  },
  { id: 'versions', group: 'history', path: '/config/versions', visible: editsAnything },
];

/** The section showing `path`, if any. */
export function sectionOf(path: string): ConfigSection | undefined {
  const pathname = path.split(/[?#]/)[0] ?? path;
  return configSections.find((section) => pathname === section.path || pathname.startsWith(`${section.path}/`));
}
