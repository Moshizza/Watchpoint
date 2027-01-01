import { useT } from '@watchpoint/i18n';
import { usePermissions, type OperationExtension } from '@watchpoint/operation';
import type { RouteObject } from 'react-router';
import { ConfigFooter } from '../drafts/DraftBar.tsx';
import { DraftPicker } from '../drafts/DraftPicker.tsx';
import { DraftProvider } from '../drafts/DraftProvider.tsx';
import { DraftPage, DraftsPage, VersionPage, VersionsPage } from '../drafts/pages.tsx';
import { AlarmRuleEditor } from '../alarms/AlarmRuleEditor.tsx';
import { AlarmRulesPage } from '../alarms/AlarmRulesList.tsx';
import { alarmObjectTypes } from '../alarms/alarmTypes.ts';
import { ProcedureEditor, ProceduresPage } from '../alarms/ProcedureEditor.tsx';
import { AutomationEditor } from '../automations/AutomationEditor.tsx';
import { AutomationsPage } from '../automations/AutomationsList.tsx';
import { AutomationTemplatesPage } from '../automations/TemplateWizard.tsx';
import { automationObjectType } from '../automations/automationTypes.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import type { ConfigObjectType } from '../shared/objectTypes.ts';
import { configRoot, configSections, isConfigEditPermission, sectionOf } from '../shared/routes.ts';
import { connectionObjectType } from '../integrations/connectionType.ts';
import { integrationRoutes } from '../integrations/routes.tsx';
import { ChannelEditorPage } from '../notifications/ChannelEditor.tsx';
import { channelObjectType } from '../notifications/channels.ts';
import { ContactEditor } from '../notifications/ContactEditor.tsx';
import { contactObjectType } from '../notifications/contacts.ts';
import { NotificationsPage } from '../notifications/NotificationsPage.tsx';
import { RosterEditor } from '../notifications/RosterEditor.tsx';
import { RosterPlanPage } from '../notifications/RosterPlan.tsx';
import { rosterObjectType } from '../notifications/rosters.ts';
import { DeviceEditor } from '../registry/DeviceEditor.tsx';
import { DevicesPage } from '../registry/DevicesGrid.tsx';
import { LocationEditor, LocationsPage } from '../registry/LocationsEditor.tsx';
import { AppearancePage } from '../registry/AppearancePage.tsx';
import { SiteEditor } from '../registry/SiteEditor.tsx';
import { registryObjectTypes } from '../registry/registryTypes.ts';
import { CustomFieldEditor, CustomFieldsPage } from '../registry/CustomFieldsEditor.tsx';
import { TagEditor, TagsPage } from '../registry/TagsEditor.tsx';
import { HealthPage } from '../system/health/HealthPage.tsx';
import { BiAccessPage } from '../system/BiAccessPage.tsx';
import { LicencePage } from '../system/licence/LicencePage.tsx';
import { HealthLink, operationHealthPath } from '../system/health/operationSide.tsx';
import { ConfigNavigator } from '../shell/ConfigNavigator.tsx';
import { SideSwitch, configurationSide } from '../shell/SideSwitch.tsx';
import { templateObjectType } from '../reports/reportTypes.ts';
import { TemplateEditor } from '../reports/TemplateEditor.tsx';
import { TemplatesPage } from '../reports/TemplatesPage.tsx';
import { PlanEditorPage } from '../synoptics/PlanEditorPage.tsx';
import { planObjectType, symbolObjectType } from '../synoptics/planApi.ts';
import { PlansConfigPage } from '../synoptics/PlansConfigPage.tsx';
import { AuditViewer } from '../system/AuditViewer.tsx';
import { SessionsPage } from '../system/SessionsGrid.tsx';
import { MaintenanceBanner, MaintenanceButton } from '../system/MaintenanceDialog.tsx';
import { WorkstationsPage } from '../system/WorkstationsPage.tsx';
import { DirectoriesPage, DirectoryEditor } from '../users/DirectoriesPage.tsx';
import { GroupEditor, GroupsPage } from '../users/GroupsEditor.tsx';
import { RightsCopyPage } from '../users/RightsCopyWizard.tsx';
import { UserEditor } from '../users/UserEditor.tsx';
import { UsersPage } from '../users/UsersGrid.tsx';
import { grantsObjectType } from '../users/usersApi.ts';

