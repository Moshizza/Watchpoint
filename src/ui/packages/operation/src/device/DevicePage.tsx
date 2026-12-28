import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { displayName } from '@watchpoint/model';
import { useDeviceState } from '@watchpoint/live';
import { DeviceIcon, ErrorView, StateBadge } from '@watchpoint/ui';
import { useEffect, useMemo, useState } from 'react';
import { useParams } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { DeviceActions } from '../app/DeviceActions.tsx';
import { DeviceList } from '../explorer/DeviceList.tsx';
import { usePermissions } from '../permissions/permissions.ts';
import { useErrorText } from '../shared/errors.ts';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';
import { deviceTitle, splitPropertyPath, useTypesText } from '../shared/names.ts';
import { useDevice, useLocations, useServers } from '../shared/queries.ts';
import { toBadgeState } from '../shared/states.ts';
import { useSelection } from '../shell/selection.tsx';
import { TabLink } from '../shell/TabLink.tsx';
import type { TypeDefinition } from '../shared/typeInfo.ts';
import { Attributes } from './Attributes.tsx';
import { Links } from './Links.tsx';
import { Overview } from './Overview.tsx';

/** `/devices/:id` (spec UIO §6): header and the Overview, Children, Links and Attributes tabs, plus extension tabs. */
export function DevicePage() {
  const { id = '' } = useParams();
  const t = useT('app');
  const { culture } = useCulture();
  const text = useTypesText();
  const { extensions } = useOperation();
  const errorText = useErrorText();
  const { select } = useSelection();
  const device = useDevice(id);
  const state = useDeviceState(id);
  const locations = useLocations();
  const servers = useServers();
  const [tab, setTab] = useState('overview');
  // The tab that was opened stays when a right goes: it says so itself.
  const [openedOn, setOpenedOn] = useState<string>();
  const depends = extensions.some((e) => e.deviceTabs?.some((extra) => extra.shown !== undefined));
  const { codes } = usePermissions(depends);
  const type = device.data?.type;
  const definition = useApiQuery<TypeDefinition>(
    `/api/v1/types/${type?.id ?? ''}/versions/${type?.version ?? ''}`,
    undefined,
    {
      enabled: type !== undefined && depends,
      staleTime: Infinity,
    },
  );
  const capabilities = Object.keys(definition.data?.capabilities ?? {});

  useEffect(() => {
    select(id);
  }, [id, select]);

  const breadcrumb = useMemo(() => {
    const byId = new Map((locations.data?.items ?? []).map((l) => [l.id, l]));
    const chain = [];
    for (
      let node = byId.get(device.data?.locationId ?? '');
      node !== undefined;
      node = node.parentId === null ? undefined : byId.get(node.parentId)
    ) {
      chain.unshift(node);
    }
    return chain;
  }, [locations.data, device.data?.locationId]);

  if (device.error !== null) {
    const error = errorText(device.error);
    return error.code === 'registry.device.not_found' ? (
      <NotFoundPage title={t('device.notFound')} />
    ) : (
      <ErrorView title={error.title} {...(error.traceId ? { traceId: error.traceId } : {})} />
    );
  }
  if (device.data === undefined) {
    return <p className="text-wp-text-muted">{t('device.loading')}</p>;
  }

  const data = device.data;
  const server = servers.data?.items.find((s) => s.id === data.serverId);
  const causePath = state?.cause ?? null;
  const cause =
    causePath === null
      ? undefined
      : (() => {
          const { capabilityId, propertyId } = splitPropertyPath(causePath);
          return text(`capabilities.${capabilityId}.properties.${propertyId}.name`, causePath);
        })();
  const flags = [
    data.maintenance && 'maintenance',
    !data.enabled && 'disabled',
    data.orphaned && 'orphaned',
    state?.serverUnavailable === true && 'serverUnavailable',
    (device.outdated || locations.outdated || servers.outdated) && 'outdated',
  ].filter((flag): flag is string => flag !== false);
  const tabs = [
    { id: 'overview', label: t('device.tabs.overview'), render: () => <Overview deviceId={id} /> },
    { id: 'children', label: t('device.tabs.children'), render: () => <DeviceList scope={{ parent: id }} /> },
    { id: 'links', label: t('device.tabs.links'), render: () => <Links deviceId={id} /> },
    { id: 'attributes', label: t('device.tabs.attributes'), render: () => <Attributes deviceId={id} /> },
    ...extensions.flatMap((extension) =>
      (extension.deviceTabs ?? [])
        .filter((extra) => (openedOn === id && extra.id === tab) || (extra.shown?.({ capabilities, codes }) ?? true))
        .map((extra) => ({
          id: extra.id,
          label: t(extra.labelKey),
          render: () => extra.render({ deviceId: id }),
        })),
    ),
  ];
  const active = tabs.find((candidate) => candidate.id === tab) ?? tabs[0];

  return (
    <article aria-label={deviceTitle(data, culture)} className="flex flex-col gap-4">
      <header className="flex flex-col gap-2">
        <div className="flex items-center gap-3">
          <DeviceIcon type={data.type.id.split('.').at(-1) ?? ''} className="h-6 w-6" />
          <h1 className="text-xl font-semibold">{deviceTitle(data, culture)}</h1>
          <StateBadge state={toBadgeState(state?.overall)} />
          {cause !== undefined && (
            <span className="text-sm text-wp-text-muted" data-testid="state-cause">
              {t('device.cause', { cause })}
            </span>
          )}
          <DeviceActions deviceId={id} />
        </div>
        <nav aria-label={t('device.breadcrumb')} className="flex items-center gap-1 text-sm text-wp-text-muted">
          {breadcrumb.map((location, index) => (
            <span key={location.id} className="flex items-center gap-1">
              {index > 0 && <span aria-hidden="true">/</span>}
              <TabLink to={`/explore/locations/${location.id}`} className="hover:underline">
                {displayName(location, culture)}
              </TabLink>
            </span>
          ))}
          {server !== undefined && (
            <span className="ms-3">
              {t('device.server')}: {deviceTitle(server, culture)}
            </span>
          )}
        </nav>
        {flags.length > 0 && (
          <ul className="flex gap-2" aria-label={t('device.flags.title')}>
            {flags.map((flag) => (
              <li key={flag} className="rounded bg-wp-surface-raised px-2 py-0.5 text-xs">
                {flag === 'outdated' ? t('property.stale') : t(`device.flags.${flag}`)}
              </li>
            ))}
          </ul>
        )}
      </header>
      <div role="tablist" aria-label={t('device.tabs.title')} className="flex gap-1 border-b border-wp-border">
        {tabs.map((candidate) => (
          <button
            key={candidate.id}
            type="button"
            role="tab"
            aria-selected={candidate.id === active?.id}
            className={`px-3 py-1 text-sm ${candidate.id === active?.id ? 'border-b-2 border-wp-accent font-medium' : ''}`}
            onClick={() => {
              setTab(candidate.id);
              setOpenedOn(id);
            }}
          >
            {candidate.label}
          </button>
        ))}
      </div>
      <div role="tabpanel">{active?.render()}</div>
    </article>
  );
}
