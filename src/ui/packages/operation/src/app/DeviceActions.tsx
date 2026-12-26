import { Fragment } from 'react';

import { useOperation } from './context.tsx';

/** What the extensions offer for a device. */
export function DeviceActions({ deviceId }: { deviceId: string }) {
  const { extensions } = useOperation();
  return extensions.map((extension) => <Fragment key={extension.id}>{extension.deviceActions?.(deviceId)}</Fragment>);
}
