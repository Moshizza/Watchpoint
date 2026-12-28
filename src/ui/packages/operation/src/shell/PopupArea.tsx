import { Fragment } from 'react';
import { useOperation } from '../app/context.tsx';
import { popupLayers } from '../app/extensions.ts';
import { useLocked } from '../shared/locked.ts';

/**
 * The one place for what comes up on the screen (spec UIO §9.2), beside the work and below the dialogs: a question to the operator, then alarms, then what automations show.
 * It takes no focus and lets clicks through where it has no card. A locked screen shows nothing.
 */
export function PopupArea() {
  const { extensions, layout } = useOperation();
  const locked = useLocked();
  if (layout === 'panel' || locked) {
    return null;
  }
  return (
    <div
      data-testid="popups"
      className="pointer-events-none fixed end-4 top-16 z-40 flex max-h-[calc(100vh-5rem)] w-80 max-w-[calc(100vw-2rem)] flex-col gap-2 overflow-y-auto [&>*]:pointer-events-auto [&>*]:shrink-0"
    >
      {popupLayers.map((layer) => (
        <Fragment key={layer}>
          {extensions.map((extension) => (
            <Fragment key={extension.id}>{extension.popups?.[layer]}</Fragment>
          ))}
        </Fragment>
      ))}
    </div>
  );
}
