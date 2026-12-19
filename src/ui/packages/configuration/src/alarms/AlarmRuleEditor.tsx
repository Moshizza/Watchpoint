import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { useEffect, useMemo } from 'react';
import { useParams } from 'react-router';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { CheckField, fieldClass, NameField } from '../registry/fields.tsx';
import type { RuleScope, RuleTrigger } from './alarmApi.ts';
import { AlarmField, EditorSection } from './alarmFields.tsx';
import { newRuleDocument, ruleObjectType } from './alarmTypes.ts';
import { CelEditor } from './CelEditor.tsx';
import { OverridesEditor } from './OverridesEditor.tsx';
import { usePriorityBands, useProcedureRecords, useScopeModel, useScopePreview, useUserGroups } from './queries.ts';
import {
  ActionsEditor,
  AudienceEditor,
  EscalationEditor,
  LifecycleSection,
  member,
  PriorityField,
  ProcedurePicker,
  setDocumentMember,
} from './RuleSections.tsx';
import { ScopeBuilder } from './ScopeBuilder.tsx';
import { ruleEnvironment, TriggerEditor } from './TriggerEditor.tsx';

/** The parts of the rule form: one section per concern (UIF §9 AlarmRuleEditor). */
function RuleForm(props: { parts: EditorParts; id: string; isNew: boolean }) {
  const t = useT('app');
  const { parts } = props;
  const bands = usePriorityBands();
  const groups = useUserGroups() ?? [];
  const procedures = useProcedureRecords().data ?? [];
  const canEdit = usePermission('config.alarms.edit').allowed;
  const scope = member<RuleScope>(parts, 'scope') ?? {};
  const model = useScopeModel(scope);
  const env = useMemo(() => ruleEnvironment(model.types), [model.types]);
  const sample = useScopePreview(scope).data?.sample;
  const trigger = member<RuleTrigger>(parts, 'trigger');

  // A new rule starts from a complete document (state trigger, default lifecycle) the user fills in.
  const empty = Object.keys(parts.value).length === 0;
  useEffect(() => {
    if (props.isNew && empty) {
      parts.setValue(newRuleDocument() as unknown as Record<string, unknown>);
    }
    // Only an empty new document is filled.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [props.isNew, empty]);

  return (
    <div className="flex flex-col gap-4">
      <EditorSection title={t('config.alarms.sections.general')} testId="rule-general">
        <AlarmField label={t('config.alarms.general.key')} pointer="/key" parts={parts}>
          {(id) => (
            <input
              id={id}
              className={fieldClass}
              value={member<string>(parts, 'key') ?? ''}
              onChange={(event) => {
                setDocumentMember(parts, 'key', event.target.value);
              }}
            />
          )}
        </AlarmField>
        <NameField parts={parts} label={t('config.alarms.general.name')} />
        <AlarmField label={t('config.alarms.general.description')} pointer="/descriptionKeyOrText" parts={parts}>
          {(id) => (
            <textarea
              id={id}
              className={fieldClass}
              value={member<string>(parts, 'descriptionKeyOrText') ?? ''}
              onChange={(event) => {
                setDocumentMember(parts, 'descriptionKeyOrText', event.target.value === '' ? null : event.target.value);
              }}
            />
          )}
        </AlarmField>
        <PriorityField
          id="field-priority"
          label={t('config.alarms.general.priority')}
          value={member<number>(parts, 'priority')}
          bands={bands}
          messages={parts.messagesAt('/priority')}
          disabled={parts.readOnly}
          onChange={(priority) => {
            setDocumentMember(parts, 'priority', priority);
          }}
        />
        <CheckField parts={parts} name="enabled" label={t('config.alarms.general.enabled')} fallback />
        <AlarmField label={t('config.alarms.general.activeCalendar')} pointer="/activeCalendar" parts={parts}>
          {(id) => (
            <input
              id={id}
              className={fieldClass}
              value={member<string>(parts, 'activeCalendar') ?? ''}
              onChange={(event) => {
                setDocumentMember(parts, 'activeCalendar', event.target.value === '' ? null : event.target.value);
              }}
            />
          )}
        </AlarmField>
        <CheckField
          parts={parts}
          name="activeCalendarInverted"
          label={t('config.alarms.general.activeCalendarInverted')}
          fallback={false}
        />
        <CheckField
          parts={parts}
          name="evaluateInMaintenance"
          label={t('config.alarms.general.evaluateInMaintenance')}
          fallback={false}
        />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.scope')} testId="rule-scope">
        <ScopeBuilder
          value={scope}
          readOnly={parts.readOnly}
          onChange={(next) => {
            setDocumentMember(parts, 'scope', next);
          }}
        />
        <FieldProblems messages={parts.messagesUnder('/scope')} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.trigger')} testId="rule-trigger">
        {trigger === undefined ? null : (
          <TriggerEditor
            value={trigger}
            env={env}
            events={model.events}
            disabled={parts.readOnly}
            {...(sample === undefined ? {} : { testDevices: sample })}
            onChange={(next) => {
              setDocumentMember(parts, 'trigger', next);
            }}
          />
        )}
        <FieldProblems messages={parts.messagesUnder('/trigger')} id="trigger-problems" />
        <CelEditor
          label={t('config.alarms.trigger.extraCondition')}
          value={member<string>(parts, 'condition') ?? ''}
          env={env}
          expected="bool"
          readOnly={parts.readOnly}
          testId="extra-condition"
          onChange={(condition) => {
            setDocumentMember(parts, 'condition', condition.trim() === '' ? null : condition);
          }}
        />
        <FieldProblems messages={parts.messagesAt('/condition')} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.lifecycle')} testId="rule-lifecycle">
        <LifecycleSection parts={parts} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.escalation')} testId="rule-escalation">
        <EscalationEditor parts={parts} groups={groups} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.actions')} testId="rule-actions">
        <ActionsEditor parts={parts} groups={groups} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.audience')} testId="rule-audience">
        <AudienceEditor parts={parts} groups={groups} />
        <ProcedurePicker parts={parts} procedures={procedures} />
      </EditorSection>
      <EditorSection title={t('config.alarms.sections.overrides')} testId="rule-overrides">
        <OverridesEditor ruleId={props.id} procedures={procedures} canEdit={canEdit && !parts.readOnly} />
      </EditorSection>
    </div>
  );
}

/**
 * `/config/alarm-rules/:id` (UIF §9 AlarmRuleEditor): general fields, scope with live device count, trigger (builder
 * or CEL), lifecycle, escalation, actions, audience, procedure, overrides. Saved as an `alarms.rule` entry of the
 * active draft (with the server's compile problems on the fields) or as a quick edit. `?new=1` creates.
 */
export function AlarmRuleEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const isNew = new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1';
  const canEdit = usePermission('config.alarms.edit').allowed;
  return (
    <ObjectEditor
      objectType={ruleObjectType}
      id={id}
      title={t('config.alarms.types.rule')}
      isNew={isNew}
      readOnly={!canEdit}
    >
      {(parts) => <RuleForm parts={parts} id={id} isNew={isNew} />}
    </ObjectEditor>
  );
}