/** `/config`: the configuration side's home. */
export function ConfigHome() {
  const t = useT('app');
  return (
    <ConfigPage path={configRoot} title={t('config.home.title')}>
      <p>{t('config.home.choose')}</p>
    </ConfigPage>
  );
}

/** A section whose editor ships with a later task (T3.11–T3.14): gated like the real page. */
export function PendingSection(props: { id: string; path: string }) {
  const t = useT('app');
  return (
    <ConfigPage path={props.path} title={t(`config.sections.${props.id}`)}>
      <p className="text-wp-text-muted">{t('config.notYet')}</p>
    </ConfigPage>
  );
}

/**
 * Pages of the navigator sections that are built (drafts and history, T3.10; integrations, T3.11; registry editors,
 * T3.12; alarm rules and procedures, T3.13; users, rights and system pages, T3.14); the others are placeholders.
 */
const builtSections: RouteObject[] = [
  { path: 'config/drafts', element: <DraftsPage /> },
  { path: 'config/drafts/:draftId', element: <DraftPage /> },
  { path: 'config/versions', element: <VersionsPage /> },
  { path: 'config/versions/:version', element: <VersionPage /> },
  { path: 'config/devices', element: <DevicesPage /> },
  { path: 'config/devices/:id', element: <DeviceEditor /> },
  { path: 'config/locations', element: <LocationsPage /> },
  { path: 'config/locations/site', element: <SiteEditor /> },
  { path: 'config/locations/:id', element: <LocationEditor /> },
  { path: 'config/custom-fields', element: <CustomFieldsPage /> },
  { path: 'config/custom-fields/:id', element: <CustomFieldEditor /> },
  { path: 'config/tags', element: <TagsPage /> },
  { path: 'config/tags/:id', element: <TagEditor /> },
  ...integrationRoutes,
  { path: 'config/alarm-rules', element: <AlarmRulesPage /> },
  { path: 'config/alarm-rules/:id', element: <AlarmRuleEditor /> },
  { path: 'config/procedures', element: <ProceduresPage /> },
  { path: 'config/procedures/:id', element: <ProcedureEditor /> },
  { path: 'config/automations', element: <AutomationsPage /> },
  { path: 'config/automations/templates', element: <AutomationTemplatesPage /> },
  { path: 'config/automations/:id', element: <AutomationEditor /> },
  { path: 'config/notifications', element: <NotificationsPage /> },
  { path: 'config/notifications/channels/:id', element: <ChannelEditorPage /> },
  { path: 'config/notifications/contacts/:id', element: <ContactEditor /> },
  { path: 'config/notifications/rosters/:id', element: <RosterEditor /> },
  { path: 'config/notifications/rosters/:id/plan', element: <RosterPlanPage /> },
  { path: 'config/report-templates', element: <TemplatesPage /> },
  { path: 'config/report-templates/:id', element: <TemplateEditor /> },
  { path: 'config/synoptics', element: <PlansConfigPage /> },
  { path: 'config/synoptics/:id', element: <PlanEditorPage /> },
  { path: 'config/workstations', element: <WorkstationsPage /> },
  { path: 'config/audit', element: <AuditViewer /> },
  { path: 'config/users', element: <UsersPage /> },
  { path: 'config/users/:id', element: <UserEditor /> },
  { path: 'config/sessions', element: <SessionsPage /> },
  { path: 'config/groups', element: <GroupsPage /> },
  { path: 'config/groups/:id', element: <GroupEditor /> },
  { path: 'config/directories', element: <DirectoriesPage /> },
  { path: 'config/directories/:id', element: <DirectoryEditor /> },
  { path: 'config/rights-copy', element: <RightsCopyPage /> },
  { path: 'config/health', element: <HealthPage /> },
  { path: 'config/appearance', element: <AppearancePage /> },
  { path: 'config/licence', element: <LicencePage /> },
  { path: 'config/bi-access', element: <BiAccessPage /> },
];
const built = new Set([
  'drafts',
  'versions',
  'devices',
  'customFields',
  'locations',
  'tags',
  'integrations',
  'alarmRules',
  'procedures',
  'automations',
  'notifications',
  'reportTemplates',
  'synoptics',
  'workstations',
  'audit',
  'groups',
  'rightsCopy',
  'health',
  'appearance',
  'licence',
  'biAccess',
]);

