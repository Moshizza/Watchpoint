import type { Schemas } from '@watchpoint/api-client';
import {
  Button,
  ConfirmDialog,
  Field,
  FileInput,
  IconButton,
  Message,
  Segmented,
  Select,
  TextArea,
  TextInput,
} from '@watchpoint/ui';
import { X } from 'lucide-react';
import { useRef, useState } from 'react';
import { useWholeList } from '../shared/queries.ts';
import { fileTypes, maxFileBytes, maxFiles, refusalOf } from './files.tsx';
import { useAlarmText } from './text.ts';

type User = Schemas['UserDto'];
type Group = Schemas['UserGroupDto'];

const nameOf = (item: User | Group) => ('login' in item ? item.displayName : item.name);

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
  const users = useWholeList<User>('/api/v1/users', {}, { enabled: props.open, retry: false });
  const groups = useWholeList<Group>('/api/v1/user-groups', {}, { enabled: props.open, retry: false });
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
      <div className="flex flex-col gap-4 text-sm" data-testid="transfer-dialog">
        <Segmented
          label={t('alarms.transfer.to')}
          value={kind}
          options={(['user', 'group'] as const).map((k) => ({ value: k, label: t(`alarms.transfer.${k}`) }))}
          onChange={(k) => {
            setKind(k);
            setTarget('');
          }}
        />
        <Field label={t(`alarms.transfer.${kind}`)}>
          <Select data-testid="transfer-target" value={target} onChange={(e) => setTarget(e.target.value)}>
            <option value="">{t('alarms.transfer.pick')}</option>
            {options.map((item) => (
              <option key={item.id} value={item.id}>
                {nameOf(item)}
              </option>
            ))}
          </Select>
        </Field>
        <Field label={t('alarms.transfer.message')}>
          <TextInput data-testid="transfer-message" value={message} onChange={(e) => setMessage(e.target.value)} />
        </Field>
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
      <div className="flex flex-col gap-4 text-sm" data-testid="shelve-dialog">
        <Field label={t('alarms.shelve.duration')}>
          <Select data-testid="shelve-duration" value={minutes} onChange={(e) => setMinutes(Number(e.target.value))}>
            {choices.map((m) => (
              <option key={m} value={m}>
                {m % 60 !== 0 ? t('alarms.shelve.minutes', { count: m }) : t('alarms.shelve.hours', { count: m / 60 })}
              </option>
            ))}
          </Select>
        </Field>
        <Field label={t('alarms.shelve.reason')} required>
          <TextInput data-testid="shelve-reason" required value={reason} onChange={(e) => setReason(e.target.value)} />
        </Field>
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
      <div data-testid="close-dialog">
        <Field
          label={props.reportRequired ? t('alarms.close.reportRequired') : t('alarms.close.report')}
          required={props.reportRequired}
        >
          <TextArea
            data-testid="close-report"
            rows={4}
            value={report}
            disabled={blocked}
            onChange={(e) => setReport(e.target.value)}
          />
        </Field>
      </div>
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
      className="flex flex-col gap-2 text-sm"
      aria-label={t('alarms.comment.label')}
      onSubmit={(e) => {
        e.preventDefault();
        if (text.trim() !== '' && !tooLong && !busy) {
          void send();
        }
      }}
    >
      <Field label={t('alarms.comment.label')}>
        <TextArea
          data-testid="comment-text"
          aria-invalid={tooLong}
          disabled={!props.allowed}
          readOnly={busy}
          aria-describedby={props.allowed ? 'alarm-comment-length' : 'alarm-comment-refused'}
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
      </Field>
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
              <IconButton
                label={t('alarms.files.removeName', { name: file.name })}
                variant="quiet"
                size="sm"
                data-testid="comment-file-remove"
                disabled={busy}
                onClick={() => setFiles(files.filter((f) => f !== file))}
              >
                <X aria-hidden="true" />
              </IconButton>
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
        <Message tone="error" testId="comment-files-refused">
          {refused}
        </Message>
      )}
      <span role="status" data-testid="comment-sending" className="text-xs text-wp-text-muted">
        {sending === undefined || sending === 0 ? '' : t('alarms.files.sending', { n: sending, count: files.length })}
      </span>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span
          id="alarm-comment-length"
          data-testid="comment-length"
          className={`text-xs ${tooLong ? 'font-semibold' : 'text-wp-text-muted'}`}
        >
          {tooLong
            ? t('alarms.comment.tooLong', { max: maxComment })
            : t('alarms.comment.length', { count: text.length, max: maxComment })}
        </span>
        <span className="flex gap-2">
          <FileInput
            ref={picker}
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
          <Button
            data-testid="comment-attach"
            disabled={!props.allowed || busy || files.length >= maxFiles}
            onClick={() => picker.current?.click()}
          >
            {t('alarms.files.attach')}
          </Button>
          <Button
            type="submit"
            data-testid="comment-send"
            disabled={!props.allowed || text.trim() === '' || tooLong || busy}
          >
            {t('alarms.comment.send')}
          </Button>
        </span>
      </div>
    </form>
  );
}
