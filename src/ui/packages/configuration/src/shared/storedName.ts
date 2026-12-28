/**
 * A text made by a translation, to be stored as a name: without the marks (U+2068, U+2069) that the translation puts around
 * its arguments to keep the direction of a sentence. They cannot be seen, but they would be found by no search.
 */
export const storedName = (text: string): string => text.replace(/[\u2068\u2069]/g, '');
