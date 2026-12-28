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
export function LinkDialog({ element, disabled, onAdd, onClose, plan }: AddProps & { plan: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const [kind, setKind] = useState<Kind>('synoptic');
  const [targets, setTargets] = useState<Partial<Record<Kind, string>>>({});
  const [text, setText] = useState<Text>({});
  const [published, drafted] = [usePlans().data, useDraftPlans().data];
  const mayLead = useAddresses('link');
  // The draft's own come last: a plan that is new there, or has another name.
  const plans = new Map([...(published ?? []), ...(drafted ?? [])].map((p) => [p.id, pick(p.name, culture)]));
  plans.delete(plan);
  const target = targets[kind]?.trim() ?? '';
  const allowed = kind === 'url' ? mayLead(target) : true;
  const choose = (value: string | undefined) => {
    setTargets({ ...targets, [kind]: value ?? '' });
  };
  return (
    <AddDialog
      title={t('config.synoptics.draw.newLink')}
      ready={target !== '' && allowed === true}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, target: { [kind]: target }, ...(isWritten(text) ? { text: written(text) } : {}) });
      }}
    >
      <label className="flex flex-col gap-1">
        {t('config.synoptics.draw.leadsTo')}
        <select
          className={fieldClass}
          value={kind}
          onChange={(event) => {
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
