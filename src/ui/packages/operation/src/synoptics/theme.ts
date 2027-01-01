import { coloursOf, skinOf, themeOf } from '@watchpoint/ui';

/**
 * The colours of a drawing, read from the page so that the canvas follows the theme. On a white sheet they are those of
 * the light theme of the same skin: the colours of a theme are chosen, and checked for contrast, on its own ground only.
 */
export function createPalette(element: Element) {
  const look = () => ({ skin: skinOf(element), own: coloursOf(element) });
  let shown = look();
  let light: Readonly<Record<string, string>> = themeOf('light', shown.skin, shown.own);
  const variables = { text: '--wp-text', muted: '--wp-text-muted', accent: '--wp-accent', surface: '--wp-surface' };
  let white = false;
  const variable = (name: string) =>
    white ? (light[name] ?? '') : getComputedStyle(element).getPropertyValue(name).trim();
  return {
    /** The value of a CSS variable of the theme. */
    variable,
    /** `normalActive` is `--wp-state-normal-active`. */
    stateColour: (state: string) =>
      variable(`--wp-state-${state.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`)}`) || '#888',
    colour: (role: keyof typeof variables) => variable(variables[role]) || (role === 'surface' ? '#fff' : '#666'),
    /** Said by the drawing before it draws. */
    onWhite: (next: boolean) => {
      white = next;
      // The site may have got another look while the plan is open.
      const now = look();
      if (now.skin !== shown.skin || now.own !== shown.own) {
        shown = now;
        light = themeOf('light', now.skin, now.own);
      }
    },
  };
}
