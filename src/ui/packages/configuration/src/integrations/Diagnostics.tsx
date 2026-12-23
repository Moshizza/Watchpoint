import { useQuery } from '@tanstack/react-query';
import { formatDateTime, formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { saveFile } from '../registry/ImportExportDialog.tsx';
import { useNameText } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { ConnectionRecord, DiagnosticAction, DiagnosticItem, Message } from './integrationsApi.ts';
import { Mark } from './parts.tsx';
import { integrationKeys, isNotOffered, useIntegrationsApi } from './queries.ts';
import { SettingsForm } from './SettingsForm.tsx';
import { useIntegrationTexts } from './texts.ts';
import { useSettings } from './useSettings.ts';

function useValueText(): (value: DiagnosticItem['value']) => string {
  const t = useT('app');
  const { culture } = useCulture();
  return ({ v }) =>
    typeof v === 'boolean'
      ? t(`config.registry.filters.${v ? 'yes' : 'no'}`)
      : typeof v === 'number'
        ? formatNumber(v, { culture })
        : typeof v === 'string'
          ? v
          : v === undefined || v === null
            ? ''
            : JSON.stringify(v);
}

/** Runs one action of the connector: its parameters, then the message it answers. */
function ActionDialog(props: { connection: ConnectionRecord; action: DiagnosticAction; onClose(): void }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const { connection, action } = props;
  const [result, setResult] = useState<{ message: Message | null } | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);
  const [checked, setChecked] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const nameText = useNameText();
  const settings = useSettings(action.parameters, {}, action.id);
  const blocked = settings.problems.length > 0 || settings.invalid.length > 0;
  const ask = () => {
    setChecked(true);
    if (blocked) {
      return;
    }
    if (action.writesToDevice === true) {
      setConfirming(true);
    } else {
      void run();
    }
  };
  const run = async () => {
    setBusy(true);
    setError(undefined);
    setResult(undefined);
    try {
      setResult(await integrations.runDiagnostic(connection.id, action.id, settings.document));
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };
  return (
    <Dialog
      title={texts.actionLabel(connection.packageId, action.id)}
      testId="diagnostic-dialog"
      onClose={props.onClose}
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.close')}
          </button>
          <button type="button" className={primaryButtonClass} disabled={busy} onClick={ask}>
            {t('config.integrations.diagnostics.run')}
          </button>
        </>
      }
    >
      {settings.fields.length === 0 ? null : (
        <SettingsForm
          connector={connection}
          schema={{ serverType: connection.serverType, settings: action.parameters ?? {}, secrets: [], uiHints: null }}
          fields={settings.fields}
          values={settings.values}
          errors={
            checked
              ? Object.fromEntries(settings.problems.map((problem) => [problem.path, t(problem.key, problem.args)]))
              : {}
          }
          onChange={settings.setValues}
          onInvalid={settings.setInvalid}
        />
      )}
      {busy ? <p role="status">{t('config.integrations.diagnostics.running')}</p> : null}
      {error === undefined ? null : <PageError error={error} />}
      {result === undefined ? null : (
        <p role="status" data-testid="diagnostic-result" className="text-sm whitespace-pre-wrap">
          {result.message === null
            ? t('config.integrations.diagnostics.done')
            : texts.message(result.message, connection.packageId)}
        </p>
      )}
      <ConfirmDialog
        open={confirming}
        onOpenChange={setConfirming}
        onConfirm={() => {
          setConfirming(false);
          void run();
        }}
        title={t('config.integrations.diagnostics.writesTitle')}
        description={t('config.integrations.diagnostics.writesText', {
          action: texts.actionLabel(connection.packageId, action.id),
          connection: nameText(connection.name),
        })}
        confirmLabel={t('config.integrations.diagnostics.run')}
        isDestructive
      />
    </Dialog>
  );
}

const traceMinutes = [5, 15, 60] as const;

