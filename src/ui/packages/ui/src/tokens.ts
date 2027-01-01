import { areaNames, signalsWith, usableColours, type Colours, type OwnColours, type Signal } from './colours.ts';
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

/** How a state is written in a list: as coloured text, on a tint, or on the full colour. */
type Chip = (signal: Signal) => { bg: string; fg: string };
const chips: Readonly<Record<'plain' | 'tinted' | 'filled', Chip>> = {
  plain: ({ fg }) => ({ bg: 'transparent', fg }),
  tinted: ({ bg, fg }) => ({ bg, fg }),
  filled: ({ fill, on }) => ({ bg: fill, fg: on }),
};

function signalVariables(signals: Readonly<Record<string, Signal>>, chip: Chip) {
  return Object.entries(signals).flatMap(([name, signal]) => [
    [`--wp-${name}`, signal.sign],
    [`--wp-${name}-bg`, signal.bg],
    [`--wp-${name}-fg`, signal.fg],
    [`--wp-${name}-fill`, signal.fill],
    [`--wp-${name}-on`, signal.on],
    [`--wp-${name}-chip-bg`, chip(signal).bg],
    [`--wp-${name}-chip-fg`, chip(signal).fg],
  ]);
}

/**
 * The variables of a skin in a theme. The colours of states and priorities are the same in every skin; high contrast has its own colours,
 * the same for all, and keeps the font, the corners and the density of the skin. The colours of the site lie on top of the skin, never on
 * high contrast; one that could not be read there gives way to the skin's.
 */
export function themeOf(theme: ThemeName, skin: SkinName = standardSkin, own?: OwnColours): ThemeVariables {
  const { shape, ...modes } = data.skins[skin];
  const high = theme === 'high-contrast';
  const look = high ? data['high-contrast'] : modes[theme];
  const chip = chips[high ? 'plain' : (shape['state-style'] as keyof typeof chips)];
  const usable: Colours = theme === 'high-contrast' ? {} : usableColours(skin, theme, own);
  return Object.fromEntries([
    ...Object.entries(look.colours).map(([name, value]) => [`--wp-${name}`, value]),
    ['--wp-ground', look.ground],
    ...areaNames.slice(1).map((name) => [`--wp-${name}`, usable[name] ?? 'var(--wp-frame)']),
    // On a narrow window these two lie over the page and must not be see-through.
    ...['side', 'panel'].map((name) => [`--wp-${name}-over`, usable[name] ?? 'var(--wp-surface)']),
    ...(usable['ground'] === undefined
      ? []
      : [
          ['--wp-ground', usable['ground']],
          ['--wp-bg', usable['ground']],
        ]),
    ['--wp-shadow', look.shadow],
    ['--wp-shadow-over', look['shadow-over']],
    ['--wp-blur', high ? 'none' : shape.blur],
    ['--wp-font', shape.font],
    ...Object.entries(shape.radius).map(([name, value]) => [`--wp-radius-${name}`, value]),
    ['--wp-row', shape.row],
    ['--wp-gap', shape.gap],
    // Coloured text without an area starts where the text above it does.
    ['--wp-chip-pad', chip === chips.plain ? '0px' : '0.625rem'],
    ...signalVariables(signalsWith(skin, theme, usable), chip),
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

const ownColours = new WeakMap<Element, OwnColours>();

/** The colours of the site on the page, or on a part of it that has its own skin. */
export function coloursOf(element: Element): OwnColours | undefined {
  const shown = element.closest('[data-skin]');
  return shown === null ? undefined : ownColours.get(shown);
}

/** Shows the page (or a part of it) in a theme; the skin and the colours of the site stay as they are unless others are given. */
export function applyTheme(
  theme: ThemeName,
  element: HTMLElement = document.documentElement,
  skin: SkinName = skinOf(element),
  own: OwnColours | undefined = coloursOf(element),
): void {
  // What a browser remembered may be a name of an older version.
  const known = themeNames.includes(theme) ? theme : 'dark';
  for (const [name, value] of Object.entries(themeOf(known, skin, own))) {
    element.style.setProperty(name, value);
  }
  // What the browser draws by itself: calendars, open lists, scroll bars.
  element.style.colorScheme = known === 'light' ? 'light' : 'dark';
  element.setAttribute('data-theme', known);
  element.setAttribute('data-skin', skin);
  if (own === undefined) {
    ownColours.delete(element);
  } else {
    ownColours.set(element, own);
  }
}

/** Shows the page in the look of a site, its skin and its colours; the theme stays as it is. */
export function applySkin(skin: SkinName, own: OwnColours = {}): void {
  const page = document.documentElement;
  if (skinOf(page) !== skin || JSON.stringify(coloursOf(page) ?? {}) !== JSON.stringify(own)) {
    applyTheme((page.dataset['theme'] ?? 'dark') as ThemeName, page, skin, own);
  }
}
