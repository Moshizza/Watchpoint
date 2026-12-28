import { useT } from '@watchpoint/i18n';
import { isRecord, str } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { buttonClass } from '../shared/Dialog.tsx';
import type { PlanDocument, PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { mayBeMade, missingSlots, takeApart, type Answers, type SmartSymbol } from './smartSymbols.ts';

export const answersOf = (e: PlanElement): Answers => {
  const parameters = (e as unknown as Readonly<Record<string, unknown>>)['parameters'];
  return isRecord(parameters) ? (parameters as unknown as Answers) : {};
};

/** What is done with the selection as a smart symbol: make one of it, or take one apart; and what an instance lacks. */
export function SmartFields(props: {
  document: PlanDocument;
  selection: readonly string[];
  readOnly: boolean;
  definitionOf(id: string | undefined): SmartSymbol | undefined;
  onMake(): void;
  /** Gives the document as it is after the change. */
  onChange(label: string, command: Command, options: { readonly select: readonly string[] }): PlanDocument | undefined;
}) {
  const t = useT('app');
  const { document, selection, readOnly } = props;
  const [lossy, setLossy] = useState<PlanDocument>();
  const one = selection.length === 1 ? document.elements.find((e) => e.id === selection[0]) : undefined;
  const instance = one?.type === 'smartSymbolInstance' ? one : undefined;
  const symbol = props.definitionOf(str(instance?.definition));
  const missing = instance === undefined || symbol === undefined ? [] : missingSlots(symbol, answersOf(instance));
  const possible = !readOnly && mayBeMade(document, selection);
  return (
    <>
      {instance === undefined ? (
        selection.length === 0 ? null : (
          <button type="button" className={`${buttonClass} self-start`} disabled={!possible} onClick={props.onMake}>
            {t('config.synoptics.smart.makeOf')}
          </button>
        )
      ) : (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          disabled={!possible || symbol === undefined}
          onClick={() => {
            if (symbol !== undefined) {
              const { command, ids, lost } = takeApart(document, instance.id, symbol, () => crypto.randomUUID());
              const after = props.onChange('apart', command, { select: ids });
              setLossy(lost ? after : undefined);
            }
          }}
        >
          {t('config.synoptics.smart.apart')}
        </button>
      )}
      <div role="status">
        {lossy === document ? <p>{t('config.synoptics.smart.apartLost')}</p> : null}
        {missing.length === 0 ? null : (
          <p className="text-wp-state-warning-fg">
            {t('config.synoptics.smart.missing', { names: missing.map(({ name }) => name).join(', ') })}
          </p>
        )}
      </div>
    </>
  );
}
