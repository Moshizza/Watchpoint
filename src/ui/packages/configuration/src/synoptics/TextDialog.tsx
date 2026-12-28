import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';

/** Asks what a new text says: without a word there is nothing to put on the plan. */
export function TextDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const [text, setText] = useState<Text>((element.text as Text | undefined) ?? {});
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newText')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={isWritten(text)}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, text: written(text) });
      }}
    >
      <LanguageFields
        value={text}
        label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
        long
        onChange={setText}
      />
    </AddDialog>
  );
}
