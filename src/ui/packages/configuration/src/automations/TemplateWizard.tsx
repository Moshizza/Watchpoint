import { useMutation } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useCulture, useT } from '@watchpoint/i18n';
import { useErrorText, useOperation, useTabs } from '@watchpoint/operation';
import { useId, useRef, useState, type ReactNode } from 'react';
import { DurationField } from '../alarms/alarmFields.tsx';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useObjectSave } from '../forms/useDraftObject.ts';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { useNameText, useRegistryApi } from '../registry/queries.ts';
import { useAlarmApi } from '../alarms/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { automationType, type AutomationDocument } from './automationTypes.ts';
import { isMembers, textOf } from './parts.tsx';
import { useIdentities, useListedAutomations, useTemplates } from './queries.ts';
import { cronOf, dailyOf } from './schedule.ts';
import { PeopleLists } from './stepParts.tsx';
import {
  askedNow,
  fillTemplate,
  firstAnswers,
  freeKey,
  kindsAsked,
  missingAnswers,
  type Answers,
  type AutomationTemplate,
  type TemplateAsk,
} from './templates.ts';
import { ProblemList } from './TestPanel.tsx';
import type { TestAnswer } from './trial.ts';

const everyDay = [0, 1, 2, 3, 4, 5, 6];
const secondsOf = (value: unknown) => {
  const parts = /^PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?$/.exec(textOf(value));
  return parts === null ? undefined : Number(parts[1] ?? 0) * 3600 + Number(parts[2] ?? 0) * 60 + Number(parts[3] ?? 0);
};
const recipients = { group: 'groups', user: 'users', contact: 'contacts', roster: 'rosters' } as const;
const audience = { group: 'groups', user: 'users' } as const;

function Labelled(props: { label: string; children(id: string): ReactNode }) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      {props.children(id)}
    </div>
  );
}

/** One question. The pickers offer what the caller may see, as everywhere (AUT §9.1). */
function AskField(props: { ask: TemplateAsk; value: unknown; onChange(value: unknown): void }) {
  const t = useT('app');
  const nameText = useNameText();
  const group = useId();
  const { ask, value, onChange } = props;
  const label = ask.optional ? nameText(ask.label) : `${nameText(ask.label)} *`;
  switch (ask.kind) {
    case 'location':
      return (
        <Labelled label={label}>
          {(id) => (
            <LocationSelect
              id={id}
              value={value as string | undefined}
              empty={t(ask.optional ? 'config.automations.general.site' : 'config.automations.templates.answer')}
              onChange={onChange}
            />
          )}
        </Labelled>
      );
    case 'devices':
      return (
        <div className="flex flex-col gap-1">
          <DevicePick
            label={label}
            value={Array.isArray(value) ? (value as string[]) : []}
            {...(ask.capabilities == null ? {} : { capability: ask.capabilities.join(',') })}
            onChange={onChange}
          />
          {ask.hint == null ? null : <p className="text-xs text-wp-text-muted">{nameText(ask.hint)}</p>}
        </div>
      );
    case 'people':
    case 'audience':
      return (
        <PeopleLists
          label={label}
          testId={`ask-${ask.name}`}
          lists={ask.kind === 'people' ? recipients : audience}
          value={value}
          none={t('config.automations.templates.nobody')}
          onChange={onChange}
        />
      );
    case 'timeOfDay':
      return (
        <Labelled label={label}>
          {(id) => (
            <input
              id={id}
              type="time"
              className={`${fieldClass} self-start`}
              value={dailyOf(textOf(value))?.time ?? ''}
              onChange={(event) => {
                // Emptied while it is typed: the time stays until there is another one.
                if (event.target.value !== '') {
                  onChange(cronOf({ time: event.target.value.slice(0, 5), days: everyDay }));
                }
              }}
            />
          )}
        </Labelled>
      );
    case 'duration': {
      const most = secondsOf(ask.max);
      return (
        <DurationField
          label={label}
          value={textOf(value)}
          {...(most === undefined ? {} : { maxSeconds: most })}
          onChange={(next) => {
            onChange(next ?? undefined);
          }}
        />
      );
    }
    case 'number':
      return (
        <Labelled label={label}>
          {(id) => (
            <input
              id={id}
              type="number"
              className={`${fieldClass} self-start`}
              {...(typeof ask.min === 'number' ? { min: ask.min } : {})}
              {...(typeof ask.max === 'number' ? { max: ask.max } : {})}
              value={typeof value === 'number' ? value : ''}
              onChange={(event) => {
                onChange(event.target.value === '' ? undefined : event.target.valueAsNumber);
              }}
            />
          )}
        </Labelled>
      );
    case 'yesNo':
      return (
        <fieldset className="flex flex-col gap-1">
          <legend className="font-medium">{label}</legend>
          <div className="flex gap-4">
            {[true, false].map((answer) => (
              <label key={String(answer)} className="flex items-center gap-2">
                <input
                  type="radio"
                  name={group}
                  checked={value === answer}
                  onChange={() => {
                    onChange(answer);
                  }}
                />
                {t(answer ? 'config.automations.templates.yes' : 'config.automations.templates.no')}
              </label>
            ))}
          </div>
          {ask.hint == null ? null : <p className="text-xs text-wp-text-muted">{nameText(ask.hint)}</p>}
        </fieldset>
      );
  }
}

