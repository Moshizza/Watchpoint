export const languages = ['en', 'fr', 'ar'] as const;
export type Language = (typeof languages)[number];

const key = 'portal.language';

/** The language chosen before on this computer, else the first of the browser's that the portal has, else English. */
export function startLanguage(): Language {
  const known = (value: string | null | undefined) => languages.find((language) => value?.split('-')[0] === language);
  return (
    known(localStorage.getItem(key)) ??
    navigator.languages.map(known).find((language) => language !== undefined) ??
    'en'
  );
}

export function rememberLanguage(language: string): void {
  localStorage.setItem(key, language);
}
