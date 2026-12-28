import { useQueries } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useTypesText } from '@watchpoint/operation';
import { pick, type Text } from '@watchpoint/operation/synoptics';
import { useId, useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useRegistryApi } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { AddDialog } from './AddDialog.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import { keepSymbol } from './planStore.ts';
import { useSymbolOf, type Listed } from './smartApi.ts';
import {
  candidatesOf,
  contentOf,
  definitionOf,
  freeSlotName,
  knownSlots,
  mostParts,
  mostSlots,
  replaceBy,
  usesOf,
  wrongName,
  type Loss,
} from './smartSymbols.ts';

/** What has a text of its own; the rest is called something else that is set. */
const named = ['showLabel', 'onClick', 'weight', 'align', 'minZoom', 'maxZoom', 'label', 'prefix', 'suffix'];
const own = ['appearance', 'visibleWhen', 'symbol', 'format'];

/** What the symbol cannot hold, by kind of element: said before, so that nothing goes unseen. */
function Losses({ losses }: { losses: readonly Loss[] }) {
  const t = useT('app');
  if (losses.length === 0) {
    return null;
  }
  const lines = new Set(
    losses.map(({ type, field }) => {
      const element = t(`config.synoptics.types.${type}`);
      return field === undefined
        ? t('config.synoptics.smart.lost.whole', { element })
        : `${element}: ${
            named.includes(field)
              ? t(`config.synoptics.properties.${field}`)
              : t(`config.synoptics.smart.lost.${own.includes(field) ? field : 'other'}`)
          }`;
    }),
  );
  return (
    <section
      aria-label={t('config.synoptics.smart.lost.title')}
      className="rounded border border-wp-border bg-wp-state-warning-bg p-2 text-wp-state-warning-fg"
    >
      <h3 className="font-medium">{t('config.synoptics.smart.lost.title')}</h3>
      <ul className="list-disc ps-5">
        {[...lines].map((line) => (
          <li key={line}>{line}</li>
        ))}
      </ul>
    </section>
  );
}

