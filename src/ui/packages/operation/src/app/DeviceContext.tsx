import { Fragment } from 'react';

import { useOperation } from './context.tsx';
import type { Moment } from './extensions.ts';

/** What the extensions show of a device where it is looked at, e.g. the video of its cameras. */
export function DeviceContext({ deviceId, moment }: { deviceId: string; moment?: Moment }) {
  const { extensions } = useOperation();
  return extensions.map((extension) => (
    <Fragment key={extension.id}>{extension.deviceContext?.(deviceId, moment)}</Fragment>
  ));
}
