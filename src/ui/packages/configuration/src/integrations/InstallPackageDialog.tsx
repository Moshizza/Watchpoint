import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { reloadTypesBundle, useT } from '@watchpoint/i18n';
import { useId, useState } from 'react';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog } from '../shared/Dialog.tsx';
import type { PackageRecord } from './integrationsApi.ts';
import { Fact, PackageProblems, PackageStateMark, SignatureMark } from './parts.tsx';
import { integrationKeys, useIntegrationsApi } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** The 422 of an invalid package answers the package with its problems, not only an error code. */
function packageOf(error: unknown): PackageRecord | undefined {
  const body = error instanceof ApiError ? error.body : undefined;
  return typeof body === 'object' && body !== null && 'problems' in body && 'version' in body
    ? (body as PackageRecord)
    : undefined;
}

type Step =
  | { kind: 'pick'; error?: unknown }
  | { kind: 'uploading'; fileName: string; progress: number }
  | { kind: 'result'; record: PackageRecord };

/**
 * Installs a package (UIF §7.1): the `.wpkg` file, its upload, then what the server verified. A valid package is active
 * as soon as it is uploaded (IRT §4.5), so the last step asks whether to keep it enabled or to disable it.
 */
export function InstallPackageDialog(props: { onClose(): void }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const inputId = useId();
  const [step, setStep] = useState<Step>({ kind: 'pick' });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);

  const refresh = () => queryClient.invalidateQueries({ queryKey: integrationKeys.packages });
  const upload = async (file: File | undefined) => {
    if (file === undefined) {
      return;
    }
    if (!file.name.toLowerCase().endsWith('.wpkg')) {
      setStep({ kind: 'pick', error: 'extension' });
      return;
    }
    setStep({ kind: 'uploading', fileName: file.name, progress: 0 });
    try {
      const record = await integrations.install(file, (progress) => {
        setStep((current) => (current.kind === 'uploading' ? { ...current, progress } : current));
      });
      // The package's names and settings texts come with it.
      await reloadTypesBundle();
      setStep({ kind: 'result', record });
    } catch (failure) {
      const record = packageOf(failure);
      setStep(record === undefined ? { kind: 'pick', error: failure } : { kind: 'result', record });
    }
    await refresh();
  };
  const decide = async (record: PackageRecord, enabled: boolean) => {
    setBusy(true);
    setError(undefined);
    try {
      if (enabled !== (record.state === 'active')) {
        await integrations.setPackageEnabled(record.id, record.version, enabled);
        await refresh();
      }
      props.onClose();
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  };
  const usable = step.kind === 'result' && step.record.state !== 'invalid';
  return (
    <Dialog
      title={t('config.integrations.install.title')}
      testId="install-dialog"
      onClose={props.onClose}
      footer={
        step.kind === 'result' && usable ? (
          <>
            <button
              type="button"
              className={buttonClass}
              disabled={busy}
              onClick={() => void decide(step.record, false)}
            >
              {t('config.integrations.install.disable')}
            </button>
            <button
              type="button"
              className={buttonClass}
              disabled={busy}
              onClick={() => void decide(step.record, true)}
            >
              {t(`config.integrations.install.${step.record.state === 'active' ? 'keepEnabled' : 'enable'}`)}
            </button>
          </>
        ) : (
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.close')}
          </button>
        )
      }
    >
      {step.kind === 'pick' ? (
        <>
          <div className="flex flex-col gap-2 text-sm">
            <label htmlFor={inputId}>{t('config.integrations.install.drop')}</label>
            {/* A file input takes dropped files by itself: the whole box is the input. */}
            <input
              id={inputId}
              type="file"
              accept=".wpkg"
              className="w-full rounded border-2 border-dashed border-wp-border p-8"
              onChange={(event) => {
                void upload(event.target.files?.[0]);
              }}
            />
          </div>
          {step.error === undefined ? null : step.error === 'extension' ? (
            <p role="alert" className="text-sm text-wp-state-alarm-fg">
              {t('config.integrations.install.wrongFile')}
            </p>
          ) : (
            <PageError error={step.error} />
          )}
        </>
      ) : step.kind === 'uploading' ? (
        <div className="flex flex-col gap-2 text-sm">
          <span id={`${inputId}-progress`}>
            {step.progress < 1
              ? t('config.integrations.install.uploading', { file: step.fileName })
              : t('config.integrations.install.verifying')}
          </span>
          <progress aria-labelledby={`${inputId}-progress`} className="w-full" max={1} value={step.progress} />
        </div>
      ) : (
        <div className="flex flex-col gap-3" data-testid="install-result">
          <p role="status" className="font-medium">
            {t(`config.integrations.install.${usable ? 'verified' : 'refused'}`)}
          </p>
          <dl className="grid grid-cols-2 gap-2">
            <Fact label={t('config.integrations.packages.name')}>
              {t('config.integrations.packages.nameAndVersion', {
                name: texts.packageName(step.record.id),
                version: step.record.version,
              })}
            </Fact>
            <Fact label={t('config.integrations.packages.vendor')}>
              {step.record.vendor === '' ? t('config.integrations.unknown') : step.record.vendor}
            </Fact>
            <Fact label={t('config.integrations.packages.signature')}>
              <SignatureMark record={step.record} />
            </Fact>
            <Fact label={t('config.integrations.packages.state')}>
              <PackageStateMark state={step.record.state} />
            </Fact>
          </dl>
          {step.record.signedByDevelopmentKey ? (
            <p role="alert" className="text-sm text-wp-state-alarm-fg">
              {t('config.integrations.packages.developmentWarning')}
            </p>
          ) : null}
          <section aria-label={t('config.integrations.packages.problems')}>
            <h3 className="mb-1 text-sm font-medium">{t('config.integrations.packages.problems')}</h3>
            <PackageProblems problems={step.record.problems} />
          </section>
          {usable && step.record.state === 'active' ? (
            <p className="text-sm">{t('config.integrations.install.alreadyActive')}</p>
          ) : null}
          {error === undefined ? null : <PageError error={error} />}
        </div>
      )}
    </Dialog>
  );
}
