import { Button, Field, Message, TextArea, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { useOperationText } from '../commands/text.ts';
import { useAddNote, useDownloadExport, useEventExport } from './hooks.ts';

export interface ExportButtonProps {
  /** The body's `query` of `POST /api/v1/events/export` (the current history query, EVT §9). */
  query: Record<string, unknown>;
}

/** Export of the current query as CSV or XLSX: starts the job, shows progress, then offers the download (UIO-U-093). */
export function ExportButton({ query }: ExportButtonProps) {
  const { t, errorText } = useOperationText();
  const { start, job } = useEventExport();
  const download = useDownloadExport();
  const [format, setFormat] = useState<'csv' | 'xlsx'>('csv');
  const run = (f: 'csv' | 'xlsx') => {
    setFormat(f);
    start.mutate({ body: { query, format: f } });
  };
  return (
    <div className="flex items-center gap-2" data-testid="event-export">
      <span className="text-sm">{t('eventJournal.export.title')}</span>
      {(['csv', 'xlsx'] as const).map((f) => (
        <Button
          key={f}
          data-testid={`event-export-${f}`}
          disabled={start.isPending || job?.status === 'running'}
          onClick={() => run(f)}
        >
          {t(`eventJournal.export.${f}`)}
        </Button>
      ))}
      {job?.status === 'running' ? (
        <span role="status" className="text-xs">
          {t('eventJournal.export.running', { progress: job.progress })}
        </span>
      ) : null}
      {job?.status === 'succeeded' ? (
        <Button variant="primary" data-testid="event-export-download" onClick={() => void download(job.jobId, format)}>
          {t('eventJournal.export.ready')}
        </Button>
      ) : null}
      {/* eslint-disable-next-line no-restricted-syntax -- a mutation has no loaded data to keep. */}
      {job?.status === 'failed' || start.isError ? (
        <Message tone="error">{start.error ? errorText(start.error) : t('eventJournal.export.failed')}</Message>
      ) : null}
    </div>
  );
}

export interface NoteFormProps {
  /** Pre-filled on the device page (UIO §11: optional device and location). */
  device?: string;
}

/** "Add note": the note appears in the journal as an operator event (UIO-U-094). */
export function NoteForm({ device }: NoteFormProps) {
  const { t, errorText } = useOperationText();
  const add = useAddNote();
  const [open, setOpen] = useState(false);
  const [text, setText] = useState('');
  const [deviceId, setDeviceId] = useState(device ?? '');
  const [location, setLocation] = useState('');
  if (!open) {
    return (
      <div className="flex items-center gap-2">
        <Button
          data-testid="event-note-add"
          onClick={() => {
            add.reset();
            setOpen(true);
          }}
        >
          {t('eventJournal.note.add')}
        </Button>
        {add.isSuccess ? (
          <span role="status" className="text-xs">
            {t('eventJournal.note.saved')}
          </span>
        ) : null}
      </div>
    );
  }
  const save = () =>
    add.mutate(
      {
        body: {
          text: text.trim(),
          ...(deviceId.trim() === '' ? {} : { device: deviceId.trim() }),
          ...(location.trim() === '' ? {} : { location: location.trim() }),
        },
      },
      {
        onSuccess: () => {
          setOpen(false);
          setText('');
        },
      },
    );
  return (
    <form
      data-testid="event-note-form"
      className="flex w-full max-w-xl flex-col gap-3 rounded-lg border border-wp-border bg-wp-surface p-4"
      onSubmit={(e) => {
        e.preventDefault();
        save();
      }}
    >
      <Field label={t('eventJournal.note.text')}>
        <TextArea
          data-testid="event-note-text"
          required
          maxLength={2000}
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
      </Field>
      <Field label={t('eventJournal.note.device')}>
        <TextInput data-testid="event-note-device" value={deviceId} onChange={(e) => setDeviceId(e.target.value)} />
      </Field>
      <Field label={t('eventJournal.note.location')}>
        <TextInput data-testid="event-note-location" value={location} onChange={(e) => setLocation(e.target.value)} />
      </Field>
      <div className="flex justify-end gap-2">
        <Button onClick={() => setOpen(false)}>{t('dialog.cancel')}</Button>
        <Button
          type="submit"
          variant="primary"
          data-testid="event-note-save"
          disabled={text.trim() === '' || add.isPending}
        >
          {t('eventJournal.note.save')}
        </Button>
      </div>
      {add.error ? <Message tone="error">{errorText(add.error)}</Message> : null}
    </form>
  );
}
