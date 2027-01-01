import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { Schemas } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { ConfirmDialog } from '@watchpoint/ui';
import { useRef, useState } from 'react';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useSystemApi } from './systemApi.ts';

type BiDatabase = Schemas['BiDatabaseDto'];

const biAccessKey = ['system', 'biAccess'] as const;
const cardClass = 'flex flex-col gap-2 rounded border border-wp-border bg-wp-surface p-3 text-sm';

/** The password, once: it is only in the state of this page and gone when the dialog closes. */
function PasswordDialog(props: { password: string; onClose(): void }) {
  const t = useT('app');
  const [copied, setCopied] = useState<'yes' | 'byHand' | undefined>(undefined);
  const shown = useRef<HTMLOutputElement>(null);
  const copy = async () => {
    try {
      // Missing on a page without HTTPS, and the browser can refuse it.
      await navigator.clipboard.writeText(props.password);
      setCopied('yes');
    } catch {
      if (shown.current !== null) {
        window.getSelection()?.selectAllChildren(shown.current);
      }
      setCopied('byHand');
    }
  };
  return (
    <Dialog
      title={t('config.biAccess.passwordTitle')}
      onClose={props.onClose}
      testId="bi-password"
      footer={
        <button type="button" className={primaryButtonClass} onClick={props.onClose}>
          {t('dialog.close')}
        </button>
      }
    >
      <p className="text-sm">{t('config.biAccess.passwordOnce')}</p>
      <div className="flex items-center gap-2">
        <output
          ref={shown}
          className="font-mono text-sm break-all select-all"
          data-testid="bi-password-value"
          dir="ltr"
        >
          {props.password}
        </output>
        <button type="button" className={buttonClass} onClick={() => void copy()}>
          {copied === 'yes' ? t('config.biAccess.copied') : t('config.biAccess.copy')}
        </button>
      </div>
      {copied === 'byHand' ? (
        <p className="text-sm text-wp-state-warning-fg" role="status">
          {t('config.biAccess.copyByHand')}
        </p>
      ) : null}
    </Dialog>
  );
}

/** What an administrator of the database runs where the node may not. */
function Commands(props: { title: string; text: string }) {
  return (
    <div className="flex flex-col gap-1">
      <h3>{props.title}</h3>
      <pre className="overflow-x-auto rounded border border-wp-border p-2 font-mono text-xs select-all" dir="ltr">
        {props.text}
      </pre>
    </div>
  );
}

/** One database: how to reach it, and what stands in the way. */
function DatabaseCard(props: { database: BiDatabase; role: string }) {
  const t = useT('app');
  const { database, role } = props;
  const commands = database.commands;
  return (
    <section className={cardClass} data-testid={`bi-database-${database.name}`}>
      <h2 className="font-semibold">{t('config.biAccess.connect')}</h2>
      <dl className="grid grid-cols-[auto_1fr] gap-x-3">
        <dt>{t('config.biAccess.server')}</dt>
        <dd>
          <bdi>{database.host}</bdi>
        </dd>
        <dt>{t('config.biAccess.port')}</dt>
        <dd>
          <bdi>{String(database.port)}</bdi>
        </dd>
        <dt>{t('config.biAccess.database')}</dt>
        <dd>
          <bdi>{database.name}</bdi>
        </dd>
        <dt>{t('config.biAccess.user')}</dt>
        <dd>
          <bdi>{role}</bdi>
        </dd>
      </dl>
      <p className="text-wp-text-muted">{t('config.biAccess.serverNote')}</p>
      <p>{t('config.biAccess.connections', { count: Number(database.connections) })}</p>
      {database.viewsReady ? null : <p className="text-wp-state-warning-fg">{t('config.biAccess.notReady')}</p>}
      {database.roleUnsafe ? (
        <p className="text-wp-state-alarm-fg" role="alert">
          {t('config.biAccess.unsafe', { role })}
        </p>
      ) : null}
      {database.close ? (
        <>
          <p className="text-wp-state-warning-fg">{t('config.biAccess.open', { role })}</p>
          <Commands title={t('config.biAccess.commandsClose')} text={database.close} />
        </>
      ) : null}
      {commands ? (
        <>
          <p>{t('config.biAccess.notAllowed')}</p>
          {database.enabled ? (
            <>
              <Commands title={t('config.biAccess.commandsRenew')} text={commands.renew} />
              <Commands title={t('config.biAccess.commandsDisable')} text={commands.disable} />
            </>
          ) : (
            <Commands
              title={t('config.biAccess.commandsEnable')}
              text={database.roleExists ? commands.renew : commands.enable}
            />
          )}
        </>
      ) : null}
    </section>
  );
}

