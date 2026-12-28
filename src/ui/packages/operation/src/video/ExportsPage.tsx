import { useQueryClient } from '@tanstack/react-query';
import { ApiError, type ApiClient } from '@watchpoint/api-client';
import { useApiClient, useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { useLiveCollection } from '@watchpoint/live';
import { useEffect, useId, useState } from 'react';
import { inputClass, secondaryButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { keptQuery } from '../shared/keptQuery.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import type { CameraExport } from './api.ts';
import { AskDialog } from './AskDialog.tsx';
import { approvalsPath, decodeExport, exportsPath, formatName, isOpen, type ExportLiveItem } from './exports.ts';
import { fetchFile, saveBlob } from './saveFile.ts';

const shown = 50;

function RejectDialog(props: { id: string; onDone(): void; onClose(): void }) {
  const t = useT('app');
  const field = useId();
  const [reason, setReason] = useState('');
  const reject = useApiMutation<unknown>('POST', `${exportsPath}/{id}/reject`);
  return (
    <AskDialog
      title={t('video.export.reject')}
      description={t('video.export.rejectText')}
      confirmLabel={t('video.export.reject')}
      isDestructive
      confirmDisabled={reason.trim() === '' || reject.isPending}
      error={reject.error}
      onClose={props.onClose}
      onAsk={() => {
        reject.mutate(
          { params: { path: { id: props.id } }, body: { reason: reason.trim() } },
          { onSuccess: props.onDone },
        );
      }}
    >
      <label htmlFor={field} className="text-sm font-medium">
        {t('video.export.reason')}
      </label>
      <input
        id={field}
        className={inputClass}
        maxLength={500}
        value={reason}
        onChange={(event) => {
          setReason(event.target.value);
        }}
      />
    </AskDialog>
  );
}

function ExportRow(props: {
  item: CameraExport;
  live: ExportLiveItem | undefined;
  decide: boolean;
  onChanged(): void;
}) {
  const { item, live, decide, onChanged } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const errorText = useErrorText();
  const api = useApiClient() as unknown as Pick<ApiClient, 'download'>;
  const reads = useDeviceReads(item.cameras);
  const [rejecting, setRejecting] = useState(false);
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<unknown>();
  const cancel = useApiMutation<unknown>('DELETE', `${exportsPath}/{id}`);
  const approve = useApiMutation<unknown>('POST', `${exportsPath}/{id}/approve`);
  const state = live?.state ?? item.state;
  const progress = live?.progress ?? item.progress;
  const time = new Intl.DateTimeFormat(culture, { dateStyle: 'short', timeStyle: 'medium', timeZone });
  const cameras = new Intl.ListFormat(culture).format(
    item.cameras.map((camera) => {
      const data = reads.get(camera)?.data;
      return data ? deviceTitle(data, culture) : t('video.wall.unknown');
    }),
  );
  const { fileId } = item;
  const save = async (id: string) => {
    setSaving(true);
    setFailure(undefined);
    try {
      saveBlob(await fetchFile(api, id), item.fileName ?? id);
    } catch (error) {
      setFailure(error);
    } finally {
      setSaving(false);
    }
  };
  const error = failure ?? cancel.error ?? approve.error;
  const reason =
    item.decisionReason ??
    (item.error === null ? undefined : errorText(new ApiError({ status: 0, code: item.error })).title);
  const handlers = { onSuccess: onChanged, onError: onChanged };
  return (
    <li data-testid="export" data-state={state} className="flex flex-col gap-1 rounded-md border border-wp-border p-2">
      <div className="flex flex-wrap items-baseline gap-x-3">
        <span className="font-medium">{cameras}</span>
        <span>{time.formatRange(new Date(item.from), new Date(item.to))}</span>
        <span className="text-wp-text-muted">{formatName(item.format)}</span>
        {item.hasPassword && <span className="text-wp-text-muted">{t('video.export.locked')}</span>}
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <span role="status">
          {state === 'running' ? t('video.export.running', { progress }) : t(`video.export.states.${state}`)}
        </span>
        {reason !== undefined && <span>{reason}</span>}
        <span className="text-wp-text-muted">
          {t('video.export.by', { name: item.requestedBy.name ?? '', time: time.format(new Date(item.requestedAt)) })}
        </span>
        {item.decidedBy !== null && (
          <span className="text-wp-text-muted">{t('video.export.decidedBy', { name: item.decidedBy.name ?? '' })}</span>
        )}
        {item.reason !== null && (
          <span className="text-wp-text-muted">{t('video.export.because', { reason: item.reason })}</span>
        )}
      </div>
      {item.sha256 !== null && (
        <span className="text-xs text-wp-text-muted">
          {t('video.export.sha256')} {/* An element of its own: it is copied to compare it. */}
          <bdi data-testid="sha256" className="break-all font-mono">
            {item.sha256}
          </bdi>
        </span>
      )}
      <div className="flex flex-wrap items-center gap-2 empty:hidden">
        {!decide && fileId !== null && (
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={saving}
            onClick={() => {
              void save(fileId);
            }}
          >
            {t('video.export.save')}
          </button>
        )}
        {!decide && isOpen({ state }) && (
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={cancel.isPending}
            onClick={() => {
              cancel.mutate({ params: { path: { id: item.id } } }, handlers);
            }}
          >
            {t('video.export.cancel')}
          </button>
        )}
        {decide && (
          <>
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={approve.isPending}
              onClick={() => {
                approve.mutate({ params: { path: { id: item.id } } }, handlers);
              }}
            >
              {t('video.export.approve')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setRejecting(true);
              }}
            >
              {t('video.export.reject')}
            </button>
          </>
        )}
        {error !== undefined && error !== null && (
          <span role="alert" className="text-wp-state-alarm">
            {errorText(error).title}
          </span>
        )}
      </div>
      {rejecting && (
        <RejectDialog
          id={item.id}
          onDone={() => {
            setRejecting(false);
            onChanged();
          }}
          onClose={() => {
            setRejecting(false);
          }}
        />
      )}
    </li>
  );
}

/** `/video/exports`: the exports of the person, and those of others that wait for them (spec VID §10). */
export function ExportsPage() {
  const t = useT('app');
  const errorText = useErrorText();
  const client = useQueryClient();
  const own = keptQuery(
    useApiQuery<{ items: CameraExport[]; nextCursor: string | null }>(exportsPath, { query: { limit: shown } }),
  );
  const waiting = keptQuery(useApiQuery<{ items: CameraExport[] }>(approvalsPath));
  const { items: live } = useLiveCollection<ExportLiveItem>(
    'videoExports',
    {},
    { key: ({ id }) => id, decode: decodeExport },
  );

  // The topic says where an export is; what else changed with that is read again.
  const states = [...live.values()].map(({ id, state }) => `${id} ${state}`).join();
  useEffect(() => {
    void client.invalidateQueries({ queryKey: [exportsPath] });
    void client.invalidateQueries({ queryKey: [approvalsPath] });
  }, [client, states]);
  const changed = () => {
    void client.invalidateQueries({ queryKey: [exportsPath] });
    void client.invalidateQueries({ queryKey: [approvalsPath] });
  };
  const lists = [
    { name: 'approvals', query: waiting, decide: true },
    { name: 'own', query: own, decide: false },
  ] as const;
  return (
    <div className="flex max-w-5xl flex-col gap-4 text-sm">
      <h1 className="text-lg font-semibold">{t('video.export.list')}</h1>
      {lists.map(({ name, query, decide }) =>
        decide && query.error === null && (query.data?.items.length ?? 0) === 0 ? null : (
          <section key={name} aria-label={t(`video.export.${name}`)} className="flex flex-col gap-2">
            <h2 className="font-medium">{t(`video.export.${name}`)}</h2>
            {query.outdated && <StaleNote />}
            {query.error !== null && <p role="alert">{errorText(query.error).title}</p>}
            {query.data?.items.length === 0 && <p>{t('video.export.none')}</p>}
            <ul className="flex flex-col gap-2">
              {query.data?.items.map((item) => (
                <ExportRow key={item.id} item={item} live={live.get(item.id)} decide={decide} onChanged={changed} />
              ))}
            </ul>
          </section>
        ),
      )}
      {typeof own.data?.nextCursor === 'string' && <p>{t('video.export.more', { count: shown })}</p>}
    </div>
  );
}
