import { useId, useState } from 'react';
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
        <button
          key={f}
          type="button"
          data-testid={`event-export-${f}`}
          disabled={start.isPending || job?.status === 'running'}
          onClick={() => run(f)}
          className="px-2 py-1 text-sm rounded border border-wp-border cursor-pointer disabled:opacity-50"
        >
          {t(`eventJournal.export.${f}`)}
        </button>
      ))}
      {job?.status === 'running' ? (
        <span role="status" className="text-xs">
          {t('eventJournal.export.running', { progress: job.progress })}
        </span>
      ) : null}
      {job?.status === 'succeeded' ? (
        <button
          type="button"
          data-testid="event-export-download"
          onClick={() => void download(job.jobId, format)}
          className="px-2 py-1 text-sm rounded bg-wp-state-normal text-white cursor-pointer"
        >
          {t('eventJournal.export.ready')}
        </button>
      ) : null}
      {/* eslint-disable-next-line no-restricted-syntax -- a mutation has no loaded data to keep. */}
      {job?.status === 'failed' || start.isError ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {start.error ? errorText(start.error) : t('eventJournal.export.failed')}
        </span>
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
  const base = useId();
  const [open, setOpen] = useState(false);
  const [text, setText] = useState('');
  const [deviceId, setDeviceId] = useState(device ?? '');
  const [location, setLocation] = useState('');
  if (!open) {
    return (
      <div className="flex items-center gap-2">
        <button
          type="button"
          data-testid="event-note-add"
          onClick={() => {
            add.reset();
            setOpen(true);
          }}
          className="px-2 py-1 text-sm rounded border border-wp-border cursor-pointer"
        >
          {t('eventJournal.note.add')}
        </button>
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
      className="flex flex-col gap-2 p-3 rounded border border-wp-border"
      onSubmit={(e) => {
        e.preventDefault();
        save();
      }}
    >
      <label htmlFor={`${base}-text`} className="text-xs">
        {t('eventJournal.note.text')}
      </label>
      <textarea
        id={`${base}-text`}
        data-testid="event-note-text"
        required
        maxLength={2000}
        value={text}
        onChange={(e) => setText(e.target.value)}
        className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
      />
      <label htmlFor={`${base}-device`} className="text-xs">
        {t('eventJournal.note.device')}
      </label>
      <input
        id={`${base}-device`}
        data-testid="event-note-device"
        value={deviceId}
        onChange={(e) => setDeviceId(e.target.value)}
        className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
      />
      <label htmlFor={`${base}-location`} className="text-xs">
        {t('eventJournal.note.location')}
      </label>
      <input
        id={`${base}-location`}
        data-testid="event-note-location"
        value={location}
        onChange={(e) => setLocation(e.target.value)}
        className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
      />
      <div className="flex justify-end gap-2">
        <button type="button" onClick={() => setOpen(false)} className="px-2 py-1 text-sm cursor-pointer">
          {t('dialog.cancel')}
        </button>
        <button
          type="submit"
          data-testid="event-note-save"
          disabled={text.trim() === '' || add.isPending}
          className="px-2 py-1 text-sm rounded bg-wp-state-normal text-white cursor-pointer disabled:opacity-50"
        >
          {t('eventJournal.note.save')}
        </button>
      </div>
      {add.error ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {errorText(add.error)}
        </span>
      ) : null}
    </form>
  );
}
