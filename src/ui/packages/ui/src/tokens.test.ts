import { describe, expect, it } from 'vitest';
import cases from './own-colours.json' with { type: 'json' };
import {
  applySkin,
  applyTheme,
  areaNames,
  colourNames,
  coloursOf,
  colourThemes,
  distance,
  knownSkin,
  nearestColour,
  poorColours,
  skinLabel,
  skinNames,
  skinOf,
  themeNames,
  themeOf,
  usableColours,
  type ColourTheme,
  type Colours,
  type SkinName,
  type ThemeVariables,
} from './index.ts';

type Rgba = [number, number, number, number];

function rgba(colour: string): Rgba {
  const digits = /^#([0-9a-f]{3,8})$/.exec(colour)?.[1];
  if (digits === undefined) {
    throw new Error(`not a colour: ${colour}`);
  }
  const full = digits.length < 6 ? [...digits].map((c) => c + c).join('') : digits;
  const part = (at: number) => parseInt(full.slice(at, at + 2), 16);
  return [part(0), part(2), part(4), full.length === 8 ? part(6) / 255 : 1];
}

function luminance([r, g, b]: Rgba): number {
  const linear = (c: number) => (c / 255 <= 0.04045 ? c / 255 / 12.92 : ((c / 255 + 0.055) / 1.055) ** 2.4);
  return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
}

