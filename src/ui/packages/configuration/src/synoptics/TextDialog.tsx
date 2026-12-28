import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';

/** Asks what a new text says: without a word there is nothing to put on the plan. */
export function TextDialog({ element, disabled, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const [text, setText] = useState<Text>({});
  return (
    <AddDialog
      title={t('config.synoptics.draw.newText')}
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
