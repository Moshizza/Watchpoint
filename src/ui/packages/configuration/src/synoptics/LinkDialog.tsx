import { useCulture, useT } from '@watchpoint/i18n';
import { pick, type Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { AddressField, useAddresses } from './AddressField.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import { useDraftPlans, usePlans } from './planApi.ts';

const kinds = ['synoptic', 'location', 'url'] as const;
type Kind = (typeof kinds)[number];

/** Asks where a new link leads, and what is written on it. */
export function LinkDialog({ element, disabled, changing, onAdd, onClose, plan }: AddProps & { plan: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const [targets, setTargets] = useState<Partial<Record<Kind, string>>>(
    () => ((element as Readonly<Record<string, unknown>>)['target'] ?? {}) as Partial<Record<Kind, string>>,
  );
  /** The target as it is, until another one is chosen: it may be one that is not offered here. */
  const [kept, setKept] = useState<unknown>(() =>
    changing === true ? (element as Readonly<Record<string, unknown>>)['target'] : undefined,
  );
  const [kind, setKind] = useState<Kind>(() => kinds.find((one) => targets[one] !== undefined) ?? 'synoptic');
  const [text, setText] = useState<Text>((element.text as Text | undefined) ?? {});
  const [published, drafted] = [usePlans().data, useDraftPlans().data];
  const mayLead = useAddresses('link');
  // The draft's own come last: a plan that is new there, or has another name.
  const plans = new Map([...(published ?? []), ...(drafted ?? [])].map((p) => [p.id, pick(p.name, culture)]));
  plans.delete(plan);
  const target = targets[kind]?.trim() ?? '';
  const allowed = kind === 'url' ? mayLead(target) : true;
  /** A workspace, or a plan that is gone or not seen. */
  const unseen =
    kept !== undefined && (target === '' || (kind === 'synoptic' && published !== undefined && !plans.has(target)));
  const choose = (value: string | undefined) => {
    setKept(undefined);
    setTargets({ ...targets, [kind]: value ?? '' });
  };
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newLink')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={kept !== undefined || (target !== '' && allowed === true)}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, target: kept ?? { [kind]: target }, text: isWritten(text) ? written(text) : undefined });
      }}
    >
      <label className="flex flex-col gap-1">
        {t('config.synoptics.draw.leadsTo')}
        <select
          className={fieldClass}
          value={kind}
          onChange={(event) => {
            setKept(undefined);
            setKind(event.target.value as Kind);
          }}
        >
          {kinds.map((one) => (
            <option key={one} value={one}>
              {t(`config.synoptics.draw.target.${one}`)}
            </option>
          ))}
        </select>
      </label>
      {unseen ? <p>{t('config.synoptics.draw.keptTarget')}</p> : null}
      {kind === 'url' ? (
        <AddressField value={targets.url ?? ''} allowed={allowed} onChange={choose} />
      ) : (
        <label className="flex flex-col gap-1">
          {t(`config.synoptics.draw.target.${kind}`)}
          {kind === 'location' ? (
            <LocationSelect value={targets.location} onChange={choose} empty={t('config.synoptics.draw.choose')} />
          ) : (
            <select
              className={fieldClass}
              value={targets.synoptic ?? ''}
              onChange={(event) => {
                choose(event.target.value);
              }}
            >
              <option value="">{t('config.synoptics.draw.choose')}</option>
              {[...plans]
                .sort((a, b) => a[1].localeCompare(b[1], culture))
                .map(([id, name]) => (
                  <option key={id} value={id}>
                    {name}
                  </option>
                ))}
            </select>
          )}
        </label>
      )}
      <LanguageFields
        value={text}
        label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
        onChange={setText}
      />
    </AddDialog>
  );
}
