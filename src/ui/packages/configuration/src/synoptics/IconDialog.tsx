import { useT } from '@watchpoint/i18n';
import { str } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import type { NewElement } from './drawing.ts';
import { IconField } from './IconField.tsx';

/** Asks which icon an element shows; its colour is one of its properties. */
export function IconDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const [icon, setIcon] = useState(str((element as Readonly<Record<string, unknown>>)['icon']));
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newIcon')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={icon !== undefined}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, icon } as NewElement);
      }}
    >
      <IconField value={icon} onChange={setIcon} />
    </AddDialog>
  );
}
