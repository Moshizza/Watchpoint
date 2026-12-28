import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useId, useState, type FormEvent } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { useLocationRecords } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { PlanSettings } from './commands.ts';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import { childrenOfPlace, sizeOf, templates, type Template } from './templates.ts';

/** The largest side of a plan. */
const largest = 100_000;

/** Name, place and size of a plan: asked for a new one, a copy, and later in the editor. */
export function PlanDialog(props: {
  title: string;
  confirm: string;
  initial: PlanSettings;
  /** A copy has the size of its original. */
  sized: boolean;
  /** A new plan starts with something: asked for when it is made. */
  templated?: boolean;
  onConfirm(settings: PlanSettings, template: Template): Promise<void> | void;
  onClose(): void;
}) {
  const t = useT('app');
  const [name, setName] = useState<Text>(props.initial.name);
  const [location, setLocation] = useState(props.initial.location);
  const [size, setSize] = useState({ width: String(props.initial.width), height: String(props.initial.height) });
  const [template, setTemplate] = useState<Template>('blank');
  const locations = useLocationRecords();
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);
  const form = useId();
  const names = written(name);
  const side = (text: string) => {
    const value = Number(text);
    return text.trim() !== '' && value > 0 && value <= largest ? value : undefined;
  };
  const [width, height] = [side(size.width), side(size.height)];
  const building = template === 'building';
  const zones = building ? childrenOfPlace(locations.data ?? [], location).length : 0;
  const missing = [
    ...(isWritten(name) ? [] : ['name' as const]),
    ...(building && location === undefined ? ['location' as const] : []),
    ...(width === undefined ? ['width' as const] : []),
    ...(height === undefined ? ['height' as const] : []),
  ];
  const complete = missing.length === 0 && (!building || zones > 0);
  const choose = (next: Template) => {
    const [before, after] = [sizeOf(template), sizeOf(next)];
    // A size the person wrote stays.
    if (width === before.width && height === before.height) {
      setSize({ width: String(after.width), height: String(after.height) });
    }
    setTemplate(next);
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!complete || width === undefined || height === undefined || busy) {
      return;
    }
    setBusy(true);
    try {
      setError(undefined);
      await props.onConfirm({ name: names, location, width, height }, template);
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog
      title={props.title}
      onClose={props.onClose}
      testId="plan-dialog"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('form.cancel')}
          </button>
          <button type="submit" form={form} className={primaryButtonClass} disabled={!complete || busy}>
            {props.confirm}
          </button>
        </>
      }
    >
      <form id={form} onSubmit={(event) => void submit(event)} className="flex flex-col gap-3 text-sm">
        {props.templated === true ? (
          <fieldset className="flex flex-col gap-1">
            <legend className="font-medium">{t('config.synoptics.template.title')}</legend>
            {templates.map((one) => (
              <label key={one} className="flex items-start gap-2">
                <input
                  type="radio"
                  name={`${form}-template`}
                  className="mt-1"
                  checked={template === one}
                  onChange={() => {
                    choose(one);
                  }}
                />
                <span>
                  {t(`config.synoptics.template.${one}`)}
                  <span className="block text-wp-text-muted">{t(`config.synoptics.template.${one}Hint`)}</span>
                </span>
              </label>
            ))}
          </fieldset>
        ) : null}
        <LanguageFields
          value={name}
          label={(language) => t(`config.synoptics.nameIn.${language}`)}
          onChange={setName}
        />
        <label className="flex flex-col gap-1">
          {`${t('config.synoptics.location')}${building ? ' *' : ''}`}
          <LocationSelect value={location} onChange={setLocation} empty={t('config.synoptics.noLocation')} />
        </label>
        {building && location !== undefined && locations.data !== undefined ? (
          <p role="status">{t('config.synoptics.template.zones', { count: zones })}</p>
        ) : null}
        {building && locations.isError ? <PageError error={locations.error} /> : null}
        {props.sized ? (
          <div className="flex gap-3">
            {(['width', 'height'] as const).map((which) => (
              <label key={which} className="flex flex-1 flex-col gap-1">
                {t(`config.synoptics.${which}`)}
                <input
                  type="number"
                  min={1}
                  max={largest}
                  step="any"
                  className={fieldClass}
                  value={size[which]}
                  onChange={(event) => {
                    setSize({ ...size, [which]: event.target.value });
                  }}
                />
              </label>
            ))}
          </div>
        ) : null}
        {missing.length === 0 ? null : (
          <p role="status" className="text-wp-text-muted">
            {t('config.synoptics.template.missing', {
              names: missing.map((one) => t(`config.synoptics.${one}`)).join(', '),
            })}
          </p>
        )}
        {error === undefined ? null : <PageError error={error} />}
      </form>
    </Dialog>
  );
}
