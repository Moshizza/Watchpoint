import { useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { Link } from 'react-router';
import { type Schema, result } from '../api.ts';
import { useAction } from '../shared/forms.tsx';
import { may, useApi, useMe } from '../shared/session.tsx';
import { RemarkForm } from './Flags.tsx';

/** What the team decides about a site: its flags, its licence, and whether it runs twice. */
export function SiteWork({ site }: { site: Schema['InstallationView'] }) {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const queries = useQueryClient();
  const { busy, error, run } = useAction();
  if (!may(me, 'reviewRequests')) {
    return null;
  }
  return (
    <section aria-labelledby="work" className="flex flex-col gap-3">
      <h2 id="work" className="font-semibold">
        {t('siteWork.title')}
      </h2>
      {(site.openFlags ?? 0) > 0 && (
        <Link to="/flags" className="self-start underline">
          {t('siteWork.flags', { count: site.openFlags ?? 0 })}
        </Link>
      )}
      {site.licence && !site.licence.revoked && may(me, 'issueLicences') && (
        <Link to={`/licences/${encodeURIComponent(site.licence.licenceId)}/revoke`} className="self-start underline">
          {t('revoke.do')}
        </Link>
      )}
      <p>{t(site.duplicate ? 'siteWork.isDuplicate' : 'siteWork.isNotDuplicate')}</p>
      <RemarkForm
        key={String(site.duplicate)}
        action={t(site.duplicate ? 'siteWork.notDuplicate' : 'siteWork.duplicate')}
        busy={busy}
        error={error}
        submit={(remark) =>
          void run(async () => {
            await result(
              api.client.PUT('/api/v1/installations/{id}/duplicate', {
                params: { path: { id: site.id } },
                body: { duplicate: !site.duplicate, remark },
              }),
            );
            await queries.invalidateQueries({ queryKey: ['sites'] });
          })
        }
      />
    </section>
  );
}