/** Makes the document: what the chosen devices can do decides a condition, so their types are read first. */
function useFill(template: AutomationTemplate) {
  const registry = useRegistryApi();
  const alarms = useAlarmApi();
  const { culture } = useCulture();
  return async (answers: Answers): Promise<AutomationDocument> => {
    const capabilities: Record<string, ReadonlySet<string>> = {};
    for (const ask of kindsAsked(template.document)) {
      const devices = await Promise.all(((answers[ask] ?? []) as string[]).map((id) => registry.device(id)));
      const types = new Map(devices.map(({ type }) => [`${type.id}@${String(type.version)}`, type]));
      const definitions = await Promise.all(
        [...types.values()].map((type) => alarms.typeDefinition({ id: type.id, version: String(type.version) })),
      );
      capabilities[ask] = new Set(definitions.flatMap((definition) => Object.keys(definition.capabilities)));
    }
    return fillTemplate(template, answers, capabilities, culture.split('-')[0] ?? 'en');
  };
}

/** What the service says of the automation as if it were switched on: also which right its script user lacks. */
function useCheck(id: string) {
  const { api } = useOperation();
  return useMutation({
    mutationFn: async (document: AutomationDocument): Promise<TestAnswer['problems']> => {
      const trigger = isMembers(document['trigger']) ? document['trigger'] : {};
      const devices = isMembers(trigger['scope']) ? trigger['scope']['devices'] : undefined;
      try {
        const answer = await api.send<TestAnswer>('POST', `/api/v1/automations/${id}/test`, {
          body: { document, steps: {}, trigger: Array.isArray(devices) ? { device: (devices as unknown[])[0] } : {} },
        });
        return answer.body.problems;
      } catch (problem) {
        // Only the start of the test is refused: that is asked after the document was found in order.
        if (
          problem instanceof ApiError &&
          problem.fieldErrors.length > 0 &&
          problem.fieldErrors.every(({ path }) => path.startsWith('/trigger/'))
        ) {
          return [];
        }
        throw problem;
      }
    },
  });
}

