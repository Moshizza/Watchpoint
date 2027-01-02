import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, buttonStyle, Select, Table, TextInput } from '@watchpoint/ui';
import { Plus, TriangleAlert } from 'lucide-react';
import { useState } from 'react';
import type { LocalizedName } from '../shared/configApi.ts';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useObjectSave } from '../forms/useDraftObject.ts';
import { useLocationPaths, useNameText } from '../registry/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { storedName } from '../shared/storedName.ts';
import { usePermission } from '../shared/usePermission.ts';
import { automationType, copyAutomation, listedTriggers } from './automationTypes.ts';
import { isMembers, textOf } from './parts.tsx';
import { useListedAutomations, type ListedAutomation } from './queries.ts';

interface Filters {
  text: string;
  enabled: 'all' | 'on' | 'off';
  kind: string;
}

const keyOf = (automation: ListedAutomation) => textOf(automation.document['key']);
const isOn = (automation: ListedAutomation) => automation.document['enabled'] !== false;
const triggerOf = (automation: ListedAutomation) => {
  const trigger = automation.document['trigger'];
  return isMembers(trigger) ? textOf(trigger['kind']) : '';
};

/** The automations that fit the filters, by name. */
export function filterAutomations(
  list: readonly ListedAutomation[],
  filters: Filters,
  name: (automation: ListedAutomation) => string,
): ListedAutomation[] {
  const text = filters.text.trim().toLocaleLowerCase();
  return list
    .filter(
      (automation) =>
        (name(automation).toLocaleLowerCase().includes(text) || keyOf(automation).toLowerCase().includes(text)) &&
        (filters.enabled === 'all' || isOn(automation) === (filters.enabled === 'on')) &&
        (filters.kind === 'all' || triggerOf(automation) === filters.kind),
    )
    .sort((a, b) => name(a).localeCompare(name(b)));
}

/** `/config/automations` (AUT §9): every automation the caller may see whole, with those that are only in the draft. */
export function AutomationsPage() {
  const t = useT('app');
  const text = useNameText();
  const paths = useLocationPaths();
  const { list, error } = useListedAutomations();
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const canEdit = usePermission('config.automations.edit').allowed;
  const [filters, setFilters] = useState<Filters>({ text: '', enabled: 'all', kind: 'all' });
  const [copyId, setCopyId] = useState(() => crypto.randomUUID());
  const saveCopy = useObjectSave(automationType, copyId);
  const [failure, setFailure] = useState<unknown>(undefined);
  const nameOf = (automation: ListedAutomation) =>
    text(automation.document['name'] as LocalizedName | undefined) || keyOf(automation) || automation.id;
  const shown = filterAutomations(list, filters, nameOf);

  const duplicate = async (automation: ListedAutomation) => {
    setFailure(undefined);
    try {
      await saveCopy(
        copyAutomation(
          automation.document,
          (name) => storedName(t('config.alarms.list.copyName', { name })),
          list.map(keyOf),
        ),
        'create',
        undefined,
      );
      navigate(`/config/automations/${copyId}`);
      setCopyId(crypto.randomUUID());
    } catch (problem) {
      setFailure(problem);
    }
  };

  return (
    <ConfigPage
      path="/config/automations"
      title={t('config.sections.automations')}
      error={error}
      toolbar={
        canEdit ? (
          <>
            <TabLink to="/config/automations/templates" className={buttonStyle()}>
              {t('config.automations.templates.open')}
            </TabLink>
            <Button
              variant="primary"
              icon={<Plus aria-hidden="true" />}
              disabled={draft === undefined}
              onClick={() => {
                navigate(`/config/automations/${crypto.randomUUID()}?new=1`);
              }}
            >
              {t('config.automations.list.new')}
            </Button>
          </>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <TextInput
          aria-label={t('config.automations.list.search')}
          placeholder={t('config.automations.list.search')}
          size="sm"
          className="w-auto!"
          value={filters.text}
          onChange={(event) => {
            setFilters({ ...filters, text: event.target.value });
          }}
        />
        <Select
          aria-label={t('config.automations.list.state')}
          size="sm"
          className="w-auto!"
          value={filters.enabled}
          onChange={(event) => {
            setFilters({ ...filters, enabled: event.target.value as Filters['enabled'] });
          }}
        >
          <option value="all">{t('config.automations.list.all')}</option>
          <option value="on">{t('config.automations.list.on')}</option>
          <option value="off">{t('config.automations.list.off')}</option>
        </Select>
        <Select
          aria-label={t('config.automations.trigger.kind')}
          size="sm"
          className="w-auto!"
          value={filters.kind}
          onChange={(event) => {
            setFilters({ ...filters, kind: event.target.value });
          }}
        >
          <option value="all">{t('config.automations.list.allTriggers')}</option>
          {listedTriggers.map((kind) => (
            <option key={kind} value={kind}>
              {t(`config.automations.trigger.kinds.${kind}`)}
            </option>
          ))}
        </Select>
      </div>
      {failure === undefined ? null : <PageError error={failure} />}
      {shown.length === 0 ? <p className="text-sm text-wp-text-muted">{t('config.automations.list.empty')}</p> : null}
      <Table data-testid="automations-table">
        <thead>
          <tr>
            <th scope="col">{t('config.alarms.general.name')}</th>
            <th scope="col">{t('config.automations.list.state')}</th>
            <th scope="col">{t('config.automations.trigger.kind')}</th>
            <th scope="col">{t('config.automations.general.location')}</th>
            <th scope="col">
              <span className="sr-only">{t('config.alarms.overrides.actions')}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {shown.map((automation) => {
            const kind = triggerOf(automation);
            const place = textOf(automation.document['location']);
            return (
              <tr key={automation.id} data-testid={`automation-${automation.id}`}>
                <td>
                  <TabLink
                    to={`/config/automations/${automation.id}`}
                    className="inline-flex min-h-8 items-center underline"
                  >
                    <DraftLabel objectRef={{ type: automationType, id: automation.id }}>
                      {nameOf(automation)}
                    </DraftLabel>
                  </TabLink>
                  {automation.canRun ? null : (
                    <p className="flex items-start gap-1.5" data-testid="cannot-run">
                      <TriangleAlert className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                      <span>{t('config.automations.list.cannotRun')}</span>
                    </p>
                  )}
                </td>
                <td>{t(isOn(automation) ? 'config.automations.list.on' : 'config.automations.list.off')}</td>
                <td>
                  {(listedTriggers as readonly string[]).includes(kind)
                    ? t(`config.automations.trigger.kinds.${kind}`)
                    : kind}
                </td>
                <td>{place === '' ? t('config.automations.general.site') : (paths.get(place) ?? place)}</td>
                <td>
                  {canEdit ? (
                    <Button
                      size="sm"
                      aria-label={t('config.automations.list.duplicate', { name: nameOf(automation) })}
                      disabled={draft === undefined}
                      onClick={() => void duplicate(automation)}
                    >
                      {t('config.alarms.list.duplicate')}
                    </Button>
                  ) : null}
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
    </ConfigPage>
  );
}
