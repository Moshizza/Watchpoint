import data from './skins.json' with { type: 'json' };
import type { SkinName, ThemeName } from './tokens.ts';

/**
 * The colours a site may choose on top of its skin (spec UIC §9.1): areas of the screen, states and priorities, each for dark and for
 * light. The server checks a choice by the same rules and the same file (`SiteColours` of the registry, spec REG §4); the cases in
 * `own-colours.json` prove that both say the same.
 */
export type ColourTheme = 'dark' | 'light';
export const colourThemes: readonly ColourTheme[] = ['dark', 'light'];

/** `ground`, `side`…, `state-alarm`…, `prio-critical`… with `#rrggbb`. */
export type Colours = Readonly<Record<string, string>>;
export type OwnColours = Readonly<Partial<Record<ColourTheme, Colours>>>;

/**
 * One state or priority. `sign`: icons, dots and borders on any surface. `bg` with `fg`: a tinted area and its text; `fg` also reads
 * on every surface. `fill` with `on`: an area in the full colour and what is on it.
 */
export interface Signal {
  sign: string;
  bg: string;
  fg: string;
  fill: string;
  on: string;
}

export const areaNames: readonly string[] = data.areas;
export const stateColours = Object.keys(data.signals.dark.states).map((name) => `state-${name}`);
export const priorityColours = Object.keys(data.signals.dark.priorities).map((name) => `prio-${name}`);
export const colourNames: readonly string[] = [...areaNames, ...stateColours, ...priorityColours];

type Rgb = readonly [number, number, number];

const format = /^#[0-9a-f]{6}$/i;
const rgb = (colour: string): Rgb => {
  const part = (at: number) => parseInt(colour.slice(at, at + 2), 16);
  return [part(1), part(3), part(5)];
};
const hex = (colour: Rgb) => `#${colour.map((c) => Math.round(c).toString(16).padStart(2, '0')).join('')}`;

/** `share` of the first colour (0 to 1) in the second. */
function mix(over: string, under: string, share: number): string {
  const [a, b] = [rgb(over), rgb(under)];
  return hex([0, 1, 2].map((i) => (a[i] ?? 0) * share + (b[i] ?? 0) * (1 - share)) as unknown as Rgb);
}

/** A colour that may be see-through (`#rrggbbaa`) over an opaque one. */
const over = (colour: string, under: string) =>
  mix(colour, under, colour.length === 9 ? parseInt(colour.slice(7), 16) / 255 : 1);

const linear = (c: number) => (c / 255 <= 0.04045 ? c / 255 / 12.92 : ((c / 255 + 0.055) / 1.055) ** 2.4);

function luminance(colour: string): number {
  const [r, g, b] = rgb(colour);
  return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
}

/** Contrast of two opaque colours (WCAG 2). */
export function contrast(a: string, b: string): number {
  const [x, y] = [luminance(a), luminance(b)];
  return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
}

/** Text needs 4.5 : 1, a sign and the border of a control 3 : 1. */
const text = 4.5;
const sign = 3;

/** The signals of the file by the name a site uses. */
const signalsOf = (theme: ThemeName): Readonly<Record<string, Signal>> =>
  Object.fromEntries([
    ...Object.entries(data.signals[theme].states).map(([name, signal]) => [`state-${name}`, signal]),
    ...Object.entries(data.signals[theme].priorities).map(([name, signal]) => [`prio-${name}`, signal]),
  ]) as Record<string, Signal>;