/** Contrast of a colour on an area that may be see-through, over what is behind it. */
function contrast(colour: string, area: string, behind = area): number {
  const [over, under] = [rgba(area), rgba(behind)];
  const mix = (top: number, bottom: number) => top * over[3] + bottom * (1 - over[3]);
  const seen: Rgba = [mix(over[0], under[0]), mix(over[1], under[1]), mix(over[2], under[2]), 1];
  const [a, b] = [luminance(rgba(colour)), luminance(seen)];
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

const looks = skinNames.flatMap((skin) =>
  themeNames.map((theme) => ({ name: `${skin}, ${theme}`, theme: themeOf(theme, skin) })),
);
const get = (theme: ThemeVariables, name: string): string => {
  const value = theme[`--wp-${name}`];
  if (value === undefined) {
    throw new Error(`no --wp-${name}`);
  }
  return value;
};

/** Every colour the ground can have at its brightest and darkest: its base and the middle of each glow. */
const groundsOf = (theme: ThemeVariables) =>
  (get(theme, 'ground').match(/#[0-9a-f]+/g) ?? []).filter((colour) => rgba(colour)[3] === 1);

/** Everything a text or sign may lie on: [area, what is behind it]. */
const areasOf = (theme: ThemeVariables): [string, string][] => {
  const opaque = ['bg', 'surface', 'surface-raised', 'selected'].map((name) => get(theme, name));
  const grounds = groundsOf(theme);
  return [
    ...[...opaque, ...grounds].map((colour): [string, string] => [colour, colour]),
    ...grounds.flatMap((colour) =>
      // An area without a colour of its own is a frame.
      areaNames.slice(1).map((name): [string, string] => {
        const area = get(theme, name);
        return [area === 'var(--wp-frame)' ? get(theme, 'frame') : area, colour];
      }),
    ),
    ...grounds.map((colour): [string, string] => [get(theme, 'frame'), colour]),
    // A menu opens over anything, also over a bright alarm or a white plan.
    ...[...grounds, ...opaque, get(theme, 'text')].map((colour): [string, string] => [get(theme, 'menu'), colour]),
  ];
};

const signals = [
  ...['alarm', 'fault', 'warning', 'normal-active', 'normal', 'maintenance', 'disabled', 'offline', 'unknown'].map(
    (name) => `state-${name}`,
  ),
  ...['critical', 'high', 'medium', 'low', 'info'].map((name) => `prio-${name}`),
];

/** What is below the limit, with its value, so that a failure says what to change. */
const below = (limit: number, pairs: [label: string, colour: string, area: string, behind?: string][]) =>
  pairs
    .map(([label, colour, area, behind]) => ({ label, area, ratio: contrast(colour, area, behind) }))
    .filter(({ ratio }) => ratio < limit)
    .map(({ label, area, ratio }) => `${label} on ${area}: ${ratio.toFixed(2)}`);

describe('UI tokens test', () => {
  it.each(looks)('UIC-U-042 the text of every state and priority reads on its colour: $name', ({ theme }) => {
    expect(
      below(
        4.5,
        signals.flatMap((name) => [
          [`${name} tinted`, get(theme, `${name}-fg`), get(theme, `${name}-bg`)],
          [`${name} filled`, get(theme, `${name}-on`), get(theme, `${name}-fill`)],
        ]),
      ),
    ).toEqual([]);
  });

  it.each(looks)(
    'UIC-U-072 the accent colour reads as text and shows as a focus ring on every surface: $name',
    ({ theme }) => {
      expect(
        below(4.5, [
          ['accent-fg', get(theme, 'accent-fg'), get(theme, 'accent')],
          ['primary-fg', get(theme, 'primary-fg'), get(theme, 'primary')],
          ...areasOf(theme).map(([area, behind]): [string, string, string, string] => [
            'accent',
            get(theme, 'accent'),
            area,
            behind,
          ]),
        ]),
      ).toEqual([]);
    },
  );

  it.each(looks)('UIC-U-090 text reads, and signs and control borders show, on every ground: $name', ({ theme }) => {
    const on = (names: string[]) =>
      names.flatMap((name) =>
        areasOf(theme).map(([area, behind]): [string, string, string, string] => [
          name,
          get(theme, name),
          area,
          behind,
        ]),
      );
    expect(below(4.5, on(['text', 'text-muted', ...signals.map((name) => `${name}-fg`)]))).toEqual([]);
    expect(below(3, on(['control', ...signals]))).toEqual([]);
  });

  it('UIC-U-091 every skin has the same variables, a name in each language and nothing outside the page', () => {
    const names = Object.keys(themeOf('dark')).sort();
    for (const { theme } of looks) {
      expect(Object.keys(theme).sort()).toEqual(names);
      expect(Object.values(theme).filter((value) => /url\(|@|;|\/\//.test(value))).toEqual([]);
      // Tailwind puts shadows and focus rings into one list, where `none` would make the browser drop them all.
      expect([get(theme, 'shadow'), get(theme, 'shadow-over')]).not.toContain('none');
    }
    for (const skin of skinNames) {
      expect(new Set(['en', 'fr', 'ar'].map((culture) => skinLabel(skin, culture))).size).toBe(3);
    }
  });

  it('UIC-U-091 a state looks the same in every skin', () => {
    const colours = (theme: ThemeVariables) =>
      signals.map((name) => ['', '-bg', '-fg', '-fill', '-on'].map((part) => get(theme, `${name}${part}`)));
    for (const theme of themeNames) {
      for (const skin of skinNames) {
        expect(colours(themeOf(theme, skin))).toEqual(colours(themeOf(theme)));
      }
    }
  });

  it('UIC-U-091 a change of the theme keeps the skin, and a name nobody knows gives the standard', () => {
    const page = document.createElement('div');
    applyTheme('light', page, 'beacon');
    applyTheme('dark', page);
    expect(page.dataset).toMatchObject({ skin: 'beacon', theme: 'dark' });
    expect(page.style.getPropertyValue('--wp-bg')).toBe(themeOf('dark', 'beacon')['--wp-bg']);

    page.dataset['skin'] = 'gone';
    applyTheme('sepia' as 'dark', page);
    expect(page.dataset).toMatchObject({ skin: 'dawn', theme: 'dark' });
    expect(skinOf(page)).toBe('dawn');
  });

  it('UIC-U-095 another skin for the page keeps its theme; an unknown name is the standard skin', () => {
    const page = document.documentElement;
    applyTheme('high-contrast', page, 'dawn');
    applySkin('beacon');
    expect(page.dataset).toMatchObject({ skin: 'beacon', theme: 'high-contrast' });
    expect(page.style.getPropertyValue('--wp-radius-card')).toBe(
      themeOf('high-contrast', 'beacon')['--wp-radius-card'],
    );
    expect([knownSkin('ocean'), knownSkin('neon'), knownSkin(null)]).toEqual(['ocean', 'dawn', 'dawn']);
  });

  it.each(cases)('UIC-U-123 a colour of the site is judged as the server judges it: $skin, $theme, $own', (one) => {
    const [skin, theme] = [one.skin as SkinName, one.theme as ColourTheme];
    const own = one.own as unknown as Colours;
    const readable = Object.fromEntries(
      Object.entries(own).filter(([name, colour]) => colourNames.includes(name) && /^#[0-9a-f]{6}$/i.test(colour)),
    );
    const poor = poorColours(skin, theme, readable);
    expect(poor.map(({ name, needed }) => [name, needed])).toEqual(one.poor.map(({ name, needed }) => [name, needed]));
    poor.forEach(({ ratio }, at) => {
      expect(ratio).toBeCloseTo(one.poor[at]?.ratio ?? 0, 1);
    });
    expect(Object.keys(usableColours(skin, theme, { [theme]: own }))).toEqual(one.usable);
  });

  it('UIC-U-128 a side that lies over the page is in the colour of the site, and never see-through without one', () => {
    for (const skin of skinNames) {
      const own = themeOf('dark', skin, { dark: { side: '#101010' } });
      expect([own['--wp-side-over'], own['--wp-panel-over']]).toEqual(['#101010', 'var(--wp-surface)']);
      expect(themeOf('high-contrast', skin, { dark: { side: '#101010' } })['--wp-side-over']).toBe('var(--wp-surface)');
    }
  });

  it('UIC-U-124 whatever colours a site has, everything reads: what could not be read is that of the skin', () => {
    // The same colours at every run.
    let seed = 7;
    const next = (end: number) => (seed = (seed * 48271) % 2147483647) % end;
    const colour = () => `#${next(0x1000000).toString(16).padStart(6, '0')}`;
    let kept = 0;
    for (let round = 0; round < 60; round++) {
      for (const skin of skinNames) {
        for (const name of colourThemes) {
          const own = Object.fromEntries(colourNames.filter(() => next(3) === 0).map((one) => [one, colour()]));
          const theme = themeOf(name, skin, { [name]: own });
          kept += Object.keys(usableColours(skin, name, { [name]: own })).length;
          const areas = areasOf(theme);
          const on = (limit: number, names: string[]) =>
            below(
              limit,
              names.flatMap((one) =>
                areas.map(([area, behind]): [string, string, string, string] => [one, get(theme, one), area, behind]),
              ),
            );
          expect(on(4.5, ['text', 'text-muted', 'accent', ...signals.map((one) => `${one}-fg`)])).toEqual([]);
          expect(on(3, ['control', ...signals])).toEqual([]);
          expect(
            below(
              4.5,
              signals.flatMap((one) => [
                [`${one} tinted`, get(theme, `${one}-fg`), get(theme, `${one}-bg`)],
                [`${one} filled`, get(theme, `${one}-on`), get(theme, `${one}-fill`)],
              ]),
            ),
          ).toEqual([]);
        }
      }
    }
    expect(kept).toBeGreaterThan(200);
  });

  it('UIC-U-125 the colours lie on the skin for their theme only, never on high contrast, and a change of the theme keeps them', () => {
    const own = { dark: { side: '#101c2c', 'state-normal': '#4488ff' } };
    const dark = themeOf('dark', 'ocean', own);
    expect([get(dark, 'side'), get(dark, 'state-normal'), get(dark, 'bar')]).toEqual([
      '#101c2c',
      '#4488ff',
      'var(--wp-frame)',
    ]);
    expect(Object.keys(dark).sort()).toEqual(Object.keys(themeOf('dark')).sort());
    for (const theme of ['light', 'high-contrast'] as const) {
      expect(themeOf(theme, 'ocean', own)).toEqual(themeOf(theme, 'ocean'));
    }

    const page = document.documentElement;
    applyTheme('light', page, 'ocean', {});
    applySkin('ocean', own);
    applyTheme('dark');
    expect(page.style.getPropertyValue('--wp-side')).toBe('#101c2c');
    expect(coloursOf(document.body)).toEqual(own);
    applySkin('ocean');
    expect(page.style.getPropertyValue('--wp-side')).toBe('var(--wp-frame)');
  });

  it('UIC-U-126 in the place of a colour that cannot be read the nearest one that can is offered', () => {
    for (const { skin, theme, poor, own } of cases) {
      for (const { name } of poor) {
        const [at, mode] = [skin as SkinName, theme as ColourTheme];
        const given = own as unknown as Colours;
        const offered = nearestColour(at, mode, given, name) ?? '';
        expect(poorColours(at, mode, { ...given, [name]: offered }).filter((one) => one.name === name)).toEqual([]);
        // A state stays the colour it was, only lighter or darker.
        expect(areaNames.includes(name) || distance(offered, given[name] ?? '') < 0.35).toBe(true);
      }
    }
  });

  it('UIC-U-127 colours that only some people can tell apart are close', () => {
    expect(distance('#d01c1c', '#2f7d1c')).toBeLessThan(0.1);
    expect(distance('#ff6b63', '#54d2e6')).toBeGreaterThan(0.15);
    expect(distance('#123456', '#123456')).toBe(0);
    // The offered colour of a dark red is a lighter red, not a pale one.
    expect(nearestColour('dawn', 'dark', { 'state-alarm': '#802020' }, 'state-alarm')).toMatch(
      /^#[c-f][0-9a-f][4-7][0-9a-f][4-7][0-9a-f]$/,
    );
  });
});
