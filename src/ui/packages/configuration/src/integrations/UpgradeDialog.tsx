import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useNameText } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { ConnectionRecord } from './integrationsApi.ts';
import { compareVersions } from './packageState.ts';
import { integrationKeys, useIntegrationsApi, usePackages, useSettingsSchema } from './queries.ts';
import { SettingsChange } from './SettingsChange.tsx';
import { useIntegrationTexts } from './texts.ts';

const connected = (connection: ConnectionRecord) =>
  connection.status.state === 'connected' || connection.status.state === 'degraded';

/** How many connections the server is asked about at the same time. */
const checksAtOnce = 6;

/** `work` for every item, at most `limit` running; the results in the items' order. */
async function fewAtATime<T, R>(items: readonly T[], limit: number, work: (item: T) => Promise<R>): Promise<R[]> {
  const results: R[] = [];
  const queue = items.entries();
  const worker = async () => {
    for (const [index, item] of queue) {
      results[index] = await work(item);
    }
  };
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, worker));
  return results;
}

const filled = (values: Record<string, string>) =>
  Object.fromEntries(Object.entries(values).filter(([, value]) => value !== ''));

/**
 * Upgrade of one or several connections of a package (IRT §11): the server checks each one before anything can be
 * started; secrets only for a single one; the first of several is chosen among the connected ones.
 */
