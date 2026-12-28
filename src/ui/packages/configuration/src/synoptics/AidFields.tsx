import { useT } from '@watchpoint/i18n';
import { NumberField } from './GeometryFields.tsx';
import type { AidSettings } from './useAids.ts';

/** Grid and snapping, as the person at this workstation wants them. */
export function AidFields(props: {
  settings: AidSettings;
  /** The plan has columns and rows of its own. */
  ofPlan: boolean;
  onChange(to: Partial<AidSettings>): void;
}) {
  const t = useT('app');
  const { settings, ofPlan, onChange } = props;
  return (
    <div
      role="group"
      aria-label={t('config.synoptics.aids.title')}
      title={t('config.synoptics.aids.help')}
      className="flex flex-wrap items-center gap-3 text-sm"
    >
      {(['snap', ofPlan ? 'columns' : 'grid'] as const).map((which) => (
        <label key={which} className="flex items-center gap-1">
          <input
            type="checkbox"
            checked={settings[which] ?? true}
            onChange={(event) => {
              onChange({ [which]: event.target.checked });
            }}
          />
          {t(`config.synoptics.aids.${which}`)}
        </label>
      ))}
      {ofPlan ? null : (
        <div className="w-40">
          <NumberField
            label={t('config.synoptics.aids.size')}
            value={settings.size}
            disabled={!settings.grid}
            inline
            onChange={(size) => {
              onChange({ size });
            }}
          />
        </div>
      )}
    </div>
  );
}
