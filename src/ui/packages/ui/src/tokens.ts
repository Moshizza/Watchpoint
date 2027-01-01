import data from './skins.json' with { type: 'json' };

/** Dark (the default, for control rooms), light, or high contrast: the choice of each user. */
export type ThemeName = 'dark' | 'light' | 'high-contrast';

/** A look of the product, chosen for the site. Everything about it is in `skins.json`. */
export type SkinName = keyof typeof data.skins;

/** The CSS variables of a skin in one theme, by name (`--wp-…`). */
export type ThemeVariables = Readonly<Record<`--wp-${string}`, string>>;

export const skinNames = Object.keys(data.skins) as SkinName[];
export const themeNames: readonly ThemeName[] = ['dark', 'light', 'high-contrast'];
export const standardSkin = data.standard as SkinName;

/** The name of a skin in a language of the product. */
export function skinLabel(skin: SkinName, culture: string): string {
  const names: Readonly<Record<string, string>> = data.skins[skin].names;
  return names[culture] ?? data.skins[skin].names.en;
}

/**
 * One state or priority. `sign`: icons, dots and borders on any surface. `bg` with `fg`: a tinted area and its text; `fg` also reads
 * on every surface. `fill` with `on`: an area in the full colour and what is on it.
 */
interface Signal {
  sign: string;
  bg: string;
  fg: string;
  fill: string;
  on: string;
}

/** How a state is written in a list: as coloured text, on a tint, or on the full colour. */
type Chip = (signal: Signal) => { bg: string; fg: string };
const chips: Readonly<Record<'plain' | 'tinted' | 'filled', Chip>> = {
  plain: ({ fg }) => ({ bg: 'transparent', fg }),
  tinted: ({ bg, fg }) => ({ bg, fg }),
  filled: ({ fill, on }) => ({ bg: fill, fg: on }),
};

function signalVariables(prefix: string, signals: Readonly<Record<string, Signal>>, chip: Chip) {
  return Object.entries(signals).flatMap(([name, signal]) => [
    [`--wp-${prefix}-${name}`, signal.sign],
    [`--wp-${prefix}-${name}-bg`, signal.bg],
    [`--wp-${prefix}-${name}-fg`, signal.fg],
    [`--wp-${prefix}-${name}-fill`, signal.fill],
    [`--wp-${prefix}-${name}-on`, signal.on],
    [`--wp-${prefix}-${name}-chip-bg`, chip(signal).bg],
    [`--wp-${prefix}-${name}-chip-fg`, chip(signal).fg],
  ]);
}

/**
 * The variables of a skin in a theme. The colours of states and priorities are the same in every skin; high contrast has its own colours,
 * the same for all, and keeps the font, the corners and the density of the skin.
 */
export function themeOf(theme: ThemeName, skin: SkinName = standardSkin): ThemeVariables {
  const { shape, ...modes } = data.skins[skin];
  const high = theme === 'high-contrast';
  const look = high ? data['high-contrast'] : modes[theme];
  const chip = chips[high ? 'plain' : (shape['state-style'] as keyof typeof chips)];
  const signals = data.signals[theme];
  return Object.fromEntries([
    ...Object.entries(look.colours).map(([name, value]) => [`--wp-${name}`, value]),
    ['--wp-ground', look.ground],
    ['--wp-shadow', look.shadow],
    ['--wp-shadow-over', look['shadow-over']],
    ['--wp-blur', high ? 'none' : shape.blur],
    ['--wp-font', shape.font],
    ...Object.entries(shape.radius).map(([name, value]) => [`--wp-radius-${name}`, value]),
    ['--wp-row', shape.row],
    ['--wp-gap', shape.gap],
    // Coloured text without an area starts where the text above it does.
    ['--wp-chip-pad', chip === chips.plain ? '0px' : '0.625rem'],
    ...signalVariables('state', signals.states, chip),
    ...signalVariables('prio', signals.priorities, chip),
  ]) as ThemeVariables;
}

/** The skin of the page, or of a part of it that has its own. */
export function skinOf(element: Element): SkinName {
  return knownSkin(element.closest<HTMLElement>('[data-skin]')?.dataset['skin']);
}

/** The skin of that name; the standard one for none and for a name this version does not know. */
export function knownSkin(name: string | null | undefined): SkinName {
  return skinNames.find((skin) => skin === name) ?? standardSkin;
}

/** Shows the page (or a part of it) in a theme; the skin stays as it is unless one is given. */
export function applyTheme(
  theme: ThemeName,
  element: HTMLElement = document.documentElement,
  skin: SkinName = skinOf(element),
): void {
  // What a browser remembered may be a name of an older version.
  const known = themeNames.includes(theme) ? theme : 'dark';
  for (const [name, value] of Object.entries(themeOf(known, skin))) {
    element.style.setProperty(name, value);
  }
  // What the browser draws by itself: calendars, open lists, scroll bars.
  element.style.colorScheme = known === 'light' ? 'light' : 'dark';
  element.setAttribute('data-theme', known);
  element.setAttribute('data-skin', skin);
}

/** Shows the page in a skin; the theme stays as it is. */
export function applySkin(skin: SkinName): void {
  const page = document.documentElement;
  if (skinOf(page) !== skin) {
    applyTheme((page.dataset['theme'] ?? 'dark') as ThemeName, page, skin);
  }
}
