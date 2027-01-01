import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useApiMutation } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { DateTimeInput, Field, Message, PasswordInput, Select, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { StepUpDialog } from '../commands/StepUpDialog.tsx';
import { deviceTitle } from '../shared/names.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { TabLink } from '../shell/TabLink.tsx';
import type { CameraExport } from './api.ts';
import { AskDialog } from './AskDialog.tsx';
import { exportsPath, formatName } from './exports.ts';

const minute = 60_000;
/** As the service takes it. */
const longestPassword = 128;

/** Asks for a file with the recordings of cameras (spec VID §10). It is made in the background; the page of the exports has it. */
export function ExportDialog(props: {
  cameras: readonly string[];
  formats: readonly string[];
  /** Whether the system can lock the file with a password. */
  password: boolean;
  /** The moment that is shown: the range begins a minute before it. */
  at: number;
  onClose(): void;
}) {
  const { cameras, formats } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const client = useQueryClient();
  const reads = useDeviceReads(cameras);
  const [from, setFrom] = useState(() => new Date(Math.floor(props.at / minute) * minute - minute));
  const [to, setTo] = useState(
    () => new Date(Math.min(from.getTime() + 5 * minute, Math.floor(Date.now() / minute) * minute)),
  );
  const [format, setFormat] = useState(formats[0] ?? '');
  const [reason, setReason] = useState('');
  const [password, setPassword] = useState('');
  const [again, setAgain] = useState('');
  const [proving, setProving] = useState(false);
  const create = useApiMutation<CameraExport>('POST', '/api/v1/video/exports');

  const ask = (stepUpToken?: string) => {
    create.mutate(
      {
        body: {
          cameras,
          from: from.toISOString(),
          to: to.toISOString(),
          format,
          ...(reason.trim() === '' ? {} : { reason: reason.trim() }),
          ...(password === '' ? {} : { password }),
          ...(stepUpToken === undefined ? {} : { stepUpToken }),
        },
      },
      {
        onSuccess: () => {
          setPassword('');
          setAgain('');
          void client.invalidateQueries({ queryKey: [exportsPath] });
        },
        onError: (error) => {
          setProving(error.code === 'identity.stepup.required' && stepUpToken === undefined);
        },
      },
    );
  };
  const names = cameras.map((camera) => {
    const data = reads.get(camera)?.data;
    return data ? deviceTitle(data, culture) : t('video.wall.unknown');
  });
  const list = new Intl.ListFormat(culture).format(names);

  if (create.data !== undefined) {
    return (
      <AskDialog
        title={t('video.export.asked')}
        description={t(
          create.data.state === 'awaitingApproval' ? 'video.export.needsSecond' : 'video.export.background',
        )}
        confirmLabel={t('video.close')}
        onAsk={props.onClose}
        onClose={props.onClose}
      >
        <TabLink to="/video/exports" className="text-sm underline">
          {t('video.export.list')}
        </TabLink>
      </AskDialog>
    );
  }
  if (proving) {
    return (
      <StepUpDialog
        open
        description={t('video.export.stepUp')}
        onCancel={() => {
          setProving(false);
          create.reset();
        }}
        onVerified={(token) => {
          setProving(false);
          ask(token);
        }}
      />
    );
  }
  const { error } = create;
  const noReason = error instanceof ApiError && error.fieldErrors.some(({ path }) => path === '/reason');
  const differ = password !== again;
  const wrong = to <= from;
  return (
    <AskDialog
      title={t('video.export.title')}
      description={t('video.export.of', { cameras: list })}
      confirmLabel={t('video.export.ask')}
      confirmDisabled={wrong || differ || create.isPending}
      error={noReason ? undefined : error}
      onClose={props.onClose}
      onAsk={() => {
        ask();
      }}
    >
      <div className="flex flex-col gap-4 text-sm">
        <label className="flex flex-col gap-1.5">
          <span className="font-semibold">{t('video.export.from')}</span>
          <DateTimeInput timeZone={timeZone} value={from} onChange={setFrom} />
        </label>
        <label className="flex flex-col gap-1.5">
          <span className="font-semibold">{t('video.export.to')}</span>
          <DateTimeInput timeZone={timeZone} value={to} onChange={setTo} />
        </label>
        {wrong && <Message tone="error">{t('video.export.wrongRange')}</Message>}
        {formats.length > 1 && (
          <Field label={t('video.export.format')}>
            <Select
              value={format}
              onChange={(event) => {
                setFormat(event.target.value);
              }}
            >
              {formats.map((one) => (
                <option key={one} value={one}>
                  {formatName(one)}
                </option>
              ))}
            </Select>
          </Field>
        )}
        <Field label={t('video.export.reason')}>
          <TextInput
            maxLength={500}
            aria-invalid={noReason}
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
          />
        </Field>
        {noReason && <Message tone="error">{t('video.export.reasonNeeded')}</Message>}
        {props.password && (
          <>
            {(
              [
                ['password', password, setPassword],
                ['passwordAgain', again, setAgain],
              ] as const
            ).map(([name, value, set]) => (
              <Field key={name} label={t(`video.export.${name}`)}>
                <PasswordInput
                  autoComplete="new-password"
                  maxLength={longestPassword}
                  value={value}
                  onChange={(event) => {
                    set(event.target.value);
                  }}
                />
              </Field>
            ))}
            {differ && again !== '' && <Message tone="error">{t('video.export.passwordsDiffer')}</Message>}
          </>
        )}
      </div>
    </AskDialog>
  );
}
