/** The colour of a state: `normalActive` is `--wp-state-normal-active`. */
export function stateColour(element: Element) {
  return (state: string) =>
    getComputedStyle(element)
      .getPropertyValue(`--wp-state-${state.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`)}`)
      .trim() || '#888';
}

/** The theme's colours, read from the page so that the canvas follows the theme. */
export function themeColour(element: Element) {
  const variables = { text: '--wp-text', muted: '--wp-text-muted', accent: '--wp-accent', surface: '--wp-surface' };
  return (role: keyof typeof variables) =>
    getComputedStyle(element).getPropertyValue(variables[role]).trim() || (role === 'surface' ? '#fff' : '#666');
}
