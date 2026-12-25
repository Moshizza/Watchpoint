import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { lazy, Suspense, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useNameText } from '../registry/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import type { PackageDetailsRecord, PackageRecord } from './integrationsApi.ts';
import { packageRoute } from './PackagesCatalogue.tsx';
import { compareVersions, connectionsOf, docFor, shownState } from './packageState.ts';
import { Fact, PackageProblems, PackageStateMark, SignatureMark } from './parts.tsx';
import { integrationKeys, useConnections, useIntegrationsApi, usePackage, usePackages } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

const PackageMarkdown = lazy(() => import('./PackageMarkdown.tsx'));

/** The package's documentation in the user's language, as sanitised Markdown (no HTML, no scripts, no remote images). */
export function PackageDocs(props: { record: PackageDetailsRecord }) {
  const t = useT('app');
  const { culture } = useCulture();
  const integrations = useIntegrationsApi();
  const { record } = props;
  const [picked, setPicked] = useState<string | undefined>(undefined);
  const path = picked ?? docFor(record.docs, culture);
  const doc = useQuery({
    queryKey: integrationKeys.doc(record.id, record.version, path ?? ''),
    queryFn: () => integrations.packageDoc(record.id, record.version, path ?? ''),
    enabled: path !== undefined,
    staleTime: Infinity,
  });
  if (path === undefined) {
    return <p className="text-sm text-wp-text-muted">{t('config.integrations.packages.noDocs')}</p>;
  }
  return (
    <div className="flex flex-col gap-2">
      {record.docs.length > 1 ? (
        <label className="flex items-center gap-2 text-sm">
          {t('config.integrations.packages.docFile')}
          <select
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
            value={path}
            onChange={(event) => {
              setPicked(event.target.value);
            }}
          >
            {record.docs.map((name) => (
              <option key={name} value={name}>
                {name}
              </option>
            ))}
          </select>
        </label>
      ) : null}
      {doc.error === null ? null : <PageError error={doc.error} />}
      <article className="prose max-w-none text-sm" dir="auto" data-testid="package-docs">
        <Suspense fallback={null}>
          <PackageMarkdown text={doc.data ?? ''} />
        </Suspense>
      </article>
    </div>
  );
}

/** Every version of the package with its state, enable/disable and removal. */
function Versions(props: { record: PackageRecord; all: readonly PackageRecord[] }) {
  const t = useT('app');
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const connections = useConnections().data ?? [];
  const install = usePermission('config.integrations.install');
  const [disabling, setDisabling] = useState<PackageRecord | undefined>(undefined);
  const [removing, setRemoving] = useState<PackageRecord | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const navigate = useNavigate();
  const versions = props.all
    .filter((other) => other.id === props.record.id)
    .sort((a, b) => compareVersions(b.version, a.version));
  const set = async (record: PackageRecord, enabled: boolean) => {
    setError(undefined);
    try {
      await integrations.setPackageEnabled(record.id, record.version, enabled);
    } catch (failure) {
      setError(failure);
    }
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: integrationKeys.packages }),
      queryClient.invalidateQueries({ queryKey: integrationKeys.connections }),
    ]);
  };
  const remove = async (record: PackageRecord) => {
    setError(undefined);
    try {
      await integrations.removePackage(record.id, record.version);
      if (record.version === props.record.version) {
        await navigate('/config/integrations/packages');
      }
    } catch (failure) {
      setError(failure);
    }
    await queryClient.invalidateQueries({ queryKey: integrationKeys.packages });
  };
  return (
    <section aria-label={t('config.integrations.packages.versions')} className="flex flex-col gap-2">
      <h2 className="font-medium">{t('config.integrations.packages.versions')}</h2>
      <ul className="flex flex-col gap-1 text-sm">
        {versions.map((version) => (
          <li
            key={version.version}
            className="flex flex-wrap items-center gap-2"
            data-testid={`version-${version.version}`}
          >
            {version.version === props.record.version ? (
              <strong>{version.version}</strong>
            ) : (
              <TabLink to={packageRoute(version)}>{version.version}</TabLink>
            )}
            <PackageStateMark state={shownState(version, versions)} />
            <span className="text-wp-text-muted">
              {t('config.integrations.packages.usedByCount', { count: connectionsOf(version, connections).length })}
            </span>
            {!install.allowed ? null : version.state === 'active' ? (
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.integrations.packages.disableVersion', { version: version.version })}
                onClick={() => {
                  if (connectionsOf(version, connections).length === 0) {
                    void set(version, false);
                  } else {
                    setDisabling(version);
                  }
                }}
              >
                {t('config.integrations.packages.disable')}
              </button>
            ) : version.state === 'disabled' || version.state === 'verified' ? (
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.integrations.packages.enableVersion', { version: version.version })}
                onClick={() => void set(version, true)}
              >
                {t('config.integrations.packages.enable')}
              </button>
            ) : null}
            {!install.allowed || version.source !== 'user' ? null : (
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.integrations.packages.removeVersion', { version: version.version })}
                onClick={() => {
                  setRemoving(version);
                }}
              >
                {t('config.integrations.packages.remove')}
              </button>
            )}
          </li>
        ))}
      </ul>
      {error === undefined ? null : <PageError error={error} />}
      <ConfirmDialog
        open={disabling !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setDisabling(undefined);
          }
        }}
        onConfirm={() => {
          if (disabling !== undefined) {
            void set(disabling, false);
          }
          setDisabling(undefined);
        }}
        title={t('config.integrations.packages.disableTitle')}
        description={t('config.integrations.packages.disableText', {
          count: disabling === undefined ? 0 : connectionsOf(disabling, connections).length,
        })}
        confirmLabel={t('config.integrations.packages.disable')}
      />
      <ConfirmDialog
        isDestructive
        open={removing !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setRemoving(undefined);
          }
        }}
        onConfirm={() => {
          if (removing !== undefined) {
            void remove(removing);
          }
          setRemoving(undefined);
        }}
        title={t('config.integrations.packages.removeTitle')}
        description={t('config.integrations.packages.removeText', { version: removing?.version ?? '' })}
        confirmLabel={t('config.integrations.packages.remove')}
      />
    </section>
  );
}

