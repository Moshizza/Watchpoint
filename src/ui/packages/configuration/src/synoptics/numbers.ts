/** The number a person wrote, with a point or, as many languages have it, a comma; `undefined` for anything else. */
export function numberFrom(text: string): number | undefined {
  const plain = text.trim();
  return /^[+-]?(\d+([.,]\d*)?|[.,]\d+)$/.test(plain) ? Number(plain.replace(',', '.')) : undefined;
}