/** Everything text and signs lie on, by the area it belongs to; `''` is what a site cannot change (cards, tables, menus). */
function backgrounds(skin: SkinName, theme: ColourTheme, own: Colours): ReadonlyMap<string, readonly string[]> {
  const { colours, ground } = data.skins[skin][theme];
  const chosen = own['ground'];
  // The brightest and the darkest colour a ground of several layers can have: its base and the middle of each glow.
  const grounds =
    chosen === undefined ? (ground.match(/#[0-9a-f]+/gi) ?? []).filter((colour) => colour.length === 7) : [chosen];
  const cards = [colours.surface, colours['surface-raised'], colours.selected];
  const frame = grounds.map((colour) => over(colours.frame, colour));
  return new Map([
    ['', [...cards, ...[...cards, colours.text].map((colour) => over(colours.menu, colour))]],
    ...areaNames.map((name): [string, string[]] => {
      const colour = own[name];
      return name === 'ground'
        ? [name, [...grounds, ...frame, ...grounds.map((under) => over(colours.menu, under))]]
        : [name, colour === undefined ? frame : [colour]];
    }),
  ]);
}

/** Why a colour cannot be used: it and what lies on it or behind it are too alike. */
export interface PoorColour {
  name: string;
  ratio: number;
  needed: number;
}

/**
 * The colours of a choice that cannot be used, each with its worst pair; areas first. A state is not blamed for an area that cannot be
 * used itself. Without one the choice is fine.
 */
export function poorColours(skin: SkinName, theme: ColourTheme, own: Colours): PoorColour[] {
  const { colours } = data.skins[skin][theme];
  const signals = Object.entries(signalsOf(theme)).filter(([name]) => own[name] === undefined);
  const on = backgrounds(skin, theme, own);
  const poor: PoorColour[] = [];
  const check = (
    name: string,
    pairs: readonly (readonly [colour: string, needed: number])[],
    areas: readonly string[],
  ) => {
    const worst = pairs
      .flatMap(([colour, needed]) => areas.map((area) => ({ name, ratio: contrast(colour, area), needed })))
      .filter(({ ratio, needed }) => ratio < needed)
      .sort((a, b) => a.ratio / a.needed - b.ratio / b.needed)[0];
    if (worst !== undefined) {
      poor.push(worst);
    }
  };
  for (const name of areaNames) {
    if (own[name] !== undefined) {
      check(
        name,
        [
          [colours.text, text],
          [colours['text-muted'], text],
          [colours.accent, text],
          [colours.control, sign],
          ...signals.flatMap(([, signal]): [string, number][] => [
            [signal.fg, text],
            [signal.sign, sign],
          ]),
        ],
        on.get(name) ?? [],
      );
    }
  }
  const left = Object.fromEntries(Object.entries(own).filter(([name]) => !poor.some((area) => area.name === name)));
  const everywhere = [...backgrounds(skin, theme, left).values()].flat();
  for (const name of [...stateColours, ...priorityColours]) {
    const colour = own[name];
    if (colour !== undefined) {
      check(name, [[colour, sign]], everywhere);
    }
  }
  return poor;
}

/** The names this version knows with a colour it can read. */
const known = (own: Colours | undefined): Colours =>
  Object.fromEntries(
    Object.entries(own ?? {}).flatMap(([name, colour]) =>
      colourNames.includes(name) && format.test(colour) ? [[name, colour.toLowerCase()]] : [],
    ),
  );

/**
 * What is shown of a choice: a colour that cannot be used, because the skin of a later version is another one, gives way to the skin's.
 * Nobody loses an alarm out of sight for it.
 */
export function usableColours(skin: SkinName, theme: ColourTheme, own: OwnColours | undefined): Colours {
  let left = known(own?.[theme]);
  for (;;) {
    const poor = new Set(poorColours(skin, theme, left).map(({ name }) => name));
    if (poor.size === 0) {
      return left;
    }
    left = Object.fromEntries(Object.entries(left).filter(([name]) => !poor.has(name)));
  }
}

/** The colours of states and priorities in a theme: the skin's, and for a colour of the site what goes with it. */
export function signalsWith(skin: SkinName, theme: ThemeName, usable: Colours): Readonly<Record<string, Signal>> {
  if (theme === 'high-contrast') {
    return signalsOf(theme);
  }
  const { colours } = data.skins[skin][theme];
  const on = [...backgrounds(skin, theme, usable).values()].flat();
  const reads = (colour: string, areas: readonly string[]) => areas.every((area) => contrast(colour, area) >= text);
  return Object.fromEntries(
    Object.entries(signalsOf(theme)).map(([name, signal]) => {
      const colour = usable[name];
      if (colour === undefined) {
        return [name, signal];
      }
      // A tint the page's text reads on, then the colour itself, moved towards the text until it reads everywhere.
      const shares = Array.from({ length: 21 }, (_, step) => step / 20);
      const tint = [0.3, 0.24, 0.18, 0.12, 0.06]
        .map((share) => mix(colour, colours.surface, share))
        .find((area) => reads(colours.text, [area]) && reads(colours['text-muted'], [area]));
      const bg = tint ?? colours.surface;
      const fg = shares.map((share) => mix(colours.text, colour, share)).find((ink) => reads(ink, [...on, bg]));
      const ink = contrast('#000000', colour) >= contrast('#ffffff', colour) ? '#000000' : '#ffffff';
      return [name, { sign: colour, fill: colour, on: ink, bg, fg: fg ?? colours.text }];
    }),
  );
}

/** How people see: as most do, and without the red, green or blue receptors of the eye (Viénot 1999, Brettel 1997 simplified; linear light). */
const visions: readonly (readonly Rgb[])[] = [
  [
    [1, 0, 0],
    [0, 1, 0],
    [0, 0, 1],
  ],
  [
    [0.11238, 0.88762, 0],
    [0.11238, 0.88762, 0],
    [0.00401, -0.00401, 1],
  ],
  [
    [0.29275, 0.70725, 0],
    [0.29275, 0.70725, 0],
    [-0.02234, 0.02234, 1],
  ],
  [
    [1, 0.1273, -0.1273],
    [0, 0.87391, 0.12609],
    [0, 0.87391, 0.12609],
  ],
];

/** A colour in OKLab, where equal steps look equal: how light it is, and two numbers for its hue and strength. */
function oklab(colour: string, vision: readonly Rgb[]): Rgb {
  const light = rgb(colour).map(linear);
  const [r = 0, g = 0, b = 0] = vision.map((row) =>
    Math.max(
      0,
      row.reduce((sum, share, i) => sum + share * (light[i] ?? 0), 0),
    ),
  );
  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
  return [
    0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s,
    1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s,
    0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s,
  ];
}

/** The way back; what the screen cannot show is the nearest it can. */
function fromOklab([light, a, b]: Rgb): string {
  const l = (light + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const m = (light - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const s = (light - 0.0894841775 * a - 1.291485548 * b) ** 3;
  const gamma = (c: number) => {
    const shown = Math.min(1, Math.max(0, c));
    return 255 * (shown <= 0.0031308 ? 12.92 * shown : 1.055 * shown ** (1 / 2.4) - 0.055);
  };
  return hex([
    gamma(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
    gamma(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
    gamma(-0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s),
  ]);
}

/** How far apart two colours look to whom they look most alike. */
export function distance(a: string, b: string): number {
  return Math.min(
    ...visions.map((vision) => {
      const [x, y] = [oklab(a, vision), oklab(b, vision)];
      return Math.hypot(x[0] - y[0], x[1] - y[1], x[2] - y[2]);
    }),
  );
}

/** The colour nearest to a poor one that can be used in its place: the same, only as much lighter or darker as it needs. */
export function nearestColour(skin: SkinName, theme: ColourTheme, own: Colours, name: string): string | undefined {
  const [light, a, b] = oklab(own[name] ?? '#808080', visions[0] ?? []);
  for (let step = 1; step <= 100; step++) {
    for (const way of [1, -1]) {
      const candidate = fromOklab([Math.min(1, Math.max(0, light + (way * step) / 100)), a, b]);
      if (!poorColours(skin, theme, { ...own, [name]: candidate }).some((poor) => poor.name === name)) {
        return candidate;
      }
    }
  }
  return undefined;
}

/** The colour a name has on the skin; a see-through area as it looks on the ground. */
export function skinColour(skin: SkinName, theme: ColourTheme, name: string): string {
  const signal = signalsOf(theme)[name];
  return signal === undefined
    ? (backgrounds(skin, theme, {})
        .get(name)
        ?.at(name === 'ground' ? 0 : -1) ?? '#808080')
    : signal.sign;
}

/** What `chosen` brings that cannot be used. What was there already, under the same skin, is no news (the server refuses the same). */
export function refusedColours(
  chosen: { skin: SkinName; colours?: OwnColours | null | undefined },
  stored: { skin: SkinName; colours?: OwnColours | null | undefined },
): (PoorColour & { theme: ColourTheme; refused: boolean })[] {
  return colourThemes.flatMap((theme) => {
    const [now, before] = [known(chosen.colours?.[theme]), known(stored.colours?.[theme])];
    const old = new Set(
      chosen.skin === stored.skin ? poorColours(stored.skin, theme, before).map(({ name }) => name) : [],
    );
    return poorColours(chosen.skin, theme, now).map((poor) => ({
      ...poor,
      theme,
      refused: !(old.has(poor.name) && before[poor.name] === now[poor.name]),
    }));
  });
}

/** Below this two colours look nearly alike. */
const alike = 0.05;

/**
 * The pairs of states, and of priorities, that the colours of the site bring nearer together than the skin has them, so near that some
 * people cannot tell them apart by the colour.
 */
export function alikeColours(skin: SkinName, theme: ColourTheme, own: Colours): (readonly [string, string])[] {
  const colour = (name: string) => own[name] ?? skinColour(skin, theme, name);
  return [stateColours, priorityColours].flatMap((names) =>
    names.flatMap((a, at) =>
      names.slice(at + 1).flatMap((b) => {
        const near = own[a] === undefined && own[b] === undefined ? alike : distance(colour(a), colour(b));
        const before = distance(skinColour(skin, theme, a), skinColour(skin, theme, b));
        return near < alike && near < before ? [[a, b] as const] : [];
      }),
    ),
  );
}
