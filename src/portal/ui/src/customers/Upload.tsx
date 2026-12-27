import { useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { useNavigate } from 'react-router';
import { PortalError, result } from '../api.ts';
import { Button, Field, Problem, useAction } from '../shared/forms.tsx';
import { Title } from '../shared/Frame.tsx';
import { useApi } from '../shared/session.tsx';

/** The portal reads no longer request. */
const longest = 256 * 1024;

/** The request of a site without a connection, as the file that the site made (LPT-U-054). */
export function Upload() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const [file, setFile] = useState<File>();
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      if (file === undefined || file.size === 0 || file.size > longest) {
        throw new PortalError(400, 'portal.request.invalid');
      }
      const receipt = await result(
        api.client.POST('/api/v1/requests/upload', {
          // Byte for byte: the site signed it.
          body: file as unknown as string,
          bodySerializer: (body) => body,
          headers: { 'Content-Type': 'application/octet-stream' },
        }),
      );
      await Promise.all(['requests', 'sites'].map((key) => queries.invalidateQueries({ queryKey: [key] })));
      await navigate(`/requests/${receipt.requestId}`, { state: { uploaded: true } });
    });
  };
  return (
    <>
      <Title>{t('upload.title')}</Title>
      <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
        <p>{t('upload.text')}</p>
        <Field
          label={t('upload.file')}
          type="file"
          accept=".wprq"
          required
          onChange={(event) => setFile(event.target.files?.[0])}
        />
        {error !== undefined && <Problem error={error} />}
        <Button type="submit" disabled={busy || file === undefined}>
          {t('upload.send')}
        </Button>
      </form>
    </>
  );
}
