import { useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { Message } from '@watchpoint/ui';
import { useEffect, useId, useRef } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { registryKeys } from '../registry/queries.ts';
import type { ConnectionRecord, Message as MessageText } from './integrationsApi.ts';
import { integrationKeys } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** What the registry refused of an inventory: how many, the first ones with their reasons, and how many hang on them. */
export function LeftOut(props: {
  leftOut: { refused: number; dependent: number; first: { nativeId: string; name: string; reason: MessageText }[] };
  packageId: string | undefined;
  testId: string;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const { leftOut } = props;
  return (
    <div data-testid={props.testId} className="flex flex-col gap-1">
      <p>{t('config.integrations.inventory.leftOut', { count: leftOut.refused })}</p>
      <ul className="list-disc ps-5">
        {leftOut.first.map((item, index) => (
          // One device can have two links that are refused.
          <li key={index}>
            {t('config.integrations.inventory.item', {
              name: item.name,
              nativeId: item.nativeId,
              reason: texts.message(item.reason, props.packageId),
            })}
          </li>
        ))}
      </ul>
      {leftOut.first.some((item) => item.reason.key === 'errors.common.validation.failed') ? (
        <p>{t('config.integrations.inventory.values')}</p>
      ) : null}
      {leftOut.refused > leftOut.first.length ? (
        <p>{t('config.integrations.inventory.more', { count: leftOut.refused - leftOut.first.length })}</p>
      ) : null}
      {leftOut.dependent > 0 ? (
        <p>{t('config.integrations.inventory.dependent', { count: leftOut.dependent })}</p>
      ) : null}
    </div>
  );
}

/** How far the inventory of a connection is taken over, why the last one was not, and what was refused (UIF §7.3); nothing when all is in. */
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
  const leftOut = status.inventory?.leftOut ?? null;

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

  if (run === null && failure === null && leftOut === null) {
    return null;
  }
  const progress = run?.progress ?? null;
  return (
    <div data-testid="connection-inventory" className="flex flex-col gap-2 text-sm">
      {failure === null ? null : (
        <Message tone="error">
          {t('config.integrations.inventory.failed', {
            at: formatDateTime(failure.at, { culture, timeZone, style: 'medium' }),
            reason: texts.message(failure.reason, packageId),
          })}{' '}
          {t('config.integrations.inventory.again')}
        </Message>
      )}
      {leftOut === null ? null : (
        <LeftOut leftOut={leftOut} packageId={packageId} testId="connection-inventory-left-out" />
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
