import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { Draft, Fix, Problem } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { ObjectUsers } from '../shared/ObjectUsers.tsx';
import { applyPatch, useCodeText } from '../shared/problems.ts';

type Filter = 'all' | 'error' | 'warning';

/** Applies a fix suggestion's JSON Patch to the entry of the problem's object (UIF §6). */
export function FixButton(props: { draft: Draft; problem: Problem; fix: Fix }) {
  const codeText = useCodeText();
  const { api, update } = useDrafts();
  const [error, setError] = useState<unknown>(undefined);
  const { problem, fix, draft } = props;
  const entry = draft.entries.find(
    (candidate) => candidate.ref.type === problem.object?.type && candidate.ref.id === problem.object.id,
  );
  if (fix.patch === null || fix.patch === undefined || entry === undefined) {
    return null;
  }
  const patch = fix.patch;
  const apply = async () => {
    try {
      setError(undefined);
      const current = await api.getEntry(draft.id, entry.entryId);
      const result = await api.setEntry(draft, {
        ref: entry.ref,
        operation: entry.operation,
        baseVersion: entry.baseVersion ?? null,
        content: applyPatch(current.content, patch),
      });
      update(result.draft);
    } catch (failure) {
      setError(failure);
    }
  };
  return (
    <>
      <button type="button" className={buttonClass} onClick={() => void apply()}>
        {codeText(fix.code, fix.args)}
      </button>
      {error === undefined ? null : <PageError error={error} />}
    </>
  );
}

/**
 * The Problems panel (UIF §6): every problem of the active draft grouped by object, filtered by severity; a click
 * opens the object's editor on the field, Fix buttons apply the suggested patches.
 */
export function ValidationPanel(props: { draft: Draft }) {
  const t = useT('app');
  const codeText = useCodeText();
  const { typeOf, requestFocus } = useDrafts();
  const { navigate } = useTabs();
  const [filter, setFilter] = useState<Filter>('all');
  const shown = props.draft.problems.filter((problem) => filter === 'all' || problem.severity === filter);
  const groups = new Map<string, Problem[]>();
  for (const problem of shown) {
    const key =
      problem.object === null || problem.object === undefined ? '' : `${problem.object.type}/${problem.object.id}`;
    groups.set(key, [...(groups.get(key) ?? []), problem]);
  }
  const groupTitle = (problem: Problem) => {
    if (problem.object === null || problem.object === undefined) {
      return t('config.problems.draft');
    }
    const type = typeOf(problem.object.type);
    return `${type === undefined ? problem.object.type : t(type.labelKey)} · ${problem.object.id}`;
  };
  const open = (problem: Problem) => {
    if (problem.object === null || problem.object === undefined) {
      return;
    }
    const type = typeOf(problem.object.type);
    if (type === undefined) {
      return;
    }
    requestFocus(problem.object, problem.path ?? undefined);
    navigate(type.route(problem.object.id));
  };

  return (
    <section
      aria-label={t('config.problems.title')}
      data-testid="validation-panel"
      className="flex max-h-72 flex-col gap-2 overflow-auto border-t border-wp-border p-2 text-sm"
    >
      <header className="flex items-center gap-2">
        <h2 className="font-semibold">{t('config.problems.title')}</h2>
        <div role="radiogroup" aria-label={t('config.problems.filter')} className="flex gap-1">
          {(['all', 'error', 'warning'] as const).map((value) => (
            <button
              key={value}
              type="button"
              role="radio"
              aria-checked={filter === value}
              onClick={() => {
                setFilter(value);
              }}
              className={`${buttonClass} ${filter === value ? 'bg-wp-surface-raised' : ''}`}
            >
              {t(`config.problems.${value}`)}
            </button>
          ))}
        </div>
      </header>
      {shown.length === 0 ? <p className="text-wp-text-muted">{t('config.problems.none')}</p> : null}
      {[...groups.entries()].map(([key, problems]) => (
        <section key={key} data-testid="problem-group" aria-label={groupTitle(problems[0] as Problem)}>
          <h3 className="font-medium">{groupTitle(problems[0] as Problem)}</h3>
          <ul className="flex flex-col gap-1">
            {problems.map((problem, index) => (
              <li
                key={index}
                data-testid="problem-item"
                data-severity={problem.severity}
                className="flex flex-wrap items-center gap-2"
              >
                <span className={problem.severity === 'error' ? 'text-wp-state-alarm-fg' : 'text-wp-state-warning-fg'}>
                  {t(`config.problems.severity.${problem.severity}`)}
                </span>
                <button type="button" className="text-start underline" onClick={() => open(problem)}>
                  {codeText(problem.code, problem.args)}
                </button>
                {problem.fixes.map((fix, fixIndex) => (
                  <FixButton key={fixIndex} draft={props.draft} problem={problem} fix={fix} />
                ))}
                <ObjectUsers args={problem.args} />
              </li>
            ))}
          </ul>
        </section>
      ))}
    </section>
  );
}