/** Protocol trace (UIF §7.3): records for a while, then the file. */
function ProtocolTrace(props: { connection: ConnectionRecord; canDownload: boolean; onChanged(): void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const integrations = useIntegrationsApi();
  const [minutes, setMinutes] = useState<number>(traceMinutes[0]);
  const [error, setError] = useState<unknown>(undefined);
  const { connection } = props;
  const until = connection.protocolTraceUntil;
  const attempt = async (work: () => Promise<void>) => {
    setError(undefined);
    try {
      await work();
    } catch (failure) {
      setError(failure);
    }
  };
  return (
    <div className="flex flex-col gap-2">
      <h3 className="text-sm font-medium">{t('config.integrations.trace.title')}</h3>
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <select
          aria-label={t('config.integrations.trace.duration')}
          className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          value={minutes}
          onChange={(event) => {
            setMinutes(Number(event.target.value));
          }}
        >
          {traceMinutes.map((value) => (
            <option key={value} value={value}>
              {t('config.integrations.trace.minutes', { minutes: value })}
            </option>
          ))}
        </select>
        <button
          type="button"
          className={buttonClass}
          onClick={() =>
            void attempt(async () => {
              await integrations.startTrace(connection.id, `PT${minutes}M`);
              props.onChanged();
            })
          }
        >
          {t('config.integrations.trace.start')}
        </button>
        {until === null ? null : (
          <span data-testid="trace-until">
            {t('config.integrations.trace.until', {
              time: formatDateTime(until, { culture, timeZone, style: 'short' }),
            })}
          </span>
        )}
        {props.canDownload && until !== null ? (
          <button
            type="button"
            className={buttonClass}
            onClick={() =>
              void attempt(async () => {
                const file = await integrations.downloadTrace(connection.id);
                saveFile(file.blob, file.fileName ?? `trace-${connection.id}.txt`);
              })
            }
          >
            {t('config.integrations.trace.download')}
          </button>
        ) : null}
      </div>
      <p className="text-xs text-wp-text-muted">{t('config.integrations.trace.note')}</p>
      {error === undefined ? null : <PageError error={error} />}
    </div>
  );
}

const levels = { info: 'info', warning: 'warning', error: 'bad' } as const;

/** What the connector says of itself, the actions it offers and the protocol trace (UIF §7.3). */
export function DiagnosticsSection(props: { connection: ConnectionRecord; running: boolean; onChanged(): void }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const valueText = useValueText();
  const integrations = useIntegrationsApi();
  const { connection, running } = props;
  const [action, setAction] = useState<DiagnosticAction | undefined>(undefined);
  const query = useQuery({
    // The actions are known while the connection is stopped, the values are not: read again when that changes.
    queryKey: [...integrationKeys.diagnostics(connection.id), running],
    queryFn: () => integrations.diagnostics(connection.id),
    retry: false,
  });
  const unsupported = isNotOffered(query.error);
  const actions = query.data?.actions;
  return (
    <section aria-label={t('config.integrations.diagnostics.title')} className="flex flex-col gap-3">
      <header className="flex items-center gap-3">
        <h2 className="font-medium">{t('config.integrations.diagnostics.title')}</h2>
        {running && !unsupported ? (
          <button type="button" className={buttonClass} onClick={() => void query.refetch()}>
            {t('config.integrations.diagnostics.refresh')}
          </button>
        ) : null}
      </header>
      {!running ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.diagnostics.notRunning')}</p>
      ) : unsupported ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.diagnostics.unsupported')}</p>
      ) : query.error !== null ? (
        <PageError error={query.error} />
      ) : (
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-sm" data-testid="diagnostics">
          {(query.data?.items ?? []).map((item) => (
            <div key={item.id} className="contents">
              <dt className="text-wp-text-muted">{texts.message(item.label, connection.packageId)}</dt>
              <dd className="flex items-center gap-2">
                {valueText(item.value)}
                {item.level === 'info' ? null : (
                  <Mark tone={levels[item.level]}>{t(`config.integrations.diagnostics.levels.${item.level}`)}</Mark>
                )}
              </dd>
            </div>
          ))}
        </dl>
      )}
      {actions === undefined ? null : actions.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.diagnostics.noActions')}</p>
      ) : (
        <div className="flex flex-wrap gap-2" data-testid="diagnostic-actions">
          {actions.map((candidate) => (
            <button
              key={candidate.id}
              type="button"
              className={buttonClass}
              disabled={!running}
              onClick={() => {
                setAction(candidate);
              }}
            >
              {texts.actionLabel(connection.packageId, candidate.id)}
            </button>
          ))}
        </div>
      )}
      {/* The server that lists the actions also answers the trace file (T1.16e): one sign for both. */}
      <ProtocolTrace connection={connection} canDownload={actions !== undefined} onChanged={props.onChanged} />
      {action === undefined ? null : (
        <ActionDialog
          connection={connection}
          action={action}
          onClose={() => {
            setAction(undefined);
          }}
        />
      )}
    </section>
  );
}
