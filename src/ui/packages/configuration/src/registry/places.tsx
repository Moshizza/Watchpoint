import { useT } from '@watchpoint/i18n';
import { useMemo } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { Field, fieldClass, setMember } from './fields.tsx';
import { useNameText, useSiteRecord } from './queries.ts';
import type { Coordinates, LocationRecord } from './registryApi.ts';

/** IANA time zones the runtime knows. */
const timeZones = (): string[] =>
  typeof Intl.supportedValuesOf === 'function' ? Intl.supportedValuesOf('timeZone') : ['UTC'];

/** The time zone and the address of the site or of a location; `noZone` is the choice of no own time zone. */
export function PlaceFields(props: { parts: EditorParts; noZone?: string }) {
  const t = useT('app');
  const { parts } = props;
  const zone = (parts.value['timeZone'] as string | undefined) ?? '';
  // A zone of the server the browser does not list (UTC, an old name) is still shown.
  const zones = useMemo(() => [...new Set([...(zone === '' ? [] : [zone]), ...timeZones()])].sort(), [zone]);
  return (
    <>
      <Field label={t('config.registry.locations.timeZone')} pointer="/timeZone" parts={parts}>
        {(fieldId) => (
          <select
            id={fieldId}
            className={fieldClass}
            value={zone}
            onChange={(event) => {
              setMember(parts, 'timeZone', event.target.value);
            }}
          >
            {props.noZone === undefined ? null : <option value="">{props.noZone}</option>}
            {zones.map((id) => (
              <option key={id} value={id}>
                {id}
              </option>
            ))}
          </select>
        )}
      </Field>
      <Field label={t('config.registry.locations.address')} pointer="/address" parts={parts}>
        {(fieldId) => (
          <textarea
            id={fieldId}
            className={fieldClass}
            rows={2}
            value={(parts.value['address'] as string | undefined) ?? ''}
            onChange={(event) => {
              setMember(parts, 'address', event.target.value);
            }}
          />
        )}
      </Field>
    </>
  );
}

/** Which point counts for a location (REG §4): its own, else that of the nearest location around it, else the site's. */
export function PointThatCounts(props: { parts: EditorParts; locations: readonly LocationRecord[]; pending: boolean }) {
  const t = useT('app');
  const text = useNameText();
  const site = useSiteRecord().data;
  const own = props.parts.value['coordinates'] as Partial<Coordinates> | undefined;
  if (props.pending) {
    return null;
  }
  const said = (key: string, args?: Record<string, string>) => (
    <p className="text-sm text-wp-text-muted" data-testid="point-that-counts">
      {t(`config.registry.locations.point.${key}`, args)}
    </p>
  );
  if (own?.latitude !== undefined && own.longitude !== undefined) {
    return said('own');
  }
  const byId = new Map(props.locations.map((location) => [location.id, location]));
  const seen = new Set<string>();
  let around = byId.get((props.parts.value['parentId'] as string | undefined) ?? '');
  while (around !== undefined && around.coordinates == null && !seen.has(around.id)) {
    seen.add(around.id);
    around = byId.get(around.parentId ?? '');
  }
  const found = around?.coordinates ?? site?.coordinates;
  return found == null
    ? said('none')
    : said(around?.coordinates == null ? 'site' : 'around', {
        name: around === undefined ? '' : text(around.name),
        at: `${found.latitude}, ${found.longitude}`,
      });
}
