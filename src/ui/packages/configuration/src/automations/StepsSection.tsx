import { useT } from '@watchpoint/i18n';
import { Button } from '@watchpoint/ui';
import { Redo2, Undo2 } from 'lucide-react';
import { lazy, Suspense, useState } from 'react';
import { edgesOf } from './flow.ts';
import { StepsEditor } from './StepsEditor.tsx';
import type { FlowProps } from './stepView.tsx';
import type { useHistory } from './useHistory.ts';

// The drawing brings its library along: only who draws loads it.
const StepsDrawing = lazy(() => import('./StepsDrawing.tsx'));

/** The steps of an automation, as a list or as a drawing (AUT §9), with undo and redo of the whole automation. */
export function StepsSection(props: FlowProps & { history: ReturnType<typeof useHistory> }) {
  const t = useT('app');
  const { history, ...flow } = props;
  const [view, setView] = useState<'list' | 'drawing'>('list');
  // Edges that are not written as edges are can be shown by neither; the list then leaves them alone.
  const canDraw = edgesOf(flow.flow) !== undefined;
  const shown = canDraw ? view : 'list';
  return (
    <>
      <div className="flex flex-wrap items-center gap-2">
        <div role="group" aria-label={t('config.automations.drawing.view')} className="flex gap-1">
          {(['list', 'drawing'] as const).map((one) => (
            <Button
              key={one}
              aria-pressed={shown === one}
              size="sm"
              className="aria-pressed:bg-wp-accent aria-pressed:text-wp-accent-fg"
              disabled={one === 'drawing' && !canDraw}
              onClick={() => {
                setView(one);
              }}
            >
              {t(`config.automations.drawing.views.${one}`)}
            </Button>
          ))}
        </div>
        {(
          [
            ['undo', Undo2],
            ['redo', Redo2],
          ] as const
        ).map(([name, Icon]) => (
          <Button
            key={name}
            size="sm"
            title={t(`config.automations.drawing.${name}`)}
            aria-label={t(`config.automations.drawing.${name}`)}
            disabled={history[name] === undefined}
            onClick={() => history[name]?.()}
          >
            <Icon aria-hidden="true" className="size-4 rtl:-scale-x-100" />
          </Button>
        ))}
      </div>
      {shown === 'list' ? (
        <StepsEditor {...flow} />
      ) : (
        <Suspense fallback={<p role="status">{t('config.automations.drawing.loading')}</p>}>
          <StepsDrawing {...flow} undo={history.undo} redo={history.redo} />
        </Suspense>
      )}
    </>
  );
}
