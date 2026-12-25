import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useNameText } from '../registry/queries.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { useTemplateSummaries } from './queries.ts';
import { templateObjectType } from './reportTypes.ts';

/** `/config/report-templates`: the templates of the site, and the standard ones, which are copied to change them (RPT §8.5). */
export function TemplatesPage() {
  const t = useT('app');
  const text = useNameText();
  const templates = useTemplateSummaries();
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const canEdit = usePermission('config.reports.edit').allowed;
  const create = (copy?: string) => {
    navigate(
      `/config/report-templates/${crypto.randomUUID()}?new=1${copy === undefined ? '' : `&copy=${encodeURIComponent(copy)}`}`,
    );
  };
  return (
    <ConfigPage
      path="/config/report-templates"
      title={t('config.sections.reportTemplates')}
      error={templates.error}
      toolbar={
        canEdit ? (
          <button
            type="button"
            className={buttonClass}
            disabled={draft === undefined}
            onClick={() => {
              create();
            }}
          >
            {t('config.reports.new')}
          </button>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      <table className="text-start text-sm" data-testid="report-templates">
        <thead>
          <tr>
            <th scope="col" className="p-1 text-start">
              {t('config.alarms.general.name')}
            </th>
            <th scope="col" className="p-1 text-start">
              {t('config.reports.key')}
            </th>
            <th scope="col" className="p-1 text-start">
              {t('config.reports.origin')}
            </th>
            <th scope="col" />
          </tr>
        </thead>
        <tbody>
          {(templates.data ?? []).map((template) => (
            <tr key={template.key} className="border-t border-wp-border" data-testid={`template-${template.key}`}>
              <td className="p-1">
                {template.id === null || template.id === undefined ? (
                  text(template.name)
                ) : (
                  <TabLink to={`/config/report-templates/${template.id}`} className="underline">
                    <DraftLabel objectRef={{ type: templateObjectType.type, id: template.id }}>
                      {text(template.name)}
                    </DraftLabel>
                  </TabLink>
                )}
              </td>
              <td className="p-1 font-mono" dir="ltr">
                {template.key}
              </td>
              <td className="p-1">{t(template.standard ? 'config.reports.standard' : 'config.reports.own')}</td>
              <td className="p-1">
                {canEdit ? (
                  <button
                    type="button"
                    className={buttonClass}
                    disabled={draft === undefined}
                    aria-label={t('config.reports.copyOf', { name: text(template.name) })}
                    onClick={() => {
                      create(template.key);
                    }}
                  >
                    {t('config.reports.copy')}
                  </button>
                ) : null}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </ConfigPage>
  );
}
