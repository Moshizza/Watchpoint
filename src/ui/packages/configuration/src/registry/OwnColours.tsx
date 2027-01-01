import { useT } from '@watchpoint/i18n';
import {
  alikeColours,
  areaNames,
  Button,
  Card,
  ColorInput,
  colourThemes,
  IconButton,
  Message,
  nearestColour,
  PriorityBars,
  priorityColours,
  skinColour,
  StateDot,
  stateColours,
  type Colours,
  type ColourTheme,
  type OwnColours,
  type OverallState,
  type PoorColour,
  type SkinName,
} from '@watchpoint/ui';
import { Undo2 } from 'lucide-react';
import { useId } from 'react';

/** The word of a colour a site may choose: an area, a state or a priority. */
export function useColourName() {
  const t = useT('app');
  const common = useT('common');
  return (name: string) =>
    name.startsWith('state-')
      ? common(`states.${name.slice('state-'.length)}`)
      : name.startsWith('prio-')
        ? t('config.appearance.colours.priority', { band: t(`alarms.bands.${name.slice('prio-'.length)}`) })
        : t(`config.appearance.colours.areas.${name}`);
}

/** The colours without the one of `name` when `colour` is undefined; a theme without colours is not written. */
export function withColour(own: OwnColours, theme: ColourTheme, name: string, colour: string | undefined): OwnColours {
  const rest = Object.fromEntries(Object.entries(own[theme] ?? {}).filter(([one]) => one !== name));
  const next: Colours = colour === undefined ? rest : { ...rest, [name]: colour };
  return withTheme(own, theme, next);
}

function withTheme(own: OwnColours, theme: ColourTheme, colours: Colours): OwnColours {
  return Object.fromEntries(
    colourThemes.flatMap((one) => {
      const shown = one === theme ? colours : own[one];
      return shown === undefined || Object.keys(shown).length === 0 ? [] : [[one, shown]];
    }),
  );
}

interface Problem extends PoorColour {
  theme: ColourTheme;
  refused: boolean;
}

/** The colours that could not be read, of both themes: those that are in the way of saving, and those of before that are not shown. */
export function PoorColours(props: Omit<Parameters<typeof PoorList>[0], 'refused'>) {
  return [true, false].map((refused) => <PoorList key={String(refused)} {...props} refused={refused} />);
}

/** With the nearest colour that can be read for each. */
function PoorList(props: {
  skin: SkinName;
  own: OwnColours;
  problems: readonly Problem[];
  refused: boolean;
  onChange(own: OwnColours): void;
}) {
  const t = useT('app');
  const nameOf = useColourName();
  const { skin, own } = props;
  const problems = props.problems.filter(({ refused }) => refused === props.refused);
  if (problems.length === 0) {
    return null;
  }
  return (
    <Message
      tone={props.refused ? 'error' : 'warning'}
      testId={props.refused ? 'refused-colours' : 'unused-colours'}
      title={t(props.refused ? 'config.appearance.colours.refused' : 'config.appearance.colours.unused')}
    >
      <ul className="flex flex-col gap-2">
        {problems.map(({ theme, name, ratio, needed }) => {
          const offered = nearestColour(skin, theme, own[theme] ?? {}, name);
          const what = { theme: t(`userMenu.themes.${theme}`), name: nameOf(name) };
          return (
            <li key={`${theme} ${name}`} className="flex flex-wrap items-center gap-x-3 gap-y-1">
              <span>
                {t('config.appearance.colours.contrast', { ...what, ratio: Math.floor(ratio * 10) / 10, needed })}
              </span>
              {offered === undefined ? null : (
                <Button
                  size="sm"
                  aria-label={t('config.appearance.colours.useFor', { ...what, colour: offered })}
                  onClick={() => {
                    props.onChange(withColour(own, theme, name, offered));
                  }}
                >
                  <span
                    aria-hidden="true"
                    className="size-4 rounded-sm border border-wp-control"
                    style={{ backgroundColor: offered }}
                  />
                  {t('config.appearance.colours.use', { colour: offered })}
                </Button>
              )}
            </li>
          );
        })}
      </ul>
    </Message>
  );
}

