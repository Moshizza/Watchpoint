import { useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, Select, Table, TextInput } from '@watchpoint/ui';
import { Plus, Search, TriangleAlert } from 'lucide-react';
import { useMemo, useState } from 'react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useObjectSave } from '../forms/useDraftObject.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { storedName } from '../shared/storedName.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useLocationPaths, useNameText, useTagRecords } from '../registry/queries.ts';
import { bandOf, documentOf, triggerKinds, type AlarmRuleRecord, type TriggerKind } from './alarmApi.ts';
import { alarmTypes, duplicateRule } from './alarmTypes.ts';
import {
  alarmKeys,
  useExpressionText,
  useOverrideRecords,
  usePriorityBands,
  useProcedureRecords,
  useRuleProblems,
  useRuleRecords,
  useScopeModel,
} from './queries.ts';
import { useBandText } from './RuleSections.tsx';
import { scopeSummary, triggerSummary } from './summary.ts';
import { ruleEnvironment } from './TriggerEditor.tsx';

/** Filters of the rules list. */
interface RuleFilters {
  text: string;
  enabled: 'all' | 'on' | 'off';
  kind: TriggerKind | 'all';
}

/** The rules matching the filters (name, key, enabled state, trigger kind). */
export function filterRules(
  rules: readonly AlarmRuleRecord[],
  filters: RuleFilters,
  name: (rule: AlarmRuleRecord) => string,
): AlarmRuleRecord[] {
  const text = filters.text.trim().toLocaleLowerCase();
  return rules.filter(
    (rule) =>
      (text === '' || name(rule).toLocaleLowerCase().includes(text) || rule.key.toLowerCase().includes(text)) &&
      (filters.enabled === 'all' || (rule.enabled !== false) === (filters.enabled === 'on')) &&
      (filters.kind === 'all' || rule.trigger.type === filters.kind),
  );
}

/**
 * `/config/alarm-rules` (UIF §9 AlarmRulesList): name, trigger summary (translated sentence), scope summary,
 * priority with its band, enabled, procedure, number of overrides; filters; create and duplicate (a `create` entry
 * of the active draft, then the copy's editor).
 */
