import { useCulture, useT } from '@watchpoint/i18n';
import { displayName } from '@watchpoint/model';
import { BareButton } from '@watchpoint/ui';

import { useLocations } from '../shared/queries.ts';
import { chainOf } from './focus.ts';

/** The places above a plan's own, each a way to its plan (spec SYN §8). */
export function Breadcrumbs({ location, onPlace }: { location: string; onPlace: (location: string) => void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const locations = useLocations();
  const chain = chainOf(locations.data?.items ?? [], location);
  return chain.length === 0 ? null : (
    <nav aria-label={t('synoptics.places')} className="flex items-center gap-1 text-sm text-wp-text-muted">
      {chain.map((place, index) => (
        <span key={place.id} className="flex items-center gap-1">
          {index > 0 ? <span aria-hidden="true">/</span> : null}
          {/* The plan's own place is where one is. */}
          {place.id === location ? (
            <span aria-current="page">{displayName(place, culture)}</span>
          ) : (
            <BareButton className="min-h-8 rounded px-1 hover:underline" onClick={() => onPlace(place.id)}>
              {displayName(place, culture)}
            </BareButton>
          )}
        </span>
      ))}
    </nav>
  );
}