function ColourRow(props: {
  name: string;
  colour: string;
  isOwn: boolean;
  onChange(colour: string | undefined): void;
}) {
  const t = useT('app');
  const id = useId();
  const label = useColourName()(props.name);
  return (
    <li className="flex min-h-11 items-center gap-2">
      <span className="flex w-5 justify-center">
        {props.name.startsWith('state-') ? (
          <span aria-hidden="true">
            <StateDot state={props.name.slice('state-'.length) as OverallState} />
          </span>
        ) : props.name.startsWith('prio-') ? (
          <PriorityBars band={props.name.slice('prio-'.length)} />
        ) : null}
      </span>
      <label htmlFor={id} className="min-w-0 flex-1">
        {label}
      </label>
      {/* Kept free without a button, so that the colours stand below each other. */}
      <span className="w-9 shrink-0">
        {props.isOwn ? (
          <IconButton
            size="sm"
            variant="quiet"
            label={t('config.appearance.colours.back', { name: label })}
            onClick={() => {
              props.onChange(undefined);
            }}
          >
            <Undo2 aria-hidden="true" className="rtl:-scale-x-100" />
          </IconButton>
        ) : null}
      </span>
      <code dir="ltr" className="w-16 text-xs text-wp-text-muted">
        {props.colour}
      </code>
      <ColorInput
        id={id}
        className="h-9 w-12 shrink-0"
        value={props.colour}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      />
    </li>
  );
}

/** The colours of the site for one theme: what the skin has, and what is chosen in its place (UIF §8). */
export function OwnColoursCard(props: {
  skin: SkinName;
  theme: ColourTheme;
  own: OwnColours;
  onChange(own: OwnColours): void;
}) {
  const t = useT('app');
  const nameOf = useColourName();
  const { skin, theme, own } = props;
  const colours = own[theme] ?? {};
  const pairs = alikeColours(skin, theme, colours);
  return (
    <Card title={t('config.appearance.colours.title', { theme: t(`userMenu.themes.${theme}`) })}>
      <p className="text-sm text-wp-text-muted">{t('config.appearance.colours.hint')}</p>
      {pairs.length === 0 ? null : (
        <Message tone="warning" testId="alike-colours" title={t('config.appearance.colours.alike')}>
          <ul>
            {pairs.map(([a, b]) => (
              <li key={`${a} ${b}`}>{t('config.appearance.colours.pair', { a: nameOf(a), b: nameOf(b) })}</li>
            ))}
          </ul>
        </Message>
      )}
      <div className="grid gap-x-10 gap-y-4 md:grid-cols-2 2xl:grid-cols-3">
        {(
          [
            ['areas', areaNames],
            ['states', stateColours],
            ['priorities', priorityColours],
          ] as const
        ).map(([group, names]) => (
          <section key={group} aria-label={t(`config.appearance.colours.groups.${group}`)}>
            <h3 className="font-semibold">{t(`config.appearance.colours.groups.${group}`)}</h3>
            <ul>
              {names.map((name) => (
                <ColourRow
                  key={name}
                  name={name}
                  colour={(colours[name] ?? skinColour(skin, theme, name)).toLowerCase()}
                  isOwn={colours[name] !== undefined}
                  onChange={(colour) => {
                    props.onChange(withColour(own, theme, name, colour));
                  }}
                />
              ))}
            </ul>
          </section>
        ))}
      </div>
      <div>
        <Button
          icon={<Undo2 aria-hidden="true" className="rtl:-scale-x-100" />}
          disabled={Object.keys(colours).length === 0}
          onClick={() => {
            props.onChange(withTheme(own, theme, {}));
          }}
        >
          {t('config.appearance.colours.backAll', { theme: t(`userMenu.themes.${theme}`) })}
        </Button>
      </div>
    </Card>
  );
}
