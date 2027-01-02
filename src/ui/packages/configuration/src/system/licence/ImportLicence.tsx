import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { StepUpDialog } from '@watchpoint/operation';
import { Card, Field, FileInput, Message } from '@watchpoint/ui';
import { useState } from 'react';
import { PageError } from '../../shared/ConfigPage.tsx';
import { maxLicenceBytes, useLicenceApi } from './licenceApi.ts';

/** Imports a `.wplic` file, dropped or chosen, after a step-up (LIC §9). */
export function ImportLicence() {
  const t = useT('app');
  const api = useLicenceApi();
  const queryClient = useQueryClient();
  const [chosen, setChosen] = useState<File | undefined>(undefined);
  const [tooLarge, setTooLarge] = useState(false);
  const run = useMutation({
    mutationFn: async (args: { file: File; token: string }) => api.importLicence(await args.file.text(), args.token),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: ['system', 'licence'] }),
  });
  const take = (file: File | undefined) => {
    if (file === undefined) {
      return;
    }
    run.reset();
    setTooLarge(file.size > maxLicenceBytes);
    setChosen(file.size > maxLicenceBytes ? undefined : file);
  };
  return (
    <Card title={t('config.licence.import.title')} className="text-sm">
      {/* A file input takes a dropped file by itself; it fills the box, so that the box is where to drop. */}
      <Field label={t('config.licence.import.drop')}>
        <FileInput
          className="h-24 w-full! border-dashed p-4"
          data-testid="licence-file"
          accept=".wplic"
          onChange={(event) => {
            take(event.target.files?.[0]);
            event.target.value = '';
          }}
        />
      </Field>
      {tooLarge ? <Message tone="error">{t('config.licence.import.tooLarge')}</Message> : null}
      {run.error === null ? null : <PageError error={run.error} />}
      {run.isSuccess ? (
        <p role="status" className="text-sm">
          {t('config.licence.import.done')}
        </p>
      ) : null}
      {run.data?.portalMissing === true ? (
        <Message tone="warning">{t('config.licence.checkIn.portalMissing')}</Message>
      ) : null}
      {chosen === undefined ? null : (
        <StepUpDialog
          open
          description={t('config.licence.import.stepUp', { file: chosen.name })}
          onCancel={() => {
            setChosen(undefined);
          }}
          onVerified={(token) => {
            setChosen(undefined);
            run.mutate({ file: chosen, token });
          }}
        />
      )}
    </Card>
  );
}