/** Makes a smart symbol of what is selected, and puts an instance of it there (spec SYN §10). */
export function MakeSymbolDialog(props: {
  document: PlanDocument;
  selection: readonly string[];
  listed: readonly Listed[];
  /** Whether the person may write into the library of the site. */
  changesSite: boolean;
  disabled: boolean;
  onMake(command: Command, instance: string): void;
  onClose(): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const typeName = useTypesText();
  const registry = useRegistryApi();
  const { api, draft, update } = useDrafts();
  const id = useId();
  const { document, selection, disabled } = props;
  const [name, setName] = useState<Text>();
  const [of, setOf] = useState<Listed['of']>('plan');
  /** The symbol that is made again; without one it is a new one. */
  const [again, setAgain] = useState<string>();
  const [names, setNames] = useState<ReadonlyMap<number, string>>(new Map());
  const [anyType, setAnyType] = useState<ReadonlySet<number>>(new Set());
  const [texts, setTexts] = useState<ReadonlySet<number>>(new Set());
  const [failure, setFailure] = useState<unknown>();
  const [busy, setBusy] = useState(false);
  const before = useSymbolOf(document, again);
  const chosen = props.listed.find((one) => one.id === again);

  const content = contentOf(document, selection);
  const candidates = candidatesOf(content.parts);
  const devices = useQueries({
    queries: candidates.map(({ kind, value }) => ({
      queryKey: ['config', 'synoptics', 'device', value],
      enabled: kind === 'device',
      retry: false,
      queryFn: () => registry.device(value as string),
    })),
  });
  const reading = devices.some((device) => device.isLoading) || (again !== undefined && before.symbol === undefined);
  // A text that stood in a slot of the symbol stands in one again.
  const known = knownSlots(
    candidates.map(({ kind }, i) => ({ kind, type: devices[i]?.data?.type.id })),
    before.symbol,
  );
  const isSlot = (i: number) => candidates[i]?.kind === 'device' || texts.has(i) !== (known[i] !== undefined);
  // What is proposed does not change while another name is written.
  const taken = new Set(known.flatMap((one) => one?.name.toLowerCase() ?? []));
  const slotNames = candidates.map(({ kind }, i) => {
    if (!isSlot(i)) {
      return '';
    }
    const proposed =
      known[i]?.name ?? freeSlotName(kind === 'text' ? 'text' : (devices[i]?.data?.type.id ?? 'device'), taken);
    taken.add(proposed.toLowerCase());
    return names.get(i) ?? proposed;
  });
  const used = slotNames.filter((_, i) => isSlot(i));
  const full = name ?? before.symbol?.name ?? {};
  const refused =
    content.parts.length === 0
      ? t('config.synoptics.smart.refused.empty')
      : content.parts.length > mostParts
        ? t('config.synoptics.smart.refused.parts', { most: mostParts })
        : used.length > mostSlots
          ? t('config.synoptics.smart.refused.slots', { most: mostSlots })
          : undefined;
  const wrong = used.some((one) => wrongName(one, used) !== undefined);

  const make = async () => {
    const symbol = again ?? crypto.randomUUID();
    const slots = candidates.flatMap((candidate, i) => {
      const type = devices[i]?.data?.type.id;
      const types = candidate.kind === 'device' && type !== undefined && !anyType.has(i) ? { types: [type] } : {};
      return isSlot(i) ? [{ candidate, slot: { name: slotNames[i] ?? '', kind: candidate.kind, ...types } }] : [];
    });
    const definition = definitionOf(symbol, written(full), content, slots);
    const answers = Object.fromEntries(slots.map(({ candidate, slot }) => [slot.name, candidate.value]));
    const instance = crypto.randomUUID();
    if (of === 'site') {
      if (draft === undefined) {
        return;
      }
      setBusy(true);
      try {
        // First the symbol: a plan never names one that is not there.
        update(await keepSymbol(api, draft.id, symbol, definition));
      } catch (problem) {
        setFailure(problem);
        setBusy(false);
        return;
      }
    }
    props.onMake(
      replaceBy(selection, instance, symbol, answers, content.at, of === 'plan' ? definition : undefined),
      instance,
    );
  };

  const toggle = (set: ReadonlySet<number>, i: number) => {
    const next = new Set(set);
    if (!next.delete(i)) {
      next.add(i);
    }
    return next;
  };
  return (
    <AddDialog
      title={t('config.synoptics.smart.make')}
      confirm={t(again === undefined ? 'config.synoptics.smart.makeIt' : 'config.synoptics.smart.makeAgain')}
      ready={!busy && !reading && refused === undefined && !wrong && isWritten(full)}
      disabled={disabled}
      onClose={props.onClose}
      onSubmit={() => void make()}
    >
      {refused === undefined ? null : <p role="alert">{refused}</p>}
      <Losses losses={content.losses} />
      <fieldset className="flex flex-col gap-1">
        <legend className="font-medium">{t('config.synoptics.smart.keptIn')}</legend>
        {(props.changesSite ? (['plan', 'site'] as const) : (['plan'] as const)).map((one) => (
          <label key={one} className="flex items-center gap-2">
            <input
              type="radio"
              name={`${id}-of`}
              checked={of === one}
              onChange={() => {
                setOf(one);
                setAgain(undefined);
              }}
            />
            {t(`config.synoptics.smart.of.${one}`)}
          </label>
        ))}
        {of === 'site' ? <p className="text-wp-text-muted">{t('config.synoptics.smart.siteHint')}</p> : null}
      </fieldset>
      <label className="flex flex-col gap-1">
        {t('config.synoptics.smart.inPlaceOf')}
        <select
          className={fieldClass}
          value={again ?? ''}
          onChange={(event) => {
            setAgain(event.target.value === '' ? undefined : event.target.value);
            setNames(new Map());
            setTexts(new Set());
          }}
        >
          <option value="">{t('config.synoptics.smart.newOne')}</option>
          {props.listed
            .filter((one) => one.of === of)
            .map((one) => (
              <option key={one.id} value={one.id}>
                {one.name}
              </option>
            ))}
        </select>
      </label>
      {chosen === undefined ? null : (
        <p role="status" className="text-wp-state-warning-fg">
          {chosen.of === 'site'
            ? t('config.synoptics.smart.changesPlans', { count: chosen.plans })
            : t('config.synoptics.smart.changesHere', { count: usesOf(document, chosen.id) })}
        </p>
      )}
      <LanguageFields value={full} label={(language) => t(`config.synoptics.nameIn.${language}`)} onChange={setName} />
      {candidates.length === 0 ? null : (
        <fieldset className="flex flex-col gap-2" data-testid="slots">
          <legend className="font-medium">{t('config.synoptics.smart.slots')}</legend>
          <p className="text-wp-text-muted">{t('config.synoptics.smart.slotsHint')}</p>
          {candidates.map(({ kind, value }, i) => {
            const device = devices[i]?.data;
            const what =
              kind === 'text'
                ? pick(value as Text, culture)
                : (device?.displayName ?? t('config.synoptics.smart.unknownDevice'));
            const slot = slotNames[i] ?? '';
            const why = isSlot(i) ? wrongName(slot, used) : undefined;
            return (
              <div key={i} className="flex flex-col gap-1 rounded border border-wp-border p-2">
                {kind === 'device' ? (
                  <span>{what}</span>
                ) : (
                  <label className="flex items-center gap-2">
                    <input
                      type="checkbox"
                      checked={isSlot(i)}
                      onChange={() => {
                        setTexts(toggle(texts, i));
                      }}
                    />
                    {t('config.synoptics.smart.asSlot', { text: what })}
                  </label>
                )}
                {isSlot(i) ? (
                  <label className="flex flex-col gap-1">
                    {t('config.synoptics.smart.slotName', { what })}
                    <input
                      dir="ltr"
                      className={fieldClass}
                      value={slot}
                      aria-invalid={why !== undefined}
                      onChange={(event) => {
                        setNames(new Map([...names, [i, event.target.value]]));
                      }}
                    />
                  </label>
                ) : null}
                {isSlot(i) && known[i]?.unsure === true ? (
                  <p role="status" className="text-wp-state-warning-fg">
                    {t('config.synoptics.smart.sameAsBefore')}
                  </p>
                ) : null}
                {why === undefined ? null : (
                  <p role="status" className="text-wp-state-alarm-fg">
                    {t(`config.synoptics.smart.wrongName.${why}`)}
                  </p>
                )}
                {device === undefined ? null : (
                  <label className="flex items-center gap-2">
                    <input
                      type="checkbox"
                      checked={!anyType.has(i)}
                      onChange={() => {
                        setAnyType(toggle(anyType, i));
                      }}
                    />
                    {t('config.synoptics.smart.onlyType', {
                      type: typeName(`types.${device.type.id}.name`, device.type.id),
                    })}
                  </label>
                )}
              </div>
            );
          })}
        </fieldset>
      )}
      {before.error === undefined ? null : <PageError error={before.error} />}
      {failure === undefined ? null : <PageError error={failure} />}
    </AddDialog>
  );
}