function TemplateForm(props: { template: AutomationTemplate; onBack(): void }) {
  const t = useT('app');
  const nameText = useNameText();
  const errorText = useErrorText();
  const { navigate } = useTabs();
  const { draft } = useDrafts();
  const { list } = useListedAutomations();
  const identities = useIdentities();
  const { template } = props;
  const [id] = useState(() => crypto.randomUUID());
  const save = useObjectSave(automationType, id);
  const check = useCheck(id);
  const [answers, setAnswers] = useState<Answers>(() => firstAnswers(template));
  const [name, setName] = useState(() => nameText(template.name));
  const [identity, setIdentity] = useState('');
  const [document, setDocument] = useState<AutomationDocument | undefined>(undefined);
  const [failure, setFailure] = useState<unknown>(undefined);
  const busy = useRef(false);
  const fill = useFill(template);

  const missing = [
    ...(name.trim() === '' ? [t('config.automations.templates.name')] : []),
    ...(identity === '' ? [t('config.automations.templates.identity')] : []),
    ...missingAnswers(template, answers).map((ask) => nameText(ask.label)),
  ];
  const look = async () => {
    if (busy.current) {
      return;
    }
    busy.current = true;
    setFailure(undefined);
    try {
      const filled: AutomationDocument = {
        key: freeKey(
          template.key,
          list.map((one) => textOf(one.document['key'])),
        ),
        name: { default: name.trim(), translations: {} },
        ...(await fill({ ...answers, identity })),
        enabled: false,
      };
      setDocument(filled);
      check.mutate(filled);
    } catch (problem) {
      setFailure(problem);
    } finally {
      busy.current = false;
    }
  };
  const make = async () => {
    if (busy.current || document === undefined) {
      return;
    }
    busy.current = true;
    setFailure(undefined);
    try {
      await save(document, 'create', undefined);
      navigate(`/config/automations/${id}`);
    } catch (problem) {
      setFailure(problem);
    } finally {
      busy.current = false;
    }
  };

  const problems = check.data ?? [];
  const wrong = problems.some((problem) => problem.severity === 'error');
  return (
    <div className="flex max-w-2xl flex-col gap-4 text-sm" data-testid="template-form">
      <h2 className="text-base font-semibold">{nameText(template.name)}</h2>
      <p>{nameText(template.description)}</p>
      {template.notes.length === 0 ? null : (
        <section
          aria-label={t('config.automations.templates.notes')}
          className="rounded border border-wp-border bg-wp-state-warning-bg p-3 text-wp-state-warning-fg"
        >
          <h3 className="font-medium">{t('config.automations.templates.notes')}</h3>
          <ul className="list-disc ps-5">
            {template.notes.map((note) => (
              <li key={note.default}>{nameText(note)}</li>
            ))}
          </ul>
        </section>
      )}
      <p className="text-wp-text-muted">{t('config.automations.templates.rights')}</p>
      {failure === undefined ? null : <PageError error={failure} />}
      {document === undefined ? (
        <>
          <Labelled label={`${t('config.automations.templates.name')} *`}>
            {(field) => (
              <input
                id={field}
                dir="auto"
                className={fieldClass}
                value={name}
                onChange={(event) => {
                  setName(event.target.value);
                }}
              />
            )}
          </Labelled>
          <Labelled label={`${t('config.automations.templates.identity')} *`}>
            {(field) => (
              <select
                id={field}
                className={fieldClass}
                value={identity}
                onChange={(event) => {
                  setIdentity(event.target.value);
                }}
              >
                <option value="">{t('config.automations.templates.answer')}</option>
                {(identities.data ?? []).map((one) => (
                  <option key={one.id} value={one.id}>
                    {one.usable ? one.name : t('config.automations.identity.unusable', { name: one.name })}
                  </option>
                ))}
              </select>
            )}
          </Labelled>
          {identities.isError ? <PageError error={identities.error} /> : null}
          {askedNow(template, answers).map((ask) => (
            <AskField
              key={ask.name}
              ask={ask}
              value={answers[ask.name]}
              onChange={(value) => {
                setAnswers({ ...answers, [ask.name]: value });
              }}
            />
          ))}
          {missing.length === 0 ? null : (
            <p className="text-wp-text-muted">
              {t('config.automations.templates.missing', { names: missing.join(', ') })}
            </p>
          )}
          <div className="flex gap-2">
            <button
              type="button"
              className={primaryButtonClass}
              disabled={missing.length > 0}
              onClick={() => void look()}
            >
              {t('config.automations.templates.check')}
            </button>
            <button type="button" className={buttonClass} onClick={props.onBack}>
              {t('config.automations.templates.back')}
            </button>
          </div>
        </>
      ) : (
        <>
          <div role="status" data-testid="template-check">
            {check.isPending ? (
              <p>{t('config.automations.templates.checking')}</p>
            ) : check.isError ? (
              <p className="text-wp-state-alarm-fg">
                {t('config.automations.templates.unchecked', { reason: errorText(check.error).title })}
              </p>
            ) : problems.length === 0 ? (
              <p>{t('config.automations.templates.good')}</p>
            ) : (
              <>
                <p>{t(`config.automations.templates.${wrong ? 'problems' : 'warnings'}`)}</p>
                <ProblemList problems={problems} document={document} />
              </>
            )}
          </div>
          {draft === undefined ? <p className="text-wp-text-muted">{t('config.editor.needsDraft')}</p> : null}
          <div className="flex gap-2">
            <button
              type="button"
              className={primaryButtonClass}
              disabled={draft === undefined || check.isPending}
              onClick={() => void make()}
            >
              {t('config.automations.templates.make')}
            </button>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setDocument(undefined);
              }}
            >
              {t('config.automations.templates.again')}
            </button>
          </div>
        </>
      )}
    </div>
  );
}

/** `/config/automations/templates` (AUT §9.1): an automation made from a template, in the draft and switched off. */
export function AutomationTemplatesPage() {
  const t = useT('app');
  const nameText = useNameText();
  const canEdit = usePermission('config.automations.edit').allowed;
  const templates = useTemplates(canEdit);
  const [chosen, setChosen] = useState<AutomationTemplate | undefined>(undefined);
  return (
    <ConfigPage path="/config/automations" title={t('config.automations.templates.title')} error={templates.error}>
      {!canEdit ? (
        <p role="alert">{t('config.forbidden')}</p>
      ) : chosen !== undefined ? (
        <TemplateForm
          key={chosen.key}
          template={chosen}
          onBack={() => {
            setChosen(undefined);
          }}
        />
      ) : templates.data?.length === 0 ? (
        <p>{t('config.automations.templates.none')}</p>
      ) : (
        <ul className="grid gap-3 md:grid-cols-2" data-testid="templates">
          {(templates.data ?? []).map((template) => (
            <li key={template.key} className="flex flex-col gap-2 rounded border border-wp-border p-3 text-sm">
              <h2 className="font-medium">{nameText(template.name)}</h2>
              <p className="flex-1">{nameText(template.description)}</p>
              <button
                type="button"
                className={`${buttonClass} self-start`}
                aria-label={`${t('config.automations.templates.choose')}: ${nameText(template.name)}`}
                onClick={() => {
                  setChosen(template);
                }}
              >
                {t('config.automations.templates.choose')}
              </button>
            </li>
          ))}
        </ul>
      )}
    </ConfigPage>
  );
}