/** Route tree under `/config` (UIF §3): one route per navigator section, editors replace the placeholders. */
export const configRoutes: RouteObject[] = [
  { path: 'config', element: <ConfigHome /> },
  ...builtSections,
  ...configSections
    .filter((section) => !built.has(section.id))
    .map<RouteObject>((section) => ({
      path: `${section.path.slice(1)}/*`,
      element: <PendingSection id={section.id} path={section.path} />,
    })),
];

/** The draft picker above the navigator, for callers who may edit something (UIF §5.1). */
export function ConfigSideNavigator() {
  const permissions = usePermissions();
  return (
    <div className="flex flex-col">
      {permissions.codes.some(isConfigEditPermission) ? <DraftPicker /> : null}
      <ConfigNavigator />
    </div>
  );
}

/** Options of the configuration side: the object types its editors handle (T3.11–T3.14 add theirs). */
export interface ConfigurationOptions {
  /** Object types besides the registry's (T3.12) and the alarms' (T3.13); one with the type of a built-in replaces it. */
  objectTypes?: readonly ConfigObjectType[];
  /** Extra routes under `/config` (editors). */
  routes?: RouteObject[];
}

/**
 * The configuration side plugged into the operation shell (UIF §4): routes under `/config`, the side switch in the
 * top bar and the configuration navigator next to a tab set of its own. Only the desktop app installs it.
 */
export function createConfigurationExtension(options: ConfigurationOptions = {}): OperationExtension {
  const extra = options.objectTypes ?? [];
  const builtIn = [
    ...registryObjectTypes,
    connectionObjectType,
    ...alarmObjectTypes,
    automationObjectType,
    channelObjectType,
    rosterObjectType,
    contactObjectType,
    templateObjectType,
    planObjectType,
    symbolObjectType,
    grantsObjectType,
  ];
  const objectTypes = [...builtIn.filter((own) => !extra.some((other) => other.type === own.type)), ...extra];
  return {
    id: 'configuration',
    // Editors' own routes first: they win over the section placeholders.
    routes: [
      ...(options.routes ?? []),
      ...configRoutes,
      { path: operationHealthPath.slice(1), element: <HealthPage readOnly /> },
    ],
    tabTitle: (path, t) => (path === operationHealthPath ? t('health.ui.link') : undefined),
    topBar: (
      <>
        <HealthLink />
        <SideSwitch />
        <MaintenanceButton />
      </>
    ),
    provider: (children) => <DraftProvider objectTypes={objectTypes}>{children}</DraftProvider>,
    side: {
      id: configurationSide,
      root: configRoot,
      timesOf: 'person',
      home: configRoot,
      navigator: <ConfigSideNavigator />,
      footer: (
        <>
          <MaintenanceBanner />
          <ConfigFooter />
        </>
      ),
      tabTitle: (path, t) => {
        const section = sectionOf(path);
        return section === undefined ? t('config.home.title') : t(`config.sections.${section.id}`);
      },
    },
  };
}

/** The configuration side with the object types known so far. */
export const configurationExtension: OperationExtension = createConfigurationExtension();
