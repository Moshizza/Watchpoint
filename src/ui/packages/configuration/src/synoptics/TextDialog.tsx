import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useId, useState } from 'react';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';

/** Asks what a new text says: without a word there is nothing to put on the plan. */
export function TextDialog(props: {
  /** The plan cannot be changed now: what is written stays here. */
  disabled: boolean;
  onConfirm(text: Text): void;
  onClose(): void;
}) {
  const t = useT('app');
  const [text, setText] = useState<Text>({});
  const form = useId();
  const ready = isWritten(text) && !props.disabled;
  return (
    <Dialog
      title={t('config.synoptics.draw.newText')}
      onClose={props.onClose}
      testId="text-dialog"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('form.cancel')}
          </button>
          <button type="submit" form={form} className={primaryButtonClass} disabled={!ready}>
            {t('config.synoptics.draw.add')}
          </button>
        </>
      }
    >
      <form
        id={form}
        className="flex flex-col gap-3 text-sm"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            props.onConfirm(written(text));
          }
        }}
      >
        <LanguageFields
          value={text}
          label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
          long
          onChange={setText}
        />
      </form>
    </Dialog>
  );
}