export function UpgradeDialog(props: {
  connections: ConnectionRecord[];
  all: ConnectionRecord[];
  onClose: () => void;
  onStarted?: () => void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const api = useIntegrationsApi();
  const queryClient = useQueryClient();
  const packages = usePackages();
  const first = props.connections[0];
  const single = props.connections.length === 1;
  const versions = (packages.data ?? [])
    .filter(
      (p) =>
        p.id === first?.packageId &&
        p.state === 'active' &&
        props.connections.every((c) => compareVersions(p.version, c.packageVersion) > 0),
    )
    .map((p) => p.version)
    .sort((a, b) => compareVersions(b, a));
  const [picked, setPicked] = useState<string | undefined>(undefined);
  const version = picked ?? versions[0];
  const [secrets, setSecrets] = useState<Record<string, string>>({});
  // What the server has checked: taken over when a field is left, so that it is not asked at every character.
  const [entered, setEntered] = useState<{ round: number; values: Record<string, string> }>({ round: 0, values: {} });
  const [canary, setCanary] = useState<string | undefined>(undefined);
  const [anyway, setAnyway] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const schema = useSettingsSchema(
    single && first !== undefined && version !== undefined
      ? { packageId: first.packageId, version, serverType: first.serverType }
      : undefined,
  );
  const needed = (schema.data?.secrets ?? []).filter((s) => s.required && first?.secrets[s.id] === undefined);
  const given = filled(secrets);
  const checked = filled(entered.values);
  const unchecked =
    Object.keys(given).length !== Object.keys(checked).length ||
    Object.entries(given).some(([id, value]) => checked[id] !== value);
  const ready = version !== undefined && needed.every((s) => checked[s.id] !== undefined);
  const leave = () => {
    if (unchecked) {
      setEntered({ round: entered.round + 1, values: secrets });
    }
  };
  const checks = useQuery({
    // The round stands for the secrets: their values are never part of a key.
    queryKey: ['integrations', 'upgradeCheck', version, props.connections.map((c) => c.id), entered.round],
    enabled: ready && (!single || schema.data !== undefined),
    retry: false,
    gcTime: 0,
    queryFn: () =>
      fewAtATime(props.connections, checksAtOnce, async (connection) => {
        try {
          const answer = await api.checkUpgrade(connection.id, version ?? '', checked);
          return { connection, settings: answer.settings, refused: undefined };
        } catch (failure) {
          if (!(failure instanceof ApiError)) {
            throw failure;
          }
          return { connection, settings: undefined, refused: failure };
        }
      }),
  });
  const approval = useQuery({ queryKey: ['config', 'approvalForConnections'], queryFn: api.approvalRequired });
  const batches = useQuery({ queryKey: integrationKeys.batches, queryFn: api.batches, enabled: single });
  // A single upgrade by hand is not held back by a batch of the same package: the person is told.
  const batchRuns =
    single &&
    (batches.data ?? []).some(
      (batch) =>
        (batch.status === 'running' || batch.status === 'awaitingApproval') &&
        batch.items.some((item) => props.all.find((c) => c.id === item.connectionId)?.packageId === first?.packageId),
    );
  const candidates = props.connections.filter(connected);
  const tried = canary ?? candidates[0]?.id;
  const refused = (checks.data ?? []).filter((c) => c.refused !== undefined);
  const blocked =
    busy ||
    !ready ||
    unchecked ||
    checks.data === undefined ||
    // Until it is known, the button could offer to upgrade what needs a second person.
    approval.data === undefined ||
    // Until the batches are known, a running one cannot be warned about.
    (single && batches.data === undefined) ||
    refused.length > 0 ||
    (batchRuns && !anyway) ||
    (!single && tried === undefined);
  const start = async () => {
    if (first === undefined || version === undefined) {
      return;
    }
    setBusy(true);
    setError(undefined);
    try {
      if (single) {
        await api.startUpgrade(first.id, version, given);
      } else {
        await api.createBatch(
          version,
          props.connections.map((c) => c.id),
          tried ?? '',
        );
      }
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: integrationKeys.connections }),
        queryClient.invalidateQueries({ queryKey: integrationKeys.batches }),
        queryClient.invalidateQueries({ queryKey: integrationKeys.upgrade(first.id) }),
      ]);
      props.onStarted?.();
      props.onClose();
    } catch (failure) {
      setError(failure);
      setBusy(false);
    }
  };
  const why = (failure: ApiError) => {
    const details = failure.fieldErrors ?? [];
    return details.length === 0
      ? [texts.problem(first?.packageId ?? '', failure.code, failure.args ?? {})]
      : details.map((e) => {
          const problem = texts.problem(first?.packageId ?? '', e.code, e.args ?? {});
          const secret = /^\/secrets\/(.+)$/.exec(e.path)?.[1];
          if (secret === undefined) {
            return `${e.path}: ${problem}`;
          }
          const field = texts.secretLabel(first?.packageId ?? '', first?.serverType ?? '', secret);
          // A secret cannot be given for several connections at once.
          return single ? `${field}: ${problem}` : t('config.integrations.upgrades.secretAlone', { field });
        });
  };
  return (
    <Dialog
      testId="upgrade-dialog"
      wide
      title={t('config.integrations.upgrades.dialogTitle', { count: props.connections.length })}
      onClose={props.onClose}
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.cancel')}
          </button>
          <button type="button" className={primaryButtonClass} disabled={blocked} onClick={() => void start()}>
            {approval.data === true
              ? t('config.integrations.upgrades.request')
              : t('config.integrations.upgrades.start')}
          </button>
        </>
      }
    >
      <label className="flex flex-col gap-1 text-sm">
        {t('config.integrations.upgrades.version')}
        <select
          className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          value={version ?? ''}
          onChange={(event) => {
            setPicked(event.target.value);
          }}
        >
          {versions.map((v) => (
            <option key={v} value={v}>
              {v}
            </option>
          ))}
        </select>
      </label>
      {needed.map((secret) => (
        <label key={secret.id} className="flex flex-col gap-1 text-sm">
          {texts.secretLabel(first?.packageId ?? '', first?.serverType ?? '', secret.id)}
          <input
            type="password"
            autoComplete="new-password"
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
            value={secrets[secret.id] ?? ''}
            onChange={(event) => {
              setSecrets({ ...secrets, [secret.id]: event.target.value });
            }}
            onBlur={leave}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                leave();
              }
            }}
          />
        </label>
      ))}
      {single ? null : (
        <label className="flex flex-col gap-1 text-sm">
          {t('config.integrations.upgrades.first')}
          <select
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
            value={tried ?? ''}
            onChange={(event) => {
              setCanary(event.target.value);
            }}
          >
            {candidates.map((c) => (
              <option key={c.id} value={c.id}>
                {nameText(c.name)}
              </option>
            ))}
          </select>
        </label>
      )}
      {!single && candidates.length === 0 ? (
        <p role="alert" className="text-sm">
          {t('config.integrations.upgrades.noneConnected')}
        </p>
      ) : null}
      {checks.error === null ? null : <PageError error={checks.error} />}
      {approval.error === null ? null : <PageError error={approval.error} />}
      {batches.error === null ? null : <PageError error={batches.error} />}
      {(checks.data ?? []).map((check) =>
        check.refused !== undefined ? (
          <div key={check.connection.id} role="alert" className="text-sm" data-testid="upgrade-refused">
            <strong>{nameText(check.connection.name)}</strong>
            <ul>
              {why(check.refused).map((line) => (
                <li key={line}>{line}</li>
              ))}
            </ul>
          </div>
        ) : single && check.settings !== undefined ? (
          <SettingsChange key={check.connection.id} before={check.connection.settings} after={check.settings} />
        ) : null,
      )}
      {approval.data === true ? <p className="text-sm">{t('config.integrations.upgrades.needsApproval')}</p> : null}
      {batchRuns ? (
        <label className="flex items-start gap-2 text-sm" data-testid="batch-warning">
          <input
            type="checkbox"
            checked={anyway}
            onChange={(event) => {
              setAnyway(event.target.checked);
            }}
          />
          {t('config.integrations.upgrades.batchRuns')}
        </label>
      ) : null}
      {error === undefined ? null : <PageError error={error} />}
    </Dialog>
  );
}
