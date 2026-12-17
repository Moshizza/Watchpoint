import { useT } from '@watchpoint/i18n';
import type { OperationExtension } from '@watchpoint/operation';
import type { RouteObject } from 'react-router';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { configRoot, configSections, sectionOf } from '../shared/routes.ts';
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

/** Route tree under `/config` (UIF §3): one route per navigator section, editors replace the placeholders. */
export const configRoutes: RouteObject[] = [
  { path: 'config', element: <ConfigHome /> },
  ...configSections.map<RouteObject>((section) => ({
    path: `${section.path.slice(1)}/*`,
    element: <PendingSection id={section.id} path={section.path} />,
  })),
];

/**
 * The configuration side plugged into the operation shell (UIF §4): routes under `/config`, the side switch in the
 * top bar and the configuration navigator next to a tab set of its own. Only the desktop app installs it.
 */
export const configurationExtension: OperationExtension = {
  id: 'configuration',
  routes: configRoutes,
  topBar: <SideSwitch />,
  side: {
    id: configurationSide,
    root: configRoot,
    home: configRoot,
    navigator: <ConfigNavigator />,
    tabTitle: (path, t) => {
      const section = sectionOf(path);
      return section === undefined ? t('config.home.title') : t(`config.sections.${section.id}`);
    },
  },
};
