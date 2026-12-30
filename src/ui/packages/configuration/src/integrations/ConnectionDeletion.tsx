import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useEffect, useRef, useState } from 'react';
import { registryKeys, useNameText } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { ObjectUsers } from '../shared/ObjectUsers.tsx';
import type { ConnectionRecord } from './integrationsApi.ts';
import { integrationKeys, useIntegrationsApi } from './queries.ts';

/**
 * The deletion of a connection as its page sees it (IRT §7.1). It takes seconds with many devices and goes on when the page is closed, so
 * the server says that it runs; when the connection is gone, the page leads back to the list.
 */
export function useConnectionDeletion(connection: ConnectionRecord | undefined, problem: unknown) {
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const { currentPath, navigate } = useTabs();
  const [sent, setSent] = useState(false);
  const [deleted, setDeleted] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const running = sent || connection?.deleting === true;
  const gone = deleted || (running && problem instanceof ApiError && problem.status === 404);
  // Not from a panel beside the one in use: that one would change. It says that the connection is gone, and leads back once it is used.
  const shown =
    currentPath.split('?')[0] === `/config/integrations/connections/${encodeURIComponent(connection?.id ?? '')}`;
  useEffect(() => {
    if (gone && shown) {
      navigate('/config/integrations', { replace: true });
    }
  }, [gone, shown, navigate]);
  const run = async (id: string) => {
    setError(undefined);
    setSent(true);
    try {
      await integrations.deleteConnection(id);
      setDeleted(true);
    } catch (failure) {
      setError(failure);
      setSent(false);
    }
    await Promise.all(
      [integrationKeys.connections, registryKeys.servers, ['registry', 'devices']].map((queryKey) =>
        queryClient.invalidateQueries({ queryKey }),
      ),
    );
  };
  return { running: running || gone, gone, error, run };
}

/** "Delete" of a connection: before the person confirms, how many devices go, what uses them and what stays. */
export function DeleteConnection(props: { connection: ConnectionRecord; disabled: boolean; onDelete(): void }) {
  const t = useT('app');
  const nameText = useNameText();
  const integrations = useIntegrationsApi();
  const { connection } = props;
  const [open, setOpen] = useState(false);
  const [understood, setUnderstood] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const preview = useQuery({
    queryKey: integrationKeys.deletion(connection.id),
    queryFn: () => integrations.connectionDeletion(connection.id),
    enabled: open,
    // Counted each time it is asked: an import may have added devices.
    gcTime: 0,
    staleTime: 0,
  });
  const found = preview.isFetching ? undefined : preview.data;
  return (
    <>
      <button
        ref={button}
        type="button"
        className={buttonClass}
        disabled={props.disabled}
        onClick={() => {
          setUnderstood(false);
          setOpen(true);
        }}
      >
        {t('config.integrations.delete.action')}
      </button>
      <ConfirmDialog
        open={open}
        onOpenChange={setOpen}
        onConfirm={props.onDelete}
        title={t('config.integrations.delete.title', { name: nameText(connection.name) })}
        description={t('dialog.destructiveWarning')}
        confirmLabel={t('config.integrations.delete.action')}
        isDestructive
        confirmDisabled={found === undefined || (found.servers > 0 && !understood)}
        returnFocusTo={() => button.current}
      >
        <div className="flex max-h-[50vh] flex-col gap-3 overflow-auto text-sm" data-testid="connection-deletion">
          {preview.error !== null && !preview.isFetching ? (
            <PageError error={preview.error} />
          ) : found === undefined ? (
            <p role="status">{t('config.integrations.delete.counting')}</p>
          ) : (
            <>
              <p className="font-medium" data-testid="deletion-devices">
                {t('config.integrations.delete.goes', { devices: found.devices })}
              </p>
              {found.uses.count === 0 ? (
                <p>{t('config.integrations.delete.unused')}</p>
              ) : (
                <div>
                  <p>{t('config.integrations.delete.used', { count: found.uses.count })}</p>
                  <ObjectUsers args={{ ...found.uses }} />
                </div>
              )}
              <p>{t('config.integrations.delete.stays')}</p>
              {found.servers === 0 ? null : (
                <label className="flex items-center gap-2 font-medium">
                  <input
                    type="checkbox"
                    checked={understood}
                    onChange={(event) => {
                      setUnderstood(event.target.checked);
                    }}
                  />
                  {t('config.integrations.delete.confirm', { devices: found.devices })}
                </label>
              )}
            </>
          )}
        </div>
      </ConfirmDialog>
    </>
  );
}
