import { useApiQuery } from '@watchpoint/api-client/react';
import { ConfirmDialog } from '@watchpoint/ui';
import { X } from 'lucide-react';
import { useRef, useState } from 'react';
import type { Page } from '../shared/queries.ts';
import { fileTypes, maxFileBytes, maxFiles, refusalOf } from './files.tsx';
import { useAlarmText } from './text.ts';

interface Named {
  id: string;
  login?: string;
  displayName?: string | null;
  name?: string | { default?: string } | null;
}

const nameOf = (item: Named) =>
  item.displayName ?? (typeof item.name === 'string' ? item.name : item.name?.default) ?? item.login ?? item.id;

export interface TransferTarget {
  user?: string;
  group?: string;
  message?: string;
}

/** Transfer to a user or a group (UIO §8), with an optional message. */
export function TransferDialog(props: {
  open: boolean;
  onOpenChange(open: boolean): void;
  onTransfer(target: TransferTarget): void;
}) {
  const { t } = useAlarmText();
  const [kind, setKind] = useState<'user' | 'group'>('user');
  const [target, setTarget] = useState('');
  const [message, setMessage] = useState('');
  const users = useApiQuery<Page<Named>>(
    '/api/v1/users',
    { query: { limit: 500 } },
    { enabled: props.open, retry: false },
  );
  const groups = useApiQuery<Page<Named>>('/api/v1/user-groups', undefined, { enabled: props.open, retry: false });
  const options = (kind === 'user' ? users.data?.items : groups.data?.items) ?? [];
  return (
    <ConfirmDialog
      open={props.open}
      onOpenChange={(open) => {
        props.onOpenChange(open);
        if (!open) {
          setTarget('');
          setMessage('');
        }
      }}
      title={t('alarms.transfer.title')}
      description={t('alarms.transfer.to')}
      confirmLabel={t('alarms.transfer.confirm')}
      confirmDisabled={target === ''}
      onConfirm={() =>
        props.onTransfer({
          [kind]: target,
          ...(message.trim() === '' ? {} : { message: message.trim() }),
        })
      }
    >
      <div className="flex flex-col gap-2 text-sm" data-testid="transfer-dialog">
        <div role="radiogroup" aria-label={t('alarms.transfer.to')} className="flex gap-3">
          {(['user', 'group'] as const).map((k) => (
            <label key={k} className="flex items-center gap-1">
              <input
                type="radio"
                name="transfer-kind"
                data-testid={`transfer-kind-${k}`}
                checked={kind === k}
                onChange={() => {
                  setKind(k);
                  setTarget('');
                }}
              />
              {t(`alarms.transfer.${k}`)}
            </label>
          ))}
        </div>
        <label className="flex flex-col">
          {t(`alarms.transfer.${kind}`)}
          <select
            data-testid="transfer-target"
            className="rounded border border-wp-border px-1"
            value={target}
            onChange={(e) => setTarget(e.target.value)}
          >
            <option value="">{t('alarms.transfer.pick')}</option>
            {options.map((item) => (
              <option key={item.id} value={item.id}>
                {nameOf(item)}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col">
          {t('alarms.transfer.message')}
          <input
            data-testid="transfer-message"
            className="rounded border border-wp-border px-1"
            value={message}
            onChange={(e) => setMessage(e.target.value)}
          />
        </label>
      </div>
    </ConfirmDialog>
  );
}

/** Shelve durations offered; the server refuses more than the rule's and the permission's maximum (`alarms.shelve.too_long`). */
export const shelveMinutes = [15, 60, 240, 480, 1440] as const;

/** The durations up to the longest allowed, which is one of them when it lies between two. */
export function shelveChoices(maxSeconds: number | undefined): readonly number[] {
  if (maxSeconds === undefined) {
    return shelveMinutes;
  }
  const longest = Math.floor(maxSeconds / 60);
  const choices: number[] = shelveMinutes.filter((m) => m <= longest);
  return longest < Math.max(...shelveMinutes) && longest > 0 && !choices.includes(longest)
    ? [...choices, longest]
    : choices;
}

export function ShelveDialog(props: {
  open: boolean;
  /** The longest the reader may shelve this alarm. */
  maxSeconds?: number | undefined;
  onOpenChange(open: boolean): void;
  onShelve(durationSeconds: number, reason: string): void;
}) {
  const { t } = useAlarmText();
  const choices = shelveChoices(props.maxSeconds);
  const [picked, setMinutes] = useState<number>(60);
  const minutes = choices.includes(picked) ? picked : (choices[choices.length - 1] ?? 0);
  const [reason, setReason] = useState('');
  return (
    <ConfirmDialog
      open={props.open}
      onOpenChange={(open) => {
        props.onOpenChange(open);
        if (!open) {
          setReason('');
        }
      }}
      title={t('alarms.shelve.title')}
      description={t('alarms.shelve.duration')}
      confirmLabel={t('alarms.shelve.confirm')}
      confirmDisabled={reason.trim() === '' || minutes === 0}
      onConfirm={() => props.onShelve(minutes * 60, reason.trim())}
    >
      <div className="flex flex-col gap-2 text-sm" data-testid="shelve-dialog">
        <label className="flex flex-col">
          {t('alarms.shelve.duration')}
          <select
            data-testid="shelve-duration"
            className="rounded border border-wp-border px-1"
            value={minutes}
            onChange={(e) => setMinutes(Number(e.target.value))}
          >
            {choices.map((m) => (
              <option key={m} value={m}>
                {m % 60 !== 0 ? t('alarms.shelve.minutes', { count: m }) : t('alarms.shelve.hours', { count: m / 60 })}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col">
          {t('alarms.shelve.reason')}
          <input
            data-testid="shelve-reason"
            required
            aria-required="true"
            className="rounded border border-wp-border px-1"
            value={reason}
            onChange={(e) => setReason(e.target.value)}
          />
        </label>
      </div>
    </ConfirmDialog>
  );
}

/**
 * Close (UIO §8): the report is mandatory once the server answered `alarms.close.report_required`; closing is
 * blocked while mandatory procedure steps are unanswered.
 */
export function CloseDialog(props: {
  open: boolean;
  onOpenChange(open: boolean): void;
  reportRequired: boolean;
  /** Labels of the mandatory reachable steps without an answer. */
  missingSteps: readonly string[];
  onClose(report: string | undefined): void;
}) {
  const { t } = useAlarmText();
  const [report, setReport] = useState('');
  const blocked = props.missingSteps.length > 0;
  return (
    <ConfirmDialog
      open={props.open}
      onOpenChange={props.onOpenChange}
      title={t('alarms.close.title')}
      description={
        blocked ? t('alarms.close.blocked', { steps: props.missingSteps.join(', ') }) : t('alarms.close.report')
      }
      confirmLabel={t('alarms.close.confirm')}
      confirmDisabled={blocked || (props.reportRequired && report.trim() === '')}
      onConfirm={() => props.onClose(report.trim() === '' ? undefined : report.trim())}
    >
      <label className="flex flex-col text-sm" data-testid="close-dialog">
        {props.reportRequired ? t('alarms.close.reportRequired') : t('alarms.close.report')}
        <textarea
          data-testid="close-report"
          aria-required={props.reportRequired}
          className="min-h-20 rounded border border-wp-border px-1"
          value={report}
          disabled={blocked}
          onChange={(e) => setReport(e.target.value)}
        />
      </label>
    </ConfirmDialog>
  );
}

/** Comment length limit of the API (`alarms.comment.length`). */
export const maxComment = 2000;

export function CommentBox(props: {
  allowed: boolean;
  pending: boolean;
  /** Sends the files, then the comment; `onFile` says which file is on its way. */
  onSend(text: string, files: readonly File[], onFile: (n: number) => void): Promise<boolean>;
}) {
  const { t, culture } = useAlarmText();
  const [text, setText] = useState('');
  const [files, setFiles] = useState<File[]>([]);
  const [refused, setRefused] = useState<string>();
  const [sending, setSending] = useState<number>();
  const picker = useRef<HTMLInputElement>(null);
  const tooLong = text.length > maxComment;
  const busy = props.pending || sending !== undefined;

  const add = (chosen: readonly File[]) => {
    const good = chosen.filter((file) => refusalOf(file) === undefined);
    const bad = chosen.filter((file) => refusalOf(file) !== undefined).map((file) => file.name);
    const all = [...files, ...good];
    setFiles(all.slice(0, maxFiles));
    setRefused(
      bad.length > 0
        ? t('alarms.files.refused', {
            names: new Intl.ListFormat(culture).format(bad),
            max: maxFileBytes / 1024 / 1024,
          })
        : all.length > maxFiles
          ? t('alarms.files.tooMany', { max: maxFiles })
          : undefined,
    );
  };

  const send = async () => {
    setSending(0);
    try {
      if (await props.onSend(text.trim(), files, setSending)) {
        setText('');
        setFiles([]);
        setRefused(undefined);
      }
    } finally {
      setSending(undefined);
    }
  };

  return (
    <form
      className="flex flex-col gap-1 text-sm"
      aria-label={t('alarms.comment.label')}
      onSubmit={(e) => {
        e.preventDefault();
        if (text.trim() !== '' && !tooLong && !busy) {
          void send();
        }
      }}
    >
      <label className="flex flex-col">
        {t('alarms.comment.label')}
        <textarea
          data-testid="comment-text"
          aria-invalid={tooLong}
          disabled={!props.allowed}
          readOnly={busy}
          aria-describedby={props.allowed ? 'alarm-comment-length' : 'alarm-comment-refused'}
          className="min-h-16 rounded border border-wp-border px-1"
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
      </label>
      {props.allowed ? null : (
        <span id="alarm-comment-refused" data-testid="comment-refused" className="text-wp-text-muted">
          {t('alarms.refused.comment')}
        </span>
      )}
      {files.length === 0 ? null : (
        <ul aria-label={t('alarms.files.title')} data-testid="comment-files" className="flex flex-col gap-1">
          {files.map((file, index) => (
            <li key={`${index}-${file.name}`} className="flex items-center gap-1">
              <bdi>{file.name}</bdi>
              <button
                type="button"
                aria-label={t('alarms.files.removeName', { name: file.name })}
                data-testid="comment-file-remove"
                className="rounded p-0.5 hover:bg-wp-surface-raised"
                disabled={busy}
                onClick={() => setFiles(files.filter((f) => f !== file))}
              >
                <X className="h-3 w-3" aria-hidden="true" />
              </button>
            </li>
          ))}
        </ul>
      )}
      {files.length > 0 && text.trim() === '' ? (
        <span data-testid="comment-needs-text" className="text-xs text-wp-text-muted">
          {t('alarms.files.needsText')}
        </span>
      ) : null}
      {refused === undefined ? null : (
        <span role="alert" data-testid="comment-files-refused" className="text-xs text-wp-state-alarm">
          {refused}
        </span>
      )}
      <span role="status" data-testid="comment-sending" className="text-xs text-wp-text-muted">
        {sending === undefined || sending === 0 ? '' : t('alarms.files.sending', { n: sending, count: files.length })}
      </span>
      <div className="flex items-center justify-between gap-2">
        <span
          id="alarm-comment-length"
          data-testid="comment-length"
          className={`text-xs ${tooLong ? 'text-wp-state-alarm' : 'text-wp-text-muted'}`}
        >
          {tooLong
            ? t('alarms.comment.tooLong', { max: maxComment })
            : t('alarms.comment.length', { count: text.length, max: maxComment })}
        </span>
        <span className="flex gap-1">
          <input
            ref={picker}
            type="file"
            multiple
            hidden
            accept={fileTypes.join(',')}
            aria-label={t('alarms.files.attach')}
            data-testid="comment-file-picker"
            onChange={(e) => {
              add([...(e.target.files ?? [])]);
              // The same file can be chosen again after it was removed.
              e.target.value = '';
            }}
          />
          <button
            type="button"
            data-testid="comment-attach"
            disabled={!props.allowed || busy || files.length >= maxFiles}
            className="rounded border border-wp-border px-2 disabled:cursor-not-allowed disabled:opacity-50"
            onClick={() => picker.current?.click()}
          >
            {t('alarms.files.attach')}
          </button>
          <button
            type="submit"
            data-testid="comment-send"
            disabled={!props.allowed || text.trim() === '' || tooLong || busy}
            className="rounded border border-wp-border px-2 disabled:cursor-not-allowed disabled:opacity-50"
          >
            {t('alarms.comment.send')}
          </button>
        </span>
      </div>
    </form>
  );
}
