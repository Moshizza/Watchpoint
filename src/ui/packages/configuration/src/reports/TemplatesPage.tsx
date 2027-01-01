import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, Table } from '@watchpoint/ui';
import { Plus } from 'lucide-react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useNameText } from '../registry/queries.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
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
          <Button
            variant="primary"
            icon={<Plus aria-hidden="true" />}
            disabled={draft === undefined}
            onClick={() => {
              create();
            }}
          >
            {t('config.reports.new')}
          </Button>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      <Table className="text-start" data-testid="report-templates">
        <thead>
          <tr>
            <th scope="col">{t('config.alarms.general.name')}</th>
            <th scope="col">{t('config.reports.key')}</th>
            <th scope="col">{t('config.reports.origin')}</th>
            <th scope="col" />
          </tr>
        </thead>
        <tbody>
          {(templates.data ?? []).map((template) => (
            <tr key={template.key} data-testid={`template-${template.key}`}>
              <td>
                {template.id === null || template.id === undefined ? (
                  text(template.name)
                ) : (
                  <TabLink
                    to={`/config/report-templates/${template.id}`}
                    className="inline-flex min-h-8 items-center underline"
                  >
                    <DraftLabel objectRef={{ type: templateObjectType.type, id: template.id }}>
                      {text(template.name)}
                    </DraftLabel>
                  </TabLink>
                )}
              </td>
              <td className="font-mono" dir="ltr">
                {template.key}
              </td>
              <td>{t(template.standard ? 'config.reports.standard' : 'config.reports.own')}</td>
              <td>
                {canEdit ? (
                  <Button
                    size="sm"
                    disabled={draft === undefined}
                    aria-label={t('config.reports.copyOf', { name: text(template.name) })}
                    onClick={() => {
                      create(template.key);
                    }}
                  >
                    {t('config.reports.copy')}
                  </Button>
                ) : null}
              </td>
            </tr>
          ))}
        </tbody>
      </Table>
    </ConfigPage>
  );
}
