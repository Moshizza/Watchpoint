import { useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useEffect, useId, useRef } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { registryKeys } from '../registry/queries.ts';
import type { ConnectionRecord } from './integrationsApi.ts';
import { integrationKeys } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** How far the inventory of a connection is taken over, and why the last one was not (UIF §7.3); nothing when all is in. */
export function InventoryStatus(props: { connection: ConnectionRecord }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const texts = useIntegrationTexts();
  const queryClient = useQueryClient();
  const textId = useId();
  const { id, packageId, status } = props.connection;
  const run = status.inventory?.run ?? null;
  const failure = status.inventory?.failure ?? null;

  // What it brought is on this page too.
  const ran = useRef(false);
  const runs = run !== null;
  useEffect(() => {
    if (ran.current && !runs) {
      void queryClient.invalidateQueries({ queryKey: integrationKeys.servers(id) });
      void queryClient.invalidateQueries({ queryKey: integrationKeys.discovered(id) });
      void queryClient.invalidateQueries({ queryKey: registryKeys.servers });
    }
    ran.current = runs;
  }, [runs, id, queryClient]);

  if (run === null && failure === null) {
    return null;
  }
  const progress = run?.progress ?? null;
  return (
    <div data-testid="connection-inventory" className="flex flex-col gap-2 text-sm">
      {failure === null ? null : (
        <p role="alert" className="text-wp-state-alarm-fg">
          {t('config.integrations.inventory.failed', {
            at: formatDateTime(failure.at, { culture, timeZone, style: 'medium' }),
            reason: texts.message(failure.reason, packageId),
          })}{' '}
          {t('config.integrations.inventory.again')}
        </p>
      )}
      {run === null ? null : (
        <div className="flex flex-col gap-1">
          <span id={textId}>
            {progress === null
              ? t('config.integrations.inventory.reading')
              : progress.devices < progress.devicesTotal || progress.linksTotal === 0
                ? t('config.integrations.inventory.devices', {
                    done: progress.devices,
                    total: progress.devicesTotal,
                  })
                : t('config.integrations.inventory.links', {
                    devices: progress.devicesTotal,
                    done: progress.links,
                    total: progress.linksTotal,
                  })}
          </span>
          <progress
            aria-labelledby={textId}
            className="w-full"
            // Without a value the bar is indeterminate. A system without devices has nothing to count.
            max={progress === null ? 1 : Math.max(1, progress.devicesTotal + progress.linksTotal)}
            {...(progress === null ? {} : { value: progress.devices + progress.links })}
          />
        </div>
      )}
    </div>
  );
}
