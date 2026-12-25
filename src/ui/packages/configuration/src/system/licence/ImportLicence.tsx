import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { StepUpDialog } from '@watchpoint/operation';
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
    <section className="flex flex-col gap-2 rounded border border-wp-border bg-wp-surface p-3">
      <h2 className="font-semibold">{t('config.licence.import.title')}</h2>
      {/* A file input takes a dropped file by itself; it fills the box, so that the box is where to drop. */}
      <label className="flex flex-col gap-1 text-sm">
        {t('config.licence.import.drop')}
        <input
          type="file"
          className="h-24 w-full rounded border border-dashed border-wp-border p-4"
          data-testid="licence-file"
          accept=".wplic"
          onChange={(event) => {
            take(event.target.files?.[0]);
            event.target.value = '';
          }}
        />
      </label>
      {tooLarge ? (
        <p role="alert" className="text-sm text-wp-state-alarm-fg">
          {t('config.licence.import.tooLarge')}
        </p>
      ) : null}
      {run.error === null ? null : <PageError error={run.error} />}
      {run.isSuccess ? (
        <p role="status" className="text-sm">
          {t('config.licence.import.done')}
        </p>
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
    </section>
  );
}