/** `/config/integrations/packages/:id/:version` (UIF §7.1). */
export function PackageDetailsPage() {
  const params = useParams();
  const t = useT('app');
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const details = usePackage(params['id'] ?? '', params['version'] ?? '');
  const all = usePackages().data ?? [];
  const connections = useConnections().data ?? [];
  const record = details.data;
  const title = record === undefined ? t('config.integrations.packages.package') : texts.packageName(record.id);
  if (record === undefined) {
    return (
      <ConfigPage path="/config/integrations" title={title} error={details.error}>
        <p className="text-sm text-wp-text-muted">{t('config.integrations.loading')}</p>
      </ConfigPage>
    );
  }
  const using = connectionsOf(record, connections);
  const description = texts.packageDescription(record.id);
  return (
    <ConfigPage path="/config/integrations" title={title}>
      <div className="flex flex-col gap-4 overflow-auto">
        {description === undefined ? null : <p className="text-sm">{description}</p>}
        {record.signedByDevelopmentKey ? (
          <p role="alert" className="text-sm text-wp-state-alarm-fg">
            {t('config.integrations.packages.developmentWarning')}
          </p>
        ) : null}
        <dl className="grid grid-cols-2 gap-3 md:grid-cols-4">
          <Fact label={t('config.integrations.packages.version')}>{record.version}</Fact>
          <Fact label={t('config.integrations.packages.state')}>
            <PackageStateMark state={shownState(record, all)} />
          </Fact>
          <Fact label={t('config.integrations.packages.signature')}>
            <SignatureMark record={record} />
          </Fact>
          <Fact label={t('config.integrations.packages.vendor')}>
            {record.vendor === '' ? t('config.integrations.unknown') : record.vendor}
          </Fact>
          <Fact label={t('config.integrations.packages.id')}>
            <code dir="ltr">{record.id}</code>
          </Fact>
          <Fact label={t('config.integrations.packages.source')}>
            {t(`config.integrations.packages.sources.${record.source}`)}
          </Fact>
          <Fact label={t('config.integrations.packages.licence')}>
            {record.licence.class === '' ? t('config.integrations.unknown') : record.licence.class}
          </Fact>
          <Fact label={t('config.integrations.packages.platforms')}>
            <span dir="ltr">{record.platforms.join(', ')}</span>
          </Fact>
          <Fact label={t('config.integrations.packages.isolation')}>
            {t(
              `config.integrations.packages.isolations.${record.isolation === 'inProcessAllowed' ? 'inProcessAllowed' : 'isolatedRequired'}`,
            )}
          </Fact>
        </dl>
        <section aria-label={t('config.integrations.packages.connectors')}>
          <h2 className="font-medium">{t('config.integrations.packages.connectors')}</h2>
          <ul className="flex flex-col gap-1 text-sm">
            {record.connectors.map((connector) => (
              <li key={connector.serverType}>
                {texts.typeName(connector.serverType)}
                {connector.supportedVendorVersions === '' ? null : (
                  <span className="text-wp-text-muted">
                    {' '}
                    {t('config.integrations.packages.vendorVersions', { versions: connector.supportedVendorVersions })}
                  </span>
                )}
              </li>
            ))}
          </ul>
        </section>
        <Versions record={record} all={all.length === 0 ? [record] : all} />
        <section aria-label={t('config.integrations.packages.usedBy')}>
          <h2 className="font-medium">{t('config.integrations.packages.usedBy')}</h2>
          {using.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('config.integrations.packages.unused')}</p>
          ) : (
            <ul className="text-sm">
              {using.map((connection) => (
                <li key={connection.id}>
                  <TabLink to={`/config/integrations/connections/${connection.id}`}>
                    {nameText(connection.name)}
                  </TabLink>
                </li>
              ))}
            </ul>
          )}
        </section>
        <section aria-label={t('config.integrations.packages.problems')}>
          <h2 className="font-medium">{t('config.integrations.packages.problems')}</h2>
          <PackageProblems problems={record.problems} />
        </section>
        <section aria-label={t('config.integrations.packages.docs')}>
          <h2 className="font-medium">{t('config.integrations.packages.docs')}</h2>
          <PackageDocs record={record} />
        </section>
      </div>
    </ConfigPage>
  );
}
