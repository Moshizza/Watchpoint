import { useT } from '@watchpoint/i18n';
import { iconNames, icons, isIcon } from '@watchpoint/operation/synoptics';
import { useId } from 'react';

/** One of the icons a plan can show, each a button with its picture; one that is written and not among them is named and stays. */
export function IconField(props: {
  value: string | undefined;
  /** What it is called to have none; without it one has to be chosen. */
  none?: string;
  onChange(icon: string | undefined): void;
}) {
  const t = useT('app');
  const group = useId();
  const { value, none, onChange } = props;
  const box =
    'flex size-8 cursor-pointer items-center justify-center rounded border border-wp-border has-checked:bg-wp-accent/30 has-focus-visible:outline-2';
  return (
    <fieldset className="col-span-2 flex flex-col gap-1">
      <legend className="mb-1">{t('config.synoptics.icons.title')}</legend>
      {value === undefined || isIcon(value) ? null : <p>{t('config.synoptics.icons.other', { name: value })}</p>}
      {none === undefined ? null : (
        <label className="flex items-center gap-2">
          <input
            type="radio"
            name={group}
            checked={value === undefined}
            onChange={() => {
              onChange(undefined);
            }}
          />
          {none}
        </label>
      )}
      <div className="flex max-h-44 flex-wrap gap-1 overflow-y-auto">
        {iconNames.map((name) => {
          const Icon = icons.get(name);
          const label = t(`config.synoptics.icons.${name}`);
          return Icon === undefined ? null : (
            <label key={name} className={box} title={label}>
              <input
                type="radio"
                className="sr-only"
                name={group}
                aria-label={label}
                checked={value === name}
                onChange={() => {
                  onChange(name);
                }}
              />
              <Icon aria-hidden className="size-5" />
            </label>
          );
        })}
      </div>
    </fieldset>
  );
}
