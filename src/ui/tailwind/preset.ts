import type { Config } from 'tailwindcss';

/**
 * Semantic colours of the design system (spec UIC §9.1). Each maps to a CSS variable of the active skin and theme
 * (`skins.json` in @watchpoint/ui), so both switch at run time without rebuilding.
 */
export const colorTokens = {
  bg: 'var(--wp-bg)',
  surface: 'var(--wp-surface)',
  'surface-raised': 'var(--wp-surface-raised)',
  border: 'var(--wp-border)',
  control: 'var(--wp-control)',
  selected: 'var(--wp-selected)',
  frame: 'var(--wp-frame)',
  'frame-border': 'var(--wp-frame-border)',
  menu: 'var(--wp-menu)',
  // The areas of the screen a site may colour (`areas` in skins.json); without a colour of its own each is a `frame`.
  side: 'var(--wp-side)',
  bar: 'var(--wp-bar)',
  list: 'var(--wp-list)',
  panel: 'var(--wp-panel)',
  text: 'var(--wp-text)',
  'text-muted': 'var(--wp-text-muted)',
  'text-inverse': 'var(--wp-text-inverse)',
  accent: 'var(--wp-accent)',
  'accent-fg': 'var(--wp-accent-fg)',
  primary: 'var(--wp-primary)',
  'primary-fg': 'var(--wp-primary-fg)',
} as const;

/** Overall device states (spec SCM §3.1); each has a base, a background and a foreground variable. */
export const stateNames = [
  'alarm',
  'fault',
  'warning',
  'normal-active',
  'normal',
  'maintenance',
  'disabled',
  'offline',
  'unknown',
] as const;

/** Alarm priority bands (M2). */
export const priorityNames = ['critical', 'high', 'medium', 'low', 'info'] as const;

/** The variables of a state or priority (what each is for: `Signal` in tokens.ts of @watchpoint/ui). */
const signalColors = (prefix: string, names: readonly string[]) =>
  Object.fromEntries(
    names.map((name) => {
      const variable = `--wp-${prefix}-${name}`;
      return [
        name,
        {
          DEFAULT: `var(${variable})`,
          bg: `var(${variable}-bg)`,
          fg: `var(${variable}-fg)`,
          fill: `var(${variable}-fill)`,
          on: `var(${variable}-on)`,
          'chip-bg': `var(${variable}-chip-bg)`,
          'chip-fg': `var(${variable}-chip-fg)`,
        },
      ];
    }),
  );

/**
 * Tailwind preset shared by every UI package and app (use it with `@config` in the app stylesheet).
 * Classes: `bg-wp-surface`, `text-wp-text-muted`, `bg-wp-state-alarm-bg`, `text-wp-prio-critical`…
 * Direction utilities must be logical (`ms-`, `pe-`, `start-`, `text-end`…); the lint rule
 * `wp/no-physical-direction-classes` enforces it, as Tailwind 4 cannot disable core utilities.
 */
export const preset = {
  theme: {
    extend: {
      colors: {
        wp: {
          ...colorTokens,
          state: signalColors('state', stateNames),
          prio: signalColors('prio', priorityNames),
        },
      },
      fontFamily: {
        sans: ['var(--wp-font)'],
      },
      // The usual names follow the skin, so no page writes its own corners and shadows.
      borderRadius: {
        sm: 'var(--wp-radius-small)',
        DEFAULT: 'var(--wp-radius-control)',
        md: 'var(--wp-radius-control)',
        lg: 'var(--wp-radius-card)',
        xl: 'var(--wp-radius-card)',
        button: 'var(--wp-radius-button)',
        chip: 'var(--wp-radius-chip)',
      },
      boxShadow: {
        DEFAULT: 'var(--wp-shadow)',
        lg: 'var(--wp-shadow-over)',
        xl: 'var(--wp-shadow-over)',
      },
    },
  },
} satisfies Partial<Config>;

export default preset;
