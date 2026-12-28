import { useT } from '@watchpoint/i18n';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { deletePlan, smartType } from './planStore.ts';
import type { Listed } from './smartApi.ts';
import { forget, usesOf } from './smartSymbols.ts';

/** The smart symbols of the plan and of the site: put one on the plan, or delete it. */
export function SymbolsPanel(props: {
  document: PlanDocument;
  listed: readonly Listed[];
  /** Whether the person may delete one of the site. */
  changesSite: boolean;
  error: unknown;
  /** Nothing can be put onto the plan now. */
  disabled: boolean;
  readOnly: boolean;
  onPut(symbol: string): void;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { api, draft, update } = useDrafts();
  const [deleting, setDeleting] = useState<Listed>();
  const [failure, setFailure] = useState<unknown>();
  const { document, listed, disabled, readOnly } = props;
  const removeOfSite = async (symbol: Listed) => {
    if (draft === undefined) {
      return;
    }
    try {
      setFailure(undefined);
      update(await deletePlan(api, draft.id, symbol.id, smartType));
    } catch (problem) {
      setFailure(problem);
    }
  };
  return (
    <>
      {props.error === undefined ? null : <PageError error={props.error} />}
      {failure === undefined ? null : <PageError error={failure} />}
      {listed.length === 0 ? <p>{t('config.synoptics.smart.none')}</p> : null}
      {(['plan', 'site'] as const).map((of) => {
        const those = listed.filter((one) => one.of === of);
        return those.length === 0 ? null : (
          <section key={of} aria-label={t(`config.synoptics.smart.of.${of}`)} className="flex flex-col gap-1">
            <h2 className="font-medium">{t(`config.synoptics.smart.of.${of}`)}</h2>
            <ul className="flex flex-col gap-1">
              {those.map((one) => {
                const here = usesOf(document, one.id);
                return (
                  <li key={one.id} className="flex flex-col gap-1 rounded border border-wp-border p-2">
                    <span className="truncate" title={one.name}>
                      {one.name}
                    </span>
                    <span className="text-wp-text-muted">
                      {t('config.synoptics.smart.usedHere', { count: here })}
                      {of === 'site' ? ` · ${t('config.synoptics.smart.usedIn', { count: one.plans })}` : ''}
                    </span>
                    <span className="flex gap-1">
                      <button
                        type="button"
                        className={buttonClass}
                        disabled={disabled}
                        aria-label={t('config.synoptics.smart.put', { name: one.name })}
                        onClick={() => {
                          props.onPut(one.id);
                        }}
                      >
                        {t('config.synoptics.smart.putShort')}
                      </button>
                      {of === 'plan' || props.changesSite ? (
                        <button
                          type="button"
                          className={buttonClass}
                          // One that stands on this plan is taken off it first: else it would lose its drawing here.
                          disabled={readOnly || here > 0}
                          aria-label={t('config.synoptics.deleteOf', { name: one.name })}
                          onClick={() => {
                            if (of === 'plan') {
                              props.onChange('symbol', forget(one.id));
                            } else {
                              setDeleting(one);
                            }
                          }}
                        >
                          {t('config.editor.delete')}
                        </button>
                      ) : null}
                    </span>
                  </li>
                );
              })}
            </ul>
          </section>
        );
      })}
      <ConfirmDialog
        open={deleting !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setDeleting(undefined);
          }
        }}
        onConfirm={() => {
          const symbol = deleting;
          setDeleting(undefined);
          if (symbol !== undefined) {
            void removeOfSite(symbol);
          }
        }}
        title={t('config.synoptics.smart.deleteTitle')}
        description={t('config.synoptics.smart.deleteText', {
          name: deleting?.name ?? '',
          count: deleting?.plans ?? 0,
        })}
        confirmLabel={t('config.editor.delete')}
        isDestructive
      />
    </>
  );
}
