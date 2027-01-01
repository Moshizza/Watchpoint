import { useCulture, useT } from '@watchpoint/i18n';
import { useTypesText } from '@watchpoint/operation';
import { pick, type Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { Caution } from '../shared/Refusal.tsx';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { AddDialog } from './AddDialog.tsx';
import { LanguageFields, written } from './LanguageFields.tsx';
import { useLinked } from './smartApi.ts';
import { answersFrom, missingSlots, type Answers, type Slot, type SmartSymbol } from './smartSymbols.ts';
import { useDevice } from './useBoundDevice.ts';

/** One slot for a device; its type is a condition of the symbol, which one that is there already may not meet. */
function DeviceSlot(props: { slot: Slot; value: string; guessed: boolean; onChange(device: string): void }) {
  const t = useT('app');
  const nameOf = useTypesText();
  const { slot, value } = props;
  const types = slot.types ?? [];
  const found = useDevice(value === '' ? undefined : value).data;
  const [only] = types;
  return (
    <div className="flex flex-col gap-1" data-slot={slot.name}>
      <DevicePick
        label={`${slot.name} *`}
        {...(only === undefined || types.length > 1 ? {} : { type: only })}
        value={value === '' ? [] : [value]}
        onChange={(ids) => {
          props.onChange(ids.at(-1) ?? '');
        }}
      />
      {props.guessed ? (
        <div role="status">
          <Caution>{t('config.synoptics.smart.filledByItself')}</Caution>
        </div>
      ) : null}
      {found !== undefined && types.length > 0 && !types.includes(found.type.id) ? (
        <div role="status">
          <Caution>
            {t('config.synoptics.smart.otherType', {
              types: types.map((type) => nameOf(`types.${type}.name`, type)).join(', '),
            })}
          </Caution>
        </div>
      ) : null}
    </div>
  );
}

/**
 * Asks what stands in the slots of a smart symbol (spec SYN §10). A device brings what is linked to it, where only one
 * thing fits; that is marked, and what the person said themselves is never changed.
 */
export function SlotsDialog(props: {
  symbol: SmartSymbol;
  /** What an instance has already. */
  initial?: Answers | undefined;
  /** What was dropped. */
  device?: string | undefined;
  disabled: boolean;
  onConfirm(answers: Answers): void;
  onClose(): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const { symbol, initial, disabled } = props;
  const [said, setSaid] = useState<Answers>(initial ?? {});
  const [source, setSource] = useState(props.device);
  const linked = useLinked(source);
  const guesses = linked.data === undefined ? {} : answersFrom(symbol, linked.data.own, linked.data.linked);
  const taken = new Set(Object.values(said));
  const guessed = Object.fromEntries(
    Object.entries(guesses).filter(([name, value]) => said[name] === undefined && !taken.has(value)),
  );
  const answers: Answers = { ...guessed, ...said };
  const missing = missingSlots(symbol, answers);
  const say = (name: string, value: string | Text) => {
    setSaid({ ...said, [name]: value });
  };
  return (
    <AddDialog
      title={t(initial === undefined ? 'config.synoptics.smart.put' : 'config.synoptics.smart.change', {
        name: pick(symbol.name, culture),
      })}
      confirm={initial === undefined ? undefined : t('config.synoptics.apply')}
      // Not while something may still fill a slot by itself.
      ready={missing.length === 0 && !linked.isLoading}
      disabled={disabled}
      onClose={props.onClose}
      onSubmit={() => {
        props.onConfirm(
          Object.fromEntries(
            symbol.parameters.flatMap(({ name }) => {
              const answer = answers[name];
              return answer === undefined ? [] : [[name, typeof answer === 'string' ? answer : written(answer)]];
            }),
          ),
        );
      }}
    >
      {symbol.parameters.length === 0 ? <p>{t('config.synoptics.smart.noSlots')}</p> : null}
      {symbol.parameters.map((slot) => {
        const answer = answers[slot.name];
        return slot.kind === 'device' ? (
          <DeviceSlot
            key={slot.name}
            slot={slot}
            value={typeof answer === 'string' ? answer : ''}
            // What was dropped is what the person chose.
            guessed={guessed[slot.name] !== undefined && answer !== props.device}
            onChange={(device) => {
              say(slot.name, device);
              if (device !== '') {
                setSource(device);
              }
            }}
          />
        ) : (
          <fieldset key={slot.name} className="flex flex-col gap-1" data-slot={slot.name}>
            <legend className="mb-1 font-semibold">{`${slot.name} *`}</legend>
            <LanguageFields
              value={typeof answer === 'object' ? answer : {}}
              label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
              onChange={(text) => {
                say(slot.name, text);
              }}
            />
          </fieldset>
        );
      })}
      {linked.isError ? <PageError error={linked.error} /> : null}
      {missing.length === 0 ? null : (
        <p role="status" className="text-wp-text-muted">
          {t('config.synoptics.smart.missing', { names: missing.map(({ name }) => name).join(', ') })}
        </p>
      )}
    </AddDialog>
  );
}
