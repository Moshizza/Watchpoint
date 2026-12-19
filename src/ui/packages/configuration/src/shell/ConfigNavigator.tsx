import { useT } from '@watchpoint/i18n';
import { TabLink, usePermissions, useTabs } from '@watchpoint/operation';
import { configSections, sectionOf, type ConfigSection } from '../shared/routes.ts';

/** The configuration side's navigator: the sections whose view permission the caller holds (UIF §4). */
export function ConfigNavigator() {
  const t = useT('app');
  const permissions = usePermissions();
  const { currentPath } = useTabs();
  const current = sectionOf(currentPath)?.id;
  const shown = configSections.filter((section) => section.visible(permissions.has, permissions.codes));
  const groups = new Map<string, ConfigSection[]>();
  for (const section of shown) {
    groups.set(section.group, [...(groups.get(section.group) ?? []), section]);
  }
  return (
    <nav aria-label={t('config.navigator')} className="flex flex-col gap-3 p-2" data-testid="config-navigator">
      {permissions.ready && shown.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.home.none')}</p>
      ) : null}
      {[...groups].map(([group, sections]) => (
        <div key={group} role="group" aria-label={t(`config.groups.${group}`)}>
          <h2 className="px-2 text-xs font-semibold uppercase text-wp-text-muted">{t(`config.groups.${group}`)}</h2>
          <ul>
            {sections.map((section) => (
              <li key={section.id}>
                <TabLink
                  to={section.path}
                  className={
                    section.id === current
                      ? 'block rounded bg-wp-accent/15 px-2 py-1 font-medium'
                      : 'block rounded px-2 py-1 hover:bg-wp-accent/10'
                  }
                >
                  <span data-section={section.id} {...(section.id === current ? { 'aria-current': 'page' } : {})}>
                    {t(`config.sections.${section.id}`)}
                  </span>
                </TabLink>
              </li>
            ))}
          </ul>
        </div>
      ))}
    </nav>
  );
}
