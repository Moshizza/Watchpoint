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
import { ConfigPage } from '../shared/ConfigPage.tsx';
import type { ConfigObjectType } from '../shared/objectTypes.ts';
import { configRoot, configSections, isConfigEditPermission, sectionOf } from '../shared/routes.ts';
import { connectionObjectType } from '../integrations/connectionType.ts';
import { integrationRoutes } from '../integrations/routes.tsx';
import { DeviceEditor } from '../registry/DeviceEditor.tsx';
import { DevicesPage } from '../registry/DevicesGrid.tsx';
import { LocationEditor, LocationsPage } from '../registry/LocationsEditor.tsx';
import { registryObjectTypes } from '../registry/registryTypes.ts';
import { TagEditor, TagsPage } from '../registry/TagsEditor.tsx';
import { HealthPage } from '../system/health/HealthPage.tsx';
import { ConfigNavigator } from '../shell/ConfigNavigator.tsx';
import { SideSwitch, configurationSide } from '../shell/SideSwitch.tsx';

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
 * T3.12; alarm rules and procedures, T3.13); the others are placeholders.
 */
const builtSections: RouteObject[] = [
  { path: 'config/drafts', element: <DraftsPage /> },
  { path: 'config/drafts/:draftId', element: <DraftPage /> },
  { path: 'config/versions', element: <VersionsPage /> },
  { path: 'config/versions/:version', element: <VersionPage /> },
  { path: 'config/devices', element: <DevicesPage /> },
  { path: 'config/devices/:id', element: <DeviceEditor /> },
  { path: 'config/locations', element: <LocationsPage /> },
  { path: 'config/locations/:id', element: <LocationEditor /> },
  { path: 'config/tags', element: <TagsPage /> },
  { path: 'config/tags/:id', element: <TagEditor /> },
  ...integrationRoutes,
  { path: 'config/alarm-rules', element: <AlarmRulesPage /> },
  { path: 'config/alarm-rules/:id', element: <AlarmRuleEditor /> },
  { path: 'config/procedures', element: <ProceduresPage /> },
  { path: 'config/procedures/:id', element: <ProcedureEditor /> },
  { path: 'config/health', element: <HealthPage /> },
];
const built = new Set([
  'drafts',
  'versions',
  'devices',
  'locations',
  'tags',
  'integrations',
  'alarmRules',
  'procedures',
  'health',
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
  const objectTypes = [
    ...[...registryObjectTypes, connectionObjectType, ...alarmObjectTypes].filter(
      (own) => !extra.some((other) => other.type === own.type),
    ),
    ...extra,
  ];
  return {
    id: 'configuration',
    // Editors' own routes first: they win over the section placeholders.
    routes: [...(options.routes ?? []), ...configRoutes],
    topBar: <SideSwitch />,
    provider: (children) => <DraftProvider objectTypes={objectTypes}>{children}</DraftProvider>,
    side: {
      id: configurationSide,
      root: configRoot,
      home: configRoot,
      navigator: <ConfigSideNavigator />,
      footer: <ConfigFooter />,
      tabTitle: (path, t) => {
        const section = sectionOf(path);
        return section === undefined ? t('config.home.title') : t(`config.sections.${section.id}`);
      },
    },
  };
}

/** The configuration side with the object types known so far. */
export const configurationExtension: OperationExtension = createConfigurationExtension();
