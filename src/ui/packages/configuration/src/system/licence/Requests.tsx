import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { StepUpDialog } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useEffect, useRef, useState } from 'react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { PageError } from '../../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../../shared/Dialog.tsx';
import { requestKinds, useLicenceApi, type PreparedRequest, type RequestForm, type RequestKind } from './licenceApi.ts';

export const requestsKey = ['system', 'licence', 'requests'] as const;
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';
const emptyForm: RequestForm = { kind: 'activation', activationCode: '', message: '', country: '' };

/** The text as it would be read: the same data as the bytes that leave, one field a line. */
const readable = (document: string): string => JSON.stringify(JSON.parse(document) as unknown, null, 2);

function save(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const anchor = window.document.createElement('a');
  anchor.href = url;
  anchor.download = fileName;
  anchor.click();
  URL.revokeObjectURL(url);
}

/** Request a licence: the form, the preview of everything that leaves, then a file or online; and the history. */
export function Requests({ kind = 'activation' }: { kind?: RequestKind }) {
  const t = useT('app');
  const api = useLicenceApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const [form, setForm] = useState<RequestForm>({ ...emptyForm, kind });
  const kindField = useRef<HTMLSelectElement>(null);
  // Opened from a finding: the form is further down the page.
  useEffect(() => {
    if (kind !== 'activation') {
      kindField.current?.focus();
    }
  }, [kind]);
  const [preview, setPreview] = useState<PreparedRequest | undefined>(undefined);
  const [sending, setSending] = useState(false);
  const [stopping, setStopping] = useState<string | undefined>(undefined);
  const list = useQuery({ queryKey: requestsKey, queryFn: () => api.requests() });
  const refresh = () => void queryClient.invalidateQueries({ queryKey: requestsKey });
  const prepare = useMutation({ mutationFn: () => api.prepare(form), onSuccess: setPreview, onSettled: refresh });
  const show = useMutation({ mutationFn: (id: string) => api.request(id), onSuccess: setPreview });
  const file = useMutation({
    mutationFn: async (id: string) => {
      const answer = await api.file(id);
      save(answer.blob, answer.fileName ?? `watchpoint-${id}.wprq`);
    },
    onSettled: refresh,
  });
  const submit = useMutation({
    mutationFn: (args: { request: PreparedRequest; token: string }) =>
      api.submit(args.request.id, args.request.sha256, args.token),
    onSuccess: () => {
      setPreview(undefined);
    },
    onSettled: refresh,
  });
  const close = useMutation({ mutationFn: (id: string) => api.close(id), onSettled: refresh });
  const online = list.data?.online ?? false;
  const failure = prepare.error ?? show.error ?? file.error ?? submit.error ?? close.error ?? list.error;
  const change = (part: Partial<RequestForm>) => {
    setForm({ ...form, ...part });
    setPreview(undefined);
  };

  return (
    <section className="flex flex-col gap-2 rounded border border-wp-border bg-wp-surface p-3" data-testid="requests">
      <h2 className="font-semibold">{t('config.licence.request.title')}</h2>
      {failure === null ? null : <PageError error={failure} />}
      {list.data === undefined ? null : (
        <p className="text-sm text-wp-text-muted" data-testid="licence-chip">
          {t(`config.licence.chip.${list.data.chip}`)}
        </p>
      )}
      <form
        className="flex flex-col gap-2"
        onSubmit={(event) => {
          event.preventDefault();
          prepare.mutate();
        }}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('config.licence.request.kind')}
          <select
            ref={kindField}
            className={fieldClass}
            value={form.kind}
            onChange={(event) => {
              change({ kind: event.target.value as RequestKind });
            }}
          >
            {requestKinds.map((kind) => (
              <option key={kind} value={kind}>
                {t(`config.licence.kinds.${kind}`)}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('config.licence.request.code')}
          <input
            className={fieldClass}
            dir="ltr"
            maxLength={100}
            value={form.activationCode}
            onChange={(event) => {
              change({ activationCode: event.target.value });
            }}
          />
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('config.licence.request.country')}
          <input
            className={fieldClass}
            dir="ltr"
            maxLength={2}
            value={form.country}
            onChange={(event) => {
              change({ country: event.target.value });
            }}
          />
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('config.licence.request.message')}
          <textarea
            className={fieldClass}
            maxLength={2000}
            value={form.message}
            onChange={(event) => {
              change({ message: event.target.value });
            }}
          />
        </label>
        <button type="submit" className={primaryButtonClass} disabled={prepare.isPending}>
          {t('config.licence.request.preview')}
        </button>
      </form>
      {preview === undefined ? null : (
        <div className="flex flex-col gap-2" data-testid="request-preview">
          <p className="text-sm">{t('config.licence.request.leaves')}</p>
          <pre className="max-h-64 overflow-auto border border-wp-border p-2 text-xs" dir="ltr">
            {readable(preview.document)}
          </pre>
          <p className="break-all text-xs text-wp-text-muted">
            {t('config.licence.request.fingerprint', { hash: preview.sha256 })}
          </p>
          <div className="flex gap-2">
            <button
              type="button"
              className={buttonClass}
              disabled={file.isPending}
              onClick={() => {
                file.mutate(preview.id);
              }}
            >
              {t('config.licence.request.save')}
            </button>
            {online && (preview.status === 'prepared' || preview.status === 'saved') ? (
              <button
                type="button"
                className={primaryButtonClass}
                disabled={submit.isPending}
                onClick={() => {
                  setSending(true);
                }}
              >
                {t('config.licence.request.send')}
              </button>
            ) : null}
          </div>
        </div>
      )}
      {sending && preview !== undefined ? (
        <StepUpDialog
          open
          description={t('config.licence.request.stepUp')}
          onCancel={() => {
            setSending(false);
          }}
          onVerified={(token) => {
            setSending(false);
            submit.mutate({ request: preview, token });
          }}
        />
      ) : null}
      <ConfirmDialog
        open={stopping !== undefined}
        title={t('config.licence.history.stop')}
        description={t('config.licence.history.stopConfirm')}
        confirmLabel={t('config.licence.history.stop')}
        isDestructive
        onOpenChange={(open) => {
          if (!open) {
            setStopping(undefined);
          }
        }}
        onConfirm={() => {
          if (stopping !== undefined) {
            close.mutate(stopping);
          }
          setStopping(undefined);
        }}
      />
      {list.data === undefined || list.data.items.length === 0 ? null : (
        <table className="w-full text-sm [&_td]:pe-4 [&_td]:align-top [&_th]:pe-4" data-testid="request-history">
          <thead>
            <tr>
              <th scope="col" className="text-start">
                {t('config.licence.history.date')}
              </th>
              <th scope="col" className="text-start">
                {t('config.licence.request.kind')}
              </th>
              <th scope="col" className="text-start">
                {t('config.licence.history.status')}
              </th>
              <th scope="col" className="text-start">
                {t('config.licence.history.actions')}
              </th>
            </tr>
          </thead>
          <tbody>
            {list.data.items.map((item) => (
              <tr key={item.id} data-testid={`request-${item.id}`}>
                <td>{formatDateTime(item.createdAt, { culture, timeZone, style: 'short' })}</td>
                <td>{t(`config.licence.kinds.${item.kind}`)}</td>
                <td>
                  {t(`config.licence.statuses.${item.status}`)}
                  {item.message === null ? null : (
                    <p className="whitespace-pre-wrap text-wp-text-muted">
                      <bdi>{item.message}</bdi>
                    </p>
                  )}
                </td>
                <td className="flex gap-2">
                  <button
                    type="button"
                    className={buttonClass}
                    onClick={() => {
                      show.mutate(item.id);
                    }}
                  >
                    {t('config.licence.history.open')}
                  </button>
                  {item.status === 'submitted' ? (
                    <button
                      type="button"
                      className={buttonClass}
                      disabled={close.isPending}
                      onClick={() => {
                        setStopping(item.id);
                      }}
                    >
                      {t('config.licence.history.stop')}
                    </button>
                  ) : null}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}
