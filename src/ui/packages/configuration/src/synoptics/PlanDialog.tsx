import { useCulture, useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useId, useState, type FormEvent } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { PlanSettings } from './commands.ts';

/** The languages a text of a plan has (`schemas/synoptic.schema.json`). */
const languages = ['en', 'fr', 'ar'] as const;

/** The largest side of a plan. */
const largest = 100_000;

/** Name, place and size of a plan: asked for a new one, a copy, and later in the editor. */
export function PlanDialog(props: {
  title: string;
  confirm: string;
  initial: PlanSettings;
  /** A copy has the size of its original. */
  sized: boolean;
  onConfirm(settings: PlanSettings): Promise<void> | void;
  onClose(): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const [name, setName] = useState<Text>(props.initial.name);
  const [location, setLocation] = useState(props.initial.location);
  const [size, setSize] = useState({ width: String(props.initial.width), height: String(props.initial.height) });
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);
  const form = useId();
  const names = Object.fromEntries(
    Object.entries(name).flatMap(([language, text]) => (text?.trim() ? [[language, text.trim()]] : [])),
  );
  const side = (text: string) => {
    const value = Number(text);
    return text.trim() !== '' && value > 0 && value <= largest ? value : undefined;
  };
  const [width, height] = [side(size.width), side(size.height)];
  const complete = Object.keys(names).length > 0 && width !== undefined && height !== undefined;

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!complete || busy) {
      return;
    }
    setBusy(true);
    try {
      setError(undefined);
      await props.onConfirm({ name: names, location, width, height });
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  // The language of the page first.
  const own = culture.split('-')[0];
  const ordered = [...languages].sort((a, b) => Number(b === own) - Number(a === own));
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
        {ordered.map((language) => (
          <label key={language} className="flex flex-col gap-1">
            {t(`config.synoptics.nameIn.${language}`)}
            <input
              className={fieldClass}
              lang={language}
              dir="auto"
              maxLength={2_000}
              value={name[language] ?? ''}
              onChange={(event) => {
                setName({ ...name, [language]: event.target.value });
              }}
            />
          </label>
        ))}
        <label className="flex flex-col gap-1">
          {t('config.synoptics.location')}
          <LocationSelect value={location} onChange={setLocation} empty={t('config.synoptics.noLocation')} />
        </label>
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
        {error === undefined ? null : <PageError error={error} />}
      </form>
    </Dialog>
  );
}
