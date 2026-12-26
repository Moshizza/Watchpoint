import { useApiQuery } from '@watchpoint/api-client/react';
import { useT } from '@watchpoint/i18n';
import { ErrorView } from '@watchpoint/ui';
import { useEffect } from 'react';
import { useParams } from 'react-router';

import { useDevice, useLocations } from '../shared/queries.ts';
import { useErrorText } from '../shared/errors.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useTabs } from '../shell/tabs.tsx';
import { bestPlan, chainOf } from './focus.ts';

/** "Show on plan" (spec SYN §8): goes to the best plan that shows the device, centred on it. */
export function ShowOnPlan() {
  const { device = '' } = useParams();
  const t = useT('app');
  const errorText = useErrorText();
  const plans = useApiQuery<{ items: { id: string; location?: string | null }[] }>(
    `/api/v1/synoptics/for-device/${device}`,
    undefined,
    { gcTime: 0 },
  );
  const info = useDevice(device);
  const locations = useLocations();
  const { navigate } = useTabs();
  const plan =
    plans.data === undefined || info.data === undefined || locations.data === undefined
      ? undefined
      : bestPlan(plans.data.items, chainOf(locations.data.items, info.data.locationId));
  useEffect(() => {
    if (plan !== undefined) {
      // In the place of this address: "back" must not come here again and be sent on.
      navigate(`/synoptics/${plan}?focus=${device}`, { replace: true });
    }
  }, [plan, device, navigate]);
  const failed = plans.error ?? info.error ?? locations.error;
  if (failed !== null) {
    return <ErrorView title={errorText(failed).title} />;
  }
  const waiting = plans.data === undefined || info.data === undefined || locations.data === undefined;
  return (
    <p role="status" className="p-4">
      {waiting || plan !== undefined ? t('synoptics.loading') : t('synoptics.onNoPlan')}
    </p>
  );
}

export function ShowOnPlanLink({ device }: { device: string }) {
  const t = useT('app');
  return (
    <TabLink to={`/synoptics/show/${device}`} className="text-wp-accent hover:underline">
      {t('synoptics.show')}
    </TabLink>
  );
}
