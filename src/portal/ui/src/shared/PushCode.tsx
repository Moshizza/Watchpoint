import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { type Schema, result } from '../api.ts';
import { useFormat } from './format.ts';
import { Button, Done, Problem, useAction } from './forms.tsx';
import { useApi } from './session.tsx';

/** The code with which the site registers for messages to phones (LPT-U-142). It is shown once; whoever needs it again makes a new one. */
export function PushCode({ site }: { site: Schema['InstallationView'] }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const { busy, error, run } = useAction();
  const [code, setCode] = useState<Schema['PushCode']>();
  const [copied, setCopied] = useState(false);
  return (
    <section className="flex flex-col items-start gap-3" aria-labelledby="push">
      <h2 id="push" className="font-semibold">
        {t('push.title')}
      </h2>
      <p>{t('push.about')}</p>
      {error !== undefined && <Problem error={error} />}
      {code !== undefined && (
        <>
          <textarea
            readOnly
            dir="ltr"
            rows={6}
            aria-label={t('push.code')}
            className="w-full max-w-3xl rounded-md border border-wp-border bg-wp-bg px-3 py-2 font-mono text-sm break-all text-wp-text"
            value={code.code}
            onFocus={(event) => event.target.select()}
          />
          <p>{t('push.until', { time: format.time(code.expiresAt) })}</p>
          <Button
            look="quiet"
            onClick={() => void run(async () => navigator.clipboard.writeText(code.code).then(() => setCopied(true)))}
          >
            {t('push.copy')}
          </Button>
          {copied && <Done>{t('push.copied')}</Done>}
        </>
      )}
      <Button
        look={code === undefined ? 'main' : 'quiet'}
        disabled={busy}
        onClick={() =>
          void run(async () => {
            setCopied(false);
            setCode(
              await result(
                api.client.POST('/api/v1/installations/{id}/push-code', { params: { path: { id: site.id } } }),
              ),
            );
          })
        }
      >
        {t(code === undefined ? 'push.create' : 'push.again')}
      </Button>
    </section>
  );
}
