import { useT } from '@watchpoint/i18n';
import { Button, Checkbox, Select } from '@watchpoint/ui';
import { useRef, useState } from 'react';
import {
  mostAxes,
  presetButtons,
  sticksNow,
  usualMap,
  type AxisUse,
  type JoystickMap,
  type Reading,
} from './joystick.ts';
import { useJoystick } from './useJoystick.ts';

/** Which axis and which button does what, tried out in the same place: the cameras stand still meanwhile. */
export function JoystickPanel(props: { map: JoystickMap; onChange(map: JoystickMap): void; onClose(): void }) {
  const { map, onChange } = props;
  const t = useT('app');
  const root = useRef<HTMLElement>(null);
  const [reading, setReading] = useState<Reading>();
  const [pressed, setPressed] = useState<number>();
  useJoystick(root, map, true, (next) => {
    setReading(next);
    setPressed((last) => next.pressed.at(-1) ?? last);
  });
  const axes = Math.min(Math.max(0, ...sticksNow().map((stick) => stick.axes.length)), mostAxes);
  const row = (name: 'pan' | 'tilt' | 'zoom') => {
    const use = map[name];
    const set = (change: Partial<AxisUse>) => {
      onChange({ ...map, [name]: { ...use, ...change } });
    };
    const label = t(`video.joystick.${name}`);
    return (
      <div key={name} role="group" aria-label={label} className="flex flex-wrap items-center gap-3">
        <span className="w-32">{label}</span>
        <Select
          aria-label={t('video.joystick.axis')}
          size="sm"
          className="w-auto!"
          value={use.axis}
          onChange={(event) => {
            set({ axis: Number(event.target.value) });
          }}
        >
          <option value={-1}>{t('video.joystick.none')}</option>
          {Array.from({ length: Math.max(axes, use.axis + 1) }, (_, axis) => (
            <option key={axis} value={axis}>
              {t('video.joystick.axisNumber', { number: axis + 1 })}
            </option>
          ))}
        </Select>
        <Checkbox
          checked={use.inverted}
          onChange={(event) => {
            set({ inverted: event.target.checked });
          }}
        >
          {t('video.joystick.inverted')}
        </Checkbox>
        <meter
          dir="ltr"
          min={-1}
          max={1}
          value={reading?.direction[name] ?? 0}
          aria-label={t('video.joystick.now', { what: label })}
        />
      </div>
    );
  };
  return (
    <section
      ref={root}
      aria-label={t('video.joystick.title')}
      className="flex flex-col gap-2 rounded-lg border border-wp-border bg-wp-surface p-4 text-sm shadow"
    >
      <p>{t('video.joystick.help', { count: presetButtons })}</p>
      {(['pan', 'tilt', 'zoom'] as const).map(row)}
      <div className="flex flex-wrap items-center gap-3">
        {(['nextCamera', 'snapshot'] as const).map((use) => (
          <div key={use} role="group" aria-label={t(`video.joystick.${use}`)} className="flex items-center gap-2">
            <span>
              {map[use] < 0
                ? t('video.joystick.noButton', { what: t(`video.joystick.${use}`) })
                : t('video.joystick.button', { what: t(`video.joystick.${use}`), number: map[use] + 1 })}
            </span>
            <Button
              size="sm"
              disabled={pressed === undefined || pressed === map[use]}
              onClick={() => {
                // A button does one thing.
                const other = use === 'snapshot' ? 'nextCamera' : 'snapshot';
                const button = pressed ?? map[use];
                onChange({ ...map, [use]: button, ...(map[other] === button ? { [other]: -1 } : {}) });
              }}
            >
              {pressed === undefined ? t('video.joystick.press') : t('video.joystick.use', { number: pressed + 1 })}
            </Button>
          </div>
        ))}
        <Button
          size="sm"
          onClick={() => {
            onChange(usualMap);
          }}
        >
          {t('video.joystick.usual')}
        </Button>
        <Button size="sm" onClick={props.onClose}>
          {t('video.joystick.close')}
        </Button>
      </div>
    </section>
  );
}
