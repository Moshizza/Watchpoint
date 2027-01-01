import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useDrafts } from '../../drafts/DraftProvider.tsx';
import { ConfigPage } from '../../shared/ConfigPage.tsx';
import { configPermissions } from '../../shared/routes.ts';
import { usePermission } from '../../shared/usePermission.ts';
import { ImportLicence } from './ImportLicence.tsx';
import { useLicenceApi } from './licenceApi.ts';
import { Requests } from './Requests.tsx';
import { StatusCard, UsageCards } from './StatusCards.tsx';
import { Warnings } from './Warnings.tsx';

/** *Configuration → System → Licence* (LIC §11, `config.licence`). */
export function LicencePage() {
  const t = useT('app');
  const api = useLicenceApi();
  const allowed = usePermission(configPermissions.licence).allowed;
  const { draftId, draft } = useDrafts();
  // Each click on a finding opens a new form.
  const [rehosts, setRehosts] = useState(0);
  const status = useQuery({
    queryKey: ['system', 'licence', 'status'],
    queryFn: () => api.status(),
    enabled: allowed,
    refetchInterval: 60_000,
  });
  const forecast = useQuery({
    queryKey: ['system', 'licence', 'forecast', draftId, draft?.version],
    queryFn: () => api.forecast(draftId ?? ''),
    enabled: allowed && draftId !== undefined,
  });
  return (
    <ConfigPage path="/config/licence" title={t('config.sections.licence')} error={status.error ?? undefined}>
      <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto" data-testid="licence-page">
        {status.data === undefined ? null : (
          <>
            <StatusCard
              status={status.data}
              onRehost={
                allowed
                  ? () => {
                      setRehosts(rehosts + 1);
                    }
                  : undefined
              }
            />
            <UsageCards status={status.data} forecast={forecast.data} />
          </>
        )}
        {allowed ? (
          <>
            <Warnings />
            <Requests key={rehosts} kind={rehosts === 0 ? 'activation' : 'rehost'} />
            <ImportLicence />
          </>
        ) : null}
      </div>
    </ConfigPage>
  );
}
