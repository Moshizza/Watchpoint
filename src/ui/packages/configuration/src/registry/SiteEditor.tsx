import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { Card } from '@watchpoint/ui';
import { useState } from 'react';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { GeometryForm, type PendingTexts } from './DeviceValues.tsx';
import { NameField } from './fields.tsx';
import { PlaceFields } from './places.tsx';
import { useSiteRecord } from './queries.ts';
import { siteObjectType } from './registryTypes.ts';

/**
 * `/config/locations/site` (UIF §8): name, time zone, address and coordinates of the site. What another time zone moves is a
 * warning of the draft (CFG §4): it stands at the field once saved, and whoever publishes confirms it.
 */
export function SiteEditor() {
  const t = useT('app');
  const site = useSiteRecord();
  const [pending, setPending] = useState<PendingTexts>({});
  if (site.data === undefined) {
    return <ConfigPage path="/config/locations" title={t('config.registry.types.site')} error={site.error} />;
  }
  const live = site.data;
  return (
    <ObjectEditor
      objectType={siteObjectType}
      id={live.id}
      title={t('config.registry.types.site')}
      invalid={Object.keys(pending).length > 0}
      onRevert={() => {
        setPending({});
      }}
    >
      {(parts) => (
        <div className="flex flex-col gap-3">
          <Card>
            {' '}
            <NameField parts={parts} label={t('config.registry.columns.name')} />
            <PlaceFields parts={parts} />
            <TabLink to="/config/appearance">{t('config.appearance.open')}</TabLink>
          </Card>{' '}
          <GeometryForm
            parts={parts}
            member="coordinates"
            live={live.coordinates}
            pending={pending}
            onPending={setPending}
          >
            <p className="text-sm text-wp-text-muted">{t('config.registry.locations.point.forAll')}</p>
          </GeometryForm>
        </div>
      )}
    </ObjectEditor>
  );
}
