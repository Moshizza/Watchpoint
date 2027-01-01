import { useT } from '@watchpoint/i18n';
import { iconNames, icons, isIcon } from '@watchpoint/operation/synoptics';
import { PictureRadio, Radio } from '@watchpoint/ui';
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
  return (
    <fieldset className="col-span-2 flex flex-col gap-1">
      <legend className="mb-1 font-semibold">{t('config.synoptics.icons.title')}</legend>
      {value === undefined || isIcon(value) ? null : <p>{t('config.synoptics.icons.other', { name: value })}</p>}
      {none === undefined ? null : (
        <Radio
          name={group}
          checked={value === undefined}
          onChange={() => {
            onChange(undefined);
          }}
        >
          {none}
        </Radio>
      )}
      <div className="flex max-h-44 flex-wrap gap-1 overflow-y-auto">
        {iconNames.map((name) => {
          const Icon = icons.get(name);
          const label = t(`config.synoptics.icons.${name}`);
          return Icon === undefined ? null : (
            <PictureRadio
              key={name}
              label={label}
              name={group}
              checked={value === name}
              onChange={() => {
                onChange(name);
              }}
            >
              <Icon aria-hidden />
            </PictureRadio>
          );
        })}
      </div>
    </fieldset>
  );
}