/** *Configuration → System → Access for BI tools* (RPT §7.1, `admin.bi.manage`). */
export function BiAccessPage() {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const allowed = usePermission(configPermissions.biManage).allowed;
  const access = useQuery({ queryKey: biAccessKey, queryFn: () => system.biAccess(), enabled: allowed });
  const [asking, setAsking] = useState<'renew' | 'disable' | undefined>(undefined);
  const settled = () => {
    setAsking(undefined);
    void queryClient.invalidateQueries({ queryKey: biAccessKey });
  };
  const setPassword = useMutation({
    mutationFn: (version: string) => system.setBiPassword(version),
    onSettled: settled,
    gcTime: 0,
  });
  const disable = useMutation({ mutationFn: () => system.disableBi(), onSettled: settled });
  const data = access.data;
  const busy = setPassword.isPending || disable.isPending;
  const enable = () => {
    if (data !== undefined) {
      disable.reset();
      setPassword.mutate(data.version);
    }
  };
  // One of several databases can still let the role in: then it can be switched off as well.
  const anyOn = data?.databases.some((d) => d.enabled) ?? false;
  const manageable = data?.databases.every((d) => d.canManage) ?? false;
  const settable = manageable && (data?.databases.every((d) => d.viewsReady && !d.roleUnsafe) ?? false);
  return (
    <ConfigPage path="/config/bi-access" title={t('config.sections.biAccess')} error={access.error ?? undefined}>
      <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto" data-testid="bi-access">
        {setPassword.error === null ? null : <PageError error={setPassword.error} />}
        {disable.error === null ? null : <PageError error={disable.error} />}
        <div className="flex flex-col gap-1 text-sm">
          <p>{t('config.biAccess.intro')}</p>
          <p>{t('config.biAccess.scope')}</p>
          <p>{t('config.biAccess.names')}</p>
          <p>{t('config.biAccess.everybody')}</p>
        </div>
        {data === undefined ? null : (
          <>
            <section className={cardClass}>
              <p className="font-semibold" data-testid="bi-state" data-state={data.enabled ? 'on' : 'off'}>
                {data.enabled ? t('config.biAccess.on') : t('config.biAccess.off')}
              </p>
              {anyOn && manageable ? <p>{t('config.biAccess.lost')}</p> : null}
              {manageable ? (
                <div className="flex gap-2">
                  <button
                    type="button"
                    className={primaryButtonClass}
                    disabled={!settable || busy}
                    onClick={() => {
                      if (anyOn) {
                        setAsking('renew');
                      } else {
                        enable();
                      }
                    }}
                  >
                    {anyOn ? t('config.biAccess.renew') : t('config.biAccess.enable')}
                  </button>
                  {anyOn ? (
                    <button
                      type="button"
                      className={buttonClass}
                      disabled={busy}
                      onClick={() => {
                        setAsking('disable');
                      }}
                    >
                      {t('config.biAccess.disable')}
                    </button>
                  ) : null}
                </div>
              ) : null}
            </section>
            {data.databases.map((database) => (
              <DatabaseCard
                key={`${database.host}:${String(database.port)}/${database.name}`}
                database={database}
                role={data.role}
              />
            ))}
          </>
        )}
      </div>
      {setPassword.data === undefined ? null : (
        <PasswordDialog
          password={setPassword.data.password}
          onClose={() => {
            setPassword.reset();
          }}
        />
      )}
      <ConfirmDialog
        open={asking !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setAsking(undefined);
          }
        }}
        onConfirm={() => {
          if (asking === 'renew') {
            enable();
          } else {
            setPassword.reset();
            disable.mutate();
          }
        }}
        title={asking === 'renew' ? t('config.biAccess.renewTitle') : t('config.biAccess.disableTitle')}
        description={asking === 'renew' ? t('config.biAccess.renewText') : t('config.biAccess.disableText')}
        confirmLabel={asking === 'renew' ? t('config.biAccess.renew') : t('config.biAccess.disable')}
        isDestructive
        confirmDisabled={busy}
      />
    </ConfigPage>
  );
}