export function AlarmRulesPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const tTypes = useT('types');
  const exprText = useExpressionText();
  const text = useNameText();
  const rules = useRuleRecords();
  const overrides = useOverrideRecords().data ?? [];
  const procedures = useProcedureRecords().data ?? [];
  const bands = usePriorityBands();
  const bandText = useBandText();
  const paths = useLocationPaths();
  const tagNames = new Map((useTagRecords().data ?? []).map((tag) => [tag.id, text(tag.name)]));
  const model = useScopeModel({});
  const env = useMemo(() => ruleEnvironment(model.types), [model.types]);
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
  const canEdit = usePermission('config.alarms.edit').allowed;
  const [filters, setFilters] = useState<RuleFilters>({ text: '', enabled: 'all', kind: 'all' });
  const [copyId, setCopyId] = useState(() => crypto.randomUUID());
  const saveCopy = useObjectSave(alarmTypes.rule, copyId);
  const [error, setError] = useState<unknown>(undefined);
  const faults = useRuleProblems().data;
  const tErrors = useT('errors');
  const list = filterRules(rules.data ?? [], filters, (rule) => text(rule.name));
  const typeName = (id: string) => {
    const name = tTypes(`types.${id}.name`);
    return name.startsWith('⟦') || name.endsWith(`${id}.name`) ? id : name;
  };
  const duplicate = async (rule: AlarmRuleRecord) => {
    setError(undefined);
    try {
      const copy = duplicateRule(
        documentOf(rule),
        (name) => storedName(t('config.alarms.list.copyName', { name })),
        (rules.data ?? []).map((candidate) => candidate.key),
      );
      await saveCopy(copy as unknown as Record<string, unknown>, 'create', undefined);
      await queryClient.invalidateQueries({ queryKey: alarmKeys.rules });
      navigate(`/config/alarm-rules/${copyId}`);
      setCopyId(crypto.randomUUID());
    } catch (failure) {
      setError(failure);
    }
  };
  return (
    <ConfigPage
      path="/config/alarm-rules"
      title={t('config.sections.alarmRules')}
      error={rules.error}
      toolbar={
        canEdit ? (
          <Button
            variant="primary"
            icon={<Plus aria-hidden="true" />}
            disabled={draft === undefined}
            onClick={() => {
              navigate(`/config/alarm-rules/${crypto.randomUUID()}?new=1`);
            }}
          >
            {t('config.alarms.list.new')}
          </Button>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      <div className="flex flex-wrap items-center gap-2 text-sm" data-testid="rule-filters">
        <TextInput
          aria-label={t('config.alarms.list.search')}
          before={<Search aria-hidden="true" />}
          placeholder={t('config.alarms.list.search')}
          size="sm"
          className="w-auto!"
          value={filters.text}
          onChange={(event) => {
            setFilters({ ...filters, text: event.target.value });
          }}
        />
        <Select
          aria-label={t('config.alarms.list.enabledFilter')}
          size="sm"
          className="w-auto!"
          value={filters.enabled}
          onChange={(event) => {
            setFilters({ ...filters, enabled: event.target.value as RuleFilters['enabled'] });
          }}
        >
          <option value="all">{t('config.alarms.list.all')}</option>
          <option value="on">{t('config.alarms.list.enabledOnly')}</option>
          <option value="off">{t('config.alarms.list.disabledOnly')}</option>
        </Select>
        <Select
          aria-label={t('config.alarms.list.kindFilter')}
          size="sm"
          className="w-auto!"
          value={filters.kind}
          onChange={(event) => {
            setFilters({ ...filters, kind: event.target.value as RuleFilters['kind'] });
          }}
        >
          <option value="all">{t('config.alarms.list.allKinds')}</option>
          {triggerKinds.map((kind) => (
            <option key={kind} value={kind}>
              {t(`config.alarms.trigger.kinds.${kind}`)}
            </option>
          ))}
        </Select>
      </div>
      {error === undefined ? null : <PageError error={error} />}
      <Table data-testid="rules-table">
        <thead>
          <tr>
            <th scope="col">{t('config.alarms.general.name')}</th>
            <th scope="col">{t('config.alarms.list.trigger')}</th>
            <th scope="col">{t('config.alarms.list.scope')}</th>
            <th scope="col">{t('config.alarms.general.priority')}</th>
            <th scope="col">{t('config.alarms.general.enabled')}</th>
            <th scope="col">{t('config.alarms.procedure')}</th>
            <th scope="col">{t('config.alarms.list.overrides')}</th>
            <th scope="col">
              <span className="sr-only">{t('config.alarms.overrides.actions')}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {list.map((rule) => (
            <tr key={rule.id} data-testid={`rule-${rule.id}`}>
              <td>
                <TabLink to={`/config/alarm-rules/${rule.id}`} className="inline-flex min-h-8 items-center underline">
                  <DraftLabel objectRef={{ type: alarmTypes.rule, id: rule.id }}>{text(rule.name)}</DraftLabel>
                </TabLink>
                {faults
                  ?.find((fault) => fault.rule === rule.id)
                  ?.problems.map((problem) => (
                    <p
                      key={`${problem.code}${problem.path}`}
                      className="flex items-start gap-1.5"
                      data-testid="rule-problem"
                    >
                      <TriangleAlert className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                      <span>{tErrors(problem.code, problem.args)}</span>
                    </p>
                  ))}
              </td>
              <td data-testid="rule-trigger">{triggerSummary(rule.trigger, env, exprText, t, culture)}</td>
              <td data-testid="rule-scope">
                {scopeSummary(
                  rule.scope,
                  {
                    type: typeName,
                    category: (id) => t(`config.alarms.categories.${id}`),
                    location: (id) => paths.get(id) ?? id,
                    tag: (id) => tagNames.get(id) ?? id,
                  },
                  t,
                )}
              </td>
              <td>
                {rule.priority} {bandText(bandOf(rule.priority, bands))}
              </td>
              <td>{t(rule.enabled === false ? 'config.alarms.list.no' : 'config.alarms.list.yes')}</td>
              <td>{text(procedures.find((procedure) => procedure.id === rule.procedure)?.name)}</td>
              <td data-testid="rule-overrides">{overrides.filter((candidate) => candidate.rule === rule.id).length}</td>
              <td>
                {canEdit ? (
                  <Button size="sm" disabled={draft === undefined} onClick={() => void duplicate(rule)}>
                    {t('config.alarms.list.duplicate')}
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
